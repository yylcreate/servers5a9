using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;

namespace DfoServer.Infrastructure;

internal sealed record GmInventoryChange(string Account, string Name, int CharacterId, string Operation,
    bool ReturnFirst = false, uint[]? Ids = null, bool All = false, int Slot = -1, int ItemId = 0,
    long Uid = 0, int Container = 0, int? Kind = null, byte Condition = 0);

// 管理操作只在真实选角阶段或拒绝接管的离线租约下执行，使用与游戏相同的规划和事务。
internal sealed class GmInventoryManagement(ICharacterRepository repository, AccountOwners owners,
    OnlineSessionDirectory online, InventoryService inventory, MailboxService mailbox)
{
    public async Task<object> WriteAsync(GmInventoryChange change)
    {
        try { return await ExecuteAsync(change); }
        catch (Exception error) when (Persistence.SqliteBusyRetry.IsBusy(error))
        { throw new InvalidOperationException("存档正在处理其他事务，请稍后重试；本次未重复执行", error); }
    }

    async Task<object> ExecuteAsync(GmInventoryChange change)
    {
        if (change.CharacterId is < 1 or > ushort.MaxValue || change.Operation is not ("claim" or "unequip" or "sort"))
            throw new ArgumentException("角色身份或背包操作无效");
        var live = online.Find(change.Account);
        using var offline = live is null ? Acquire(change.Account) : null;
        var captured = live is null
            ? offline!.Execute(() => (Owner: offline!, Character: Load(offline, change.Name), Epoch: -1L, Selected: false))
            : live.WithDevelopmentOwner(change.Name, false, (lease, character) =>
                (Owner: lease, Character: character, Epoch: live.SelectionEpoch, Selected: live.Selected is not null));
        CheckIdentity(captured.Character, change);
        long epoch = captured.Epoch;
        bool returned = false;
        if (captured.Selected)
        {
            if (!change.ReturnFirst) throw new InvalidOperationException("角色正在游戏中，请明确确认小退后再执行");
            // 回调在原连接命令闸门内再次核对角色和纪元；迟到的确认不得小退另一个角色。
            returned = await live!.ReturnToSelectionForManagementAsync(change.Name, (ushort)change.CharacterId, epoch);
            if (!returned) throw new InvalidOperationException("角色或会话已经变化，未执行小退，请重新读取");
            epoch++;
        }
        var owner = captured.Owner;
        void Guard()
        {
            if (live is not null && (!ReferenceEquals(online.Find(change.Account), live) || live.SelectionEpoch != epoch ||
                live.Selected is not null || live.Ready || live.Phase != SessionPhase.Unselected))
                throw new InvalidOperationException("选角阶段或会话代次已经变化，请重新读取");
        }
        var character = owner.Execute(() =>
        {
            Guard();
            var current = Load(owner, change.Name);
            CheckIdentity(current, change);
            return current;
        });
        // 资源读取及整批规划留在账号锁外，提交重验原 owner、纪元与存档 revision。
        if (change.Operation == "claim")
        {
            var now = DateTimeOffset.UtcNow;
            var ids = change.All ? mailbox.PendingIds(owner, character.Id, now)
                : (change.Ids ?? []).ToImmutableArray();
            if (ids.IsEmpty && change.All)
                return owner.Execute<object>(() => { Guard(); return new { characterId = character.Id, character.Revision,
                    claimed = 0, remaining = 0,
                    partial = false, failures = Array.Empty<object>(), returned }; });
            var error = mailbox.PlanClaim(owner, character, ids, now, out var plan, allPending: change.All);
            if (error != MailboxError.None) throw new InvalidOperationException("邮件领取被拒绝：" + error);
            plan = plan! with { IncludePendingCount = true, AllPending = change.All };
            return owner.Execute<object>(() =>
            {
                Guard();
                var result = mailbox.Claim(owner, character, plan!);
                if (!result.Accepted) throw new InvalidOperationException("邮件领取被拒绝：" + result.Error);
                var failed = result.Claimed.Where(row => row.Error != MailboxError.None).ToArray();
                return new { characterId = character.Id, revision = result.Character?.Revision ?? character.Revision,
                    claimed = result.Claimed.Count(row => row.Error == MailboxError.None), partial = failed.Length != 0,
                    remaining = result.PendingCount!.Value,
                    failures = failed.Select(row => new { row.MailId, error = row.Error.ToString() }), returned };
            });
        }
        var planned = change.Operation == "unequip" ? PlanUnequip(character, change) : PlanSort(character, change);
        if (!planned.Accepted) throw new InvalidOperationException("背包操作被原有物品规则拒绝：" + planned.Error);
        return owner.Execute<object>(() =>
        {
            Guard();
            var after = InventoryService.Commit(repository, owner, character, planned);
            return new { characterId = after.Id, after.Revision, changed = planned.Plan?.Changed == true,
                count = after.Inventory.Items.Count(item => (int)item.Position.List == change.Container),
                slot = change.Operation == "unequip" ? (int?)change.Slot : null, returned };
        });
    }

    InventoryResult PlanUnequip(Character character, GmInventoryChange change)
    {
        if (change.Slot is < 0 or > short.MaxValue || change.ItemId <= 0 || change.Uid <= 0)
            throw new ArgumentException("卸下物品的位置和实例身份不完整");
        var position = new InventorySlot(InventoryListType.Equipment, (short)change.Slot);
        var item = character.Inventory.Find(position);
        if (item is null || item.Uid != change.Uid || item.Core.ItemId != change.ItemId)
            throw new InvalidOperationException("穿戴物品已经变化，请重新读取");
        var list = ItemSlotBoundService.List(item.Core.Kind);
        var range = ItemSlotBoundService.Range(item.Core.Kind, character.Inventory);
        for (short slot = range.Start; slot <= range.End; slot++)
        {
            var empty = new InventorySlot(list, slot);
            if (character.Inventory.Find(empty) is not null) continue;
            // 本版卸下请求以空背包格为源、穿戴格为目标，保留原 Move 的资格和预设同步。
            var request = new InventoryMoveRequest(empty, 0, 1, position, item.Core.ItemId, 0, 0, 0, 0);
            inventory.PrepareMove(character, request);
            return inventory.Move(character, request);
        }
        throw new InvalidOperationException("对应背包已满，物品保持穿戴");
    }

    InventoryResult PlanSort(Character character, GmInventoryChange change)
    {
        var list = (InventoryListType)change.Container;
        ItemKind[] kinds = list switch
        {
            InventoryListType.Main => [ItemKind.Equipment, ItemKind.Consumable, ItemKind.Material, ItemKind.Quest, ItemKind.Profession, ItemKind.Emblem],
            InventoryListType.Avatar => [ItemKind.Avatar],
            InventoryListType.Pet => [ItemKind.Creature, ItemKind.CreatureEquipment, ItemKind.CreatureConsumable],
            InventoryListType.GuildMedal => [ItemKind.GuildMedal, ItemKind.GuardianGem],
            InventoryListType.Talisman => [(ItemKind)19, (ItemKind)18],
            InventoryListType.PersonalCargo or InventoryListType.AccountCargo => [(ItemKind)20],
            _ => throw new ArgumentException("该容器不支持整理")
        };
        if (change.Kind is { } kind)
        {
            if (!kinds.Any(value => (int)value == kind)) throw new ArgumentException("整理分类不属于该容器");
            kinds = [(ItemKind)kind];
        }
        var after = character;
        foreach (var itemKind in kinds)
        {
            var result = inventory.Sort(after, new InventorySortRequest(list, itemKind, change.Condition));
            if (!result.Accepted) return result;
            after = after with { Inventory = result.Plan!.After };
        }
        // 全容器多页整理只提交一次；任一页失败不得保存前面几页的临时结果。
        return new(true, 0, new(character.Inventory, after.Inventory, "gm_sort", new(character)));
    }
    static void CheckIdentity(Character character, GmInventoryChange change)
    {
        if (character.Id != change.CharacterId) throw new InvalidOperationException("角色身份已变化，请重新读取");
    }
    AccountOwners.Lease Acquire(string account)
    {
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var owner, out _))
            throw new InvalidOperationException("账号正在登录或处理其他操作，请稍后重试");
        return owner!;
    }
    Character Load(AccountOwners.Lease owner, string name)
    {
        var row = repository.ListRoster(owner).SingleOrDefault(row => string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("该账号下不存在目标角色");
        return repository.LoadCharacter(owner, row.Slot);
    }
}
