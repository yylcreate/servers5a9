using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer.Infrastructure;

internal sealed record GmAppearanceChange(string Account, string Name, int CharacterId, long Revision, string Mode,
    int[]? WeaponIds, int[]? AvatarIds, bool? Confirm, GmCosmeticPlan? Cosmetics = null);

internal sealed record GmCosmeticPlan(int[]? DamageFontIds, int[]? CutsceneIds, int[]? PartyFrameIds);

// 模型检索和去重归独立工具；服务端仅校验本次有限编号并经原库存事务提交。
internal sealed class GmAppearanceManagement(ICharacterRepository repository, AccountOwners owners, ItemCatalog items,
    SkinStorageCatalog skins, GoldLimitCatalog goldLimits, EpicPieceCatalog pieces)
{
    internal static bool ValidMode(string mode) => mode is "job" or "extra" or "avatar" or "expand" or "reset" or "all" or "partyFrames" or "emoticons" or "clearStorage";
    internal object Read(string account, string name)
    {
        using var owner = Acquire(account);
        return View(Load(owner, name));
    }

    internal object Write(GmAppearanceChange change)
    {
        if (!ValidMode(change.Mode) || change.CharacterId is < 1 or > ushort.MaxValue || change.Revision < 0 ||
            !ValidIds(change.WeaponIds) || !ValidIds(change.AvatarIds))
            throw new ArgumentException("外观模式、角色身份或外观编号无效");
        bool weapons = change.Mode is "job" or "reset" or "all", avatars = change.Mode is "avatar" or "all";
        bool extra = change.Mode is "job" or "reset" or "extra" or "all", frames = change.Mode == "partyFrames";
        var cosmetics = change.Cosmetics;
        if (cosmetics is not null && (!ValidIds(cosmetics.DamageFontIds) || !ValidIds(cosmetics.CutsceneIds) || !ValidIds(cosmetics.PartyFrameIds)) ||
            (extra || frames) && cosmetics is null)
            throw new ArgumentException("需要本地资源生成字体、插画和边框计划");
        if (!weapons && change.WeaponIds!.Length != 0 || !avatars && change.AvatarIds!.Length != 0 ||
            !extra && (cosmetics?.DamageFontIds?.Length > 0 || cosmetics?.CutsceneIds?.Length > 0) ||
            !frames && cosmetics?.PartyFrameIds?.Length > 0)
            throw new ArgumentException("所选操作不能携带其他类别的编号");
        if (cosmetics is not null &&
            (cosmetics.DamageFontIds!.Any(id => id == 1 || !skins.DamageFonts.Contains(id)) ||
             cosmetics.CutsceneIds!.Any(id => id == 30000 || !skins.Cutscenes.Contains(id)) ||
             cosmetics.PartyFrameIds!.Any(id => id == 20000 || !skins.PartyFrames.Contains(id))))
            throw new InvalidDataException("字体、插画或边框编号与服务端资源目录不一致");
        using var owner = Acquire(change.Account);
        var character = Load(owner, change.Name);
        if (character.Id != change.CharacterId || character.Revision != change.Revision)
            throw new InvalidOperationException("角色身份或存档版本已变化，请重新读取");
        var before = character.Inventory;
        var state = change.Mode == "clearStorage" ? SkinStorageState.Empty : before.Skins;
        if (weapons)
        {
            foreach (int id in change.WeaponIds!)
                if (!skins.Weapons.ContainsKey(id) || !items.Contains(id) || !InventorySkinStorageService.SupportsCharacter(character, items.Get(id)))
                    throw new InvalidDataException("武器外观编号不存在或不适用当前职业");
            var owned = change.Mode == "reset" ? change.WeaponIds!.Concat(state.Selected > 0 ? [state.Selected] : []) : state.Owned.Concat(change.WeaponIds!);
            state = state with { Owned = owned.Distinct().ToImmutableArray() };
            state = state with { Recent = state.Recent.Where(row => row.Key.Type != 4 || state.Owned.Contains(row.Key.SkinId)).ToImmutableArray() };
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (extra)
            state = state with
            {
                DamageFonts = Add(state.DamageFonts, NotInAccount(cosmetics!.DamageFontIds!, before.AccountSkins.DamageFonts, now), false),
                Cutscenes = Add(state.Cutscenes, NotInAccount(cosmetics.CutsceneIds!, before.AccountSkins.Cutscenes, now), false)
            };
        if (frames)
            state = state with { PartyFrames = Add(state.PartyFrames, NotInAccount(cosmetics!.PartyFrameIds!, before.AccountSkins.PartyFrames, now), true) };
        if (change.Mode == "emoticons") state = state with { Emoticons = Add(state.Emoticons, skins.Emoticons, true) };
        state.Validate(before.AccountSkins);
        var after = before with { Skins = state, AvatarExpansion = change.Mode is "expand" or "all" ? (ushort)315 : before.AvatarExpansion };
        int granted = 0, skipped = 0;
        if (avatars)
        {
            foreach (int id in change.AvatarIds!)
                if (!items.Contains(id) || items.Get(id) is not { Kind: ItemKind.Avatar, EquipmentSlot: 10 } avatar ||
                    character.Job >= 16 || (avatar.Jobs & (1 << character.Job)) == 0)
                    throw new InvalidDataException("武器装扮编号不存在或不适用当前职业");
            var existing = before.Items.Where(item => item.Core.Kind == ItemKind.Avatar).Select(item => item.Core.ItemId).ToHashSet();
            int used = before.Items.Count(item => item.Position.List == InventoryListType.Avatar);
            int room = Math.Max(0, Math.Min(390 - used, 105 + after.AvatarExpansion - used));
            var wanted = change.AvatarIds!.Where(id => !existing.Contains(id)).ToArray();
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
    static bool ValidIds(int[]? ids) => ids is { Length: <= 16000 } && ids.All(id => id > 0) && ids.Distinct().Count() == ids.Length;
    static IEnumerable<int> NotInAccount(int[] ids, ImmutableArray<SkinOwnership> account, long now) =>
        ids.Except(account.Where(row => row.Active(now)).Select(row => row.SkinId));

    static ImmutableArray<SkinOwnership> Add(ImmutableArray<SkinOwnership> before, IEnumerable<int> ids, bool permanent)
    {
        var known = ids.Where(id => id > 0).ToHashSet();
        return before.Where(row => !permanent || !known.Contains(row.SkinId))
            .Concat(known.Where(id => permanent || !before.Any(row => row.SkinId == id)).Order().Select(id => new SkinOwnership(id, 0))).ToImmutableArray();
    }
    static object View(Character character, bool changed = false, int granted = 0, int skipped = 0) => new
    {
        characterId = character.Id, character.Name, character.Revision, character.Job,
        storageEmpty = character.Inventory.Skins.Same(SkinStorageState.Empty),
        ownedWeapons = character.Inventory.Skins.Owned, selectedWeapon = character.Inventory.Skins.Selected,
        ownedAvatars = character.Inventory.Items.Where(item => item.Core.Kind == ItemKind.Avatar).Select(item => item.Core.ItemId).Distinct(),
        avatarCapacity = 105 + character.Inventory.AvatarExpansion, changed, granted, skippedAvatars = skipped,
        damageFonts = character.Inventory.Skins.DamageFonts.Length, cutscenes = character.Inventory.Skins.Cutscenes.Length,
        partyFrames = character.Inventory.Skins.PartyFrames.Length, emoticons = character.Inventory.Skins.Emoticons.Length,
        ownedCosmetics = new
        {
            damageFontIds = Available(character.Inventory.Skins.DamageFonts, character.Inventory.AccountSkins.DamageFonts),
            cutsceneIds = Available(character.Inventory.Skins.Cutscenes, character.Inventory.AccountSkins.Cutscenes),
            partyFrameIds = Available(character.Inventory.Skins.PartyFrames, character.Inventory.AccountSkins.PartyFrames)
        }
    };

    static IEnumerable<int> Available(ImmutableArray<SkinOwnership> character, ImmutableArray<SkinOwnership> account)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return character.Select(row => row.SkinId).Union(account.Where(row => row.Active(now)).Select(row => row.SkinId));
    }
}
