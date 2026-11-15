using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer.Infrastructure;

internal sealed record GmAppearanceChange(string Account, string Name, int CharacterId, long Revision, string Mode,
    int[]? WeaponIds, int[]? AvatarIds, bool? Confirm);

// 模型检索和去重归独立工具；服务端仅校验本次有限编号并经原库存事务提交。
internal sealed class GmAppearanceManagement(ICharacterRepository repository, AccountOwners owners, ItemCatalog items,
    SkinStorageCatalog skins, GoldLimitCatalog goldLimits, EpicPieceCatalog pieces)
{
    internal static bool ValidMode(string mode) => mode is "job" or "extra" or "avatar" or "expand" or "reset" or "all" or "partyFrames" or "emoticons";
    internal object Read(string account, string name)
    {
        using var owner = Acquire(account);
        return View(Load(owner, name));
    }

    internal object Write(GmAppearanceChange change)
    {
        if (!ValidMode(change.Mode) || change.CharacterId is < 1 or > ushort.MaxValue || change.Revision < 0 ||
            change.WeaponIds is null || change.AvatarIds is null || change.WeaponIds.Length > 16000 || change.AvatarIds.Length > 16000 ||
            change.WeaponIds.Any(id => id <= 0) || change.AvatarIds.Any(id => id <= 0) ||
            change.WeaponIds.Distinct().Count() != change.WeaponIds.Length || change.AvatarIds.Distinct().Count() != change.AvatarIds.Length)
            throw new ArgumentException("外观模式、角色身份或外观编号无效");
        using var owner = Acquire(change.Account);
        var character = Load(owner, change.Name);
        if (character.Id != change.CharacterId || character.Revision != change.Revision)
            throw new InvalidOperationException("角色身份或存档版本已变化，请重新读取");
        var before = character.Inventory;
        var state = before.Skins;
        bool weapons = change.Mode is "job" or "reset" or "all", avatars = change.Mode is "avatar" or "all";
        if (!weapons && change.WeaponIds.Length != 0 || !avatars && change.AvatarIds.Length != 0)
            throw new ArgumentException("所选操作不能携带其他类别的编号");
        if (weapons)
        {
            foreach (int id in change.WeaponIds)
                if (!skins.Weapons.ContainsKey(id) || !items.Contains(id) || !InventorySkinStorageService.SupportsCharacter(character, items.Get(id)))
                    throw new InvalidDataException("武器外观编号不存在或不适用当前职业");
            var owned = change.Mode == "reset" ? change.WeaponIds.Concat(state.Selected > 0 ? [state.Selected] : []) : state.Owned.Concat(change.WeaponIds);
            state = state with { Owned = owned.Distinct().ToImmutableArray() };
            state = state with { Recent = state.Recent.Where(row => row.Key.Type != 4 || state.Owned.Contains(row.Key.SkinId)).ToImmutableArray() };
        }
        if (change.Mode is "job" or "reset" or "extra" or "all")
            state = state with { DamageFonts = Add(state.DamageFonts, skins.DamageFonts.Where(id => id > 1), false),
                Cutscenes = Add(state.Cutscenes, skins.Cutscenes.Where(id => id != 30000), false) };
        if (change.Mode == "partyFrames")
            state = state with { PartyFrames = Add(state.PartyFrames, skins.PartyFrames.Where(id => id != 20000), true) };
        if (change.Mode == "emoticons") state = state with { Emoticons = Add(state.Emoticons, skins.Emoticons, true) };
        state.Validate(before.AccountSkins);
        var after = before with { Skins = state, AvatarExpansion = change.Mode is "expand" or "all" ? (ushort)315 : before.AvatarExpansion };
        int granted = 0, skipped = 0;
        if (avatars)
        {
            foreach (int id in change.AvatarIds)
                if (!items.Contains(id) || items.Get(id) is not { Kind: ItemKind.Avatar, EquipmentSlot: 10 } avatar ||
                    character.Job >= 16 || (avatar.Jobs & (1 << character.Job)) == 0)
                    throw new InvalidDataException("武器装扮编号不存在或不适用当前职业");
            var existing = before.Items.Where(item => item.Core.Kind == ItemKind.Avatar).Select(item => item.Core.ItemId).ToHashSet();
            int used = before.Items.Count(item => item.Position.List == InventoryListType.Avatar);
            int room = Math.Max(0, Math.Min(390 - used, 105 + after.AvatarExpansion - used));
            var wanted = change.AvatarIds.Where(id => !existing.Contains(id)).ToArray();
            var rewards = wanted.Take(room).Select(id => new InventoryReward(id, 1)).ToList();
            granted = rewards.Count;skipped = wanted.Length - granted;
            const int auraGift = 490004995;
            if (!before.Items.Any(item => item.Core.ItemId == auraGift))
            {
                if (!items.Contains(auraGift) || items.Get(auraGift).Kind != ItemKind.Consumable) throw new InvalidDataException("当前资源缺少转职光环礼盒");
                var gift = InventoryRewardGrantService.TryGrantBatch(character with { Inventory = after }, [new(auraGift, 1)], items, goldLimits, pieces);
                if (gift.Accepted) rewards.Add(new(auraGift, 1));
            }
            if (rewards.Count > 0)
            {
                var grant = InventoryRewardGrantService.TryGrantBatch(character with { Inventory = after }, rewards, items, goldLimits, pieces, ignoreUsablePeriod: true);
                if (!grant.Accepted) throw new InvalidOperationException("装扮或礼盒放置失败，本次外观修改未提交");
                after = grant.Plan!.After;
            }
        }
        var plan = new InventoryPlan(before, after, "gm_appearance", new(character));
        if (!plan.Changed) return View(character, false, granted, skipped);
        var saved = repository.Save(owner, character, character.Position, character.Return, plan);
        return View(saved, true, granted, skipped);
    }
    AccountOwners.Lease Acquire(string account)
    {
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var owner, out _))
            throw new InvalidOperationException("账号在线或正在处理其他操作，请退出整个账号后再解锁外观");
        return owner!;
    }
    Character Load(AccountOwners.Lease owner, string name)
    {
        var role = repository.ListRoster(owner).SingleOrDefault(row => string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("账号下不存在该角色");
        return repository.LoadCharacter(owner, role.Slot);
    }
    static ImmutableArray<SkinOwnership> Add(ImmutableArray<SkinOwnership> before, IEnumerable<int> ids, bool permanent)
    {
        var known = ids.Where(id => id > 0).ToHashSet();
        return before.Where(row => !permanent || !known.Contains(row.SkinId))
            .Concat(known.Where(id => permanent || !before.Any(row => row.SkinId == id)).Order().Select(id => new SkinOwnership(id, 0))).ToImmutableArray();
    }
    static object View(Character character, bool changed = false, int granted = 0, int skipped = 0) => new
    {
        characterId = character.Id, character.Name, character.Revision, character.Job,
        ownedWeapons = character.Inventory.Skins.Owned, selectedWeapon = character.Inventory.Skins.Selected,
        ownedAvatars = character.Inventory.Items.Where(item => item.Core.Kind == ItemKind.Avatar).Select(item => item.Core.ItemId).Distinct(),
        avatarCapacity = 105 + character.Inventory.AvatarExpansion, changed, granted, skippedAvatars = skipped,
        damageFonts = character.Inventory.Skins.DamageFonts.Length, cutscenes = character.Inventory.Skins.Cutscenes.Length,
        partyFrames = character.Inventory.Skins.PartyFrames.Length, emoticons = character.Inventory.Skins.Emoticons.Length
    };
}
