using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers.Inventory;

internal sealed partial class InventoryHandler(InventoryService inventory, InventoryProjection projection,
    ServerLog? log = null, TradeHandler? trade = null, InventoryKnightShieldService? knightShields = null,
    DfoServer.Network.Projection.CollectBoxProjection? collectBox = null) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.SYNC_ITEM_SPACE, SynchronizeItemSpaceAsync, nameof(InventoryHandler));
        commands.Register(CmdPacketType.DECREASE_DURABILITY, DecreaseDurabilityAsync, nameof(InventoryHandler));
        commands.Register(CmdPacketType.MOVE_ITEMSPACE, MoveAsync, nameof(InventoryHandler));
        if (knightShields is not null)
            commands.Register(CmdPacketType.CHANGE_DECK_INFO, ChangeShieldDeckAsync, nameof(InventoryHandler));
        commands.Register(CmdPacketType.SORT_ITEM, SortAsync, nameof(InventoryHandler));
        commands.Register(CmdPacketType.DELETE_ITEM, DeleteAsync, nameof(InventoryHandler));
        commands.Register(CmdPacketType.DROP_ITEM, DiscardAsync, nameof(InventoryHandler));
        commands.Register(CmdPacketType.USE_GEM, UseGuardianGemAsync, nameof(InventoryHandler));
        commands.Register(CmdPacketType.REQUEST_ITEM_LOCK, (context, packet) => LockAsync(context, packet, InventoryLockOperation.EquipmentLock), nameof(InventoryHandler));
        commands.Register(CmdPacketType.REQUEST_ITEM_UNLOCK, (context, packet) => LockAsync(context, packet, InventoryLockOperation.EquipmentUnlock), nameof(InventoryHandler));
        commands.Register(CmdPacketType.REQUEST_ITEM_UNLOCK_CANCEL, (context, packet) => LockAsync(context, packet, InventoryLockOperation.CancelUnlock), nameof(InventoryHandler));
        commands.Register(CmdPacketType.REQUEST_ITEM_SORT_LOCK, (context, packet) => LockAsync(context, packet, InventoryLockOperation.SortLock), nameof(InventoryHandler));
        commands.Register(CmdPacketType.REQUEST_ITEM_SORT_UNLOCK, (context, packet) => LockAsync(context, packet, InventoryLockOperation.SortUnlock), nameof(InventoryHandler));
    }

    async Task<CommandResult> MoveAsync(GameConnectionContext context, Packet packet)
    {
        var request = InventoryRequests.Move(packet.Body);
        if (knightShields is not null && InventoryKnightShieldService.Recognizes(request))
            return await MoveShieldAsync(context, request);
        if (trade is not null && await trade.TryMoveAsync(context, packet)) return CommandResult.Handled;
        var noticeTarget = context.Owner.Execute(() => (Character: context.Session.Selected?.Id, Epoch: context.Session.SelectionEpoch));
        var result = context.Session.MoveInventory(request, inventory);
        var outcome = !result.Accepted ? "move_item_rejected"
            : result.Plan?.Reason == InventoryMoveService.LoginWearRestatementReason ? "move_item_restatement_absorbed"
            : "move_item_committed";
        await context.Reply(CmdPacketType.MOVE_ITEMSPACE, InventoryPackets.Move(request, result), outcome,
            result.Receipt is { } receipt ? () => context.Session.CanPublishInventory(receipt) : null);
        if (result.RejectReason == Game.Creatures.CreatureResourceSafety.UnavailableReason)
        {
            await context.Notify(NotiPacketType.SERVER_NOTICE_MESSAGE,
                Builders.ServerNoticePackets.Information(Game.Creatures.CreatureResourceSafety.UnavailableMessage),
                "creature_resource_unavailable", () => context.Owner.Execute(() => context.Session.Ready &&
                    context.Session.Selected?.Id == noticeTarget.Character && context.Session.SelectionEpoch == noticeTarget.Epoch));
        }
        // ACK19已转移普通穿戴槽；宠物26–29仍保留专属槽位同步。
        var acknowledgedSlots = result.Plan?.ChangedSlots
            .Where(slot => slot.List == InventoryListType.Equipment && slot.Index is not (>= 26 and <= 29)).ToHashSet();
        // 同容器整件由 ACK19 的 029D0650 搬走已有对象。两仓、Avatar/勋章/护石与 Main/Pet 一样，
        // 不能再清槽后用14/1681装成新获得：14会重复获得文字，具备effect资格的容器还会重置黄框。
        InventoryListType? silentMoveList = request.Source.List == request.Destination.List &&
            request.Source.List is InventoryListType.Main or InventoryListType.Pet or InventoryListType.Avatar
                or InventoryListType.GuildMedal or InventoryListType.Talisman
                or InventoryListType.PersonalCargo or InventoryListType.AccountCargo ? request.Source.List : null;
        bool suppressMainNotice = request.Source.List == InventoryListType.Main &&
            request.Destination is { List: InventoryListType.Equipment, Index: >= 12 and <= 25 } ||
            request.Destination.List == InventoryListType.Main &&
            request.Source is { List: InventoryListType.Equipment, Index: >= 12 and <= 25 };
        bool suppressAvatarNotice = request.Source.List == InventoryListType.Avatar &&
            request.Destination is { List: InventoryListType.Equipment, Index: >= 0 and <= 11 } ||
            request.Destination.List == InventoryListType.Avatar &&
            request.Source is { List: InventoryListType.Equipment, Index: >= 0 and <= 11 };
        // ACK19已在两端容器之间交换实例；仅位置变化的包裹实例不再经1681销毁、重建。
        // 克隆解除、染色等详情发生变化时仍发布权威差量，不能只按模板或UID去重。
        if (suppressAvatarNotice && result.Plan is { Reason: "move_item" } avatarPlan && result.Receipt is { } avatarReceipt)
        {
            var avatarSlot = request.Source.List == InventoryListType.Avatar ? request.Source : request.Destination;
            var equipmentSlot = request.Source.List == InventoryListType.Equipment ? request.Source : request.Destination;
            var previous = avatarPlan.BeforeIndex.Find(equipmentSlot);
            var committed = avatarReceipt.Index.Find(avatarSlot);
            if (previous is null ? committed is null : committed == (previous with { Position = avatarSlot }))
                acknowledgedSlots?.Add(avatarSlot);
        }
        bool suppressPetNotice = request.Source.List == InventoryListType.Pet && request.Destination.List == InventoryListType.Equipment ||
            request.Destination.List == InventoryListType.Pet && request.Source.List == InventoryListType.Equipment;
        // 勋章穿脱与替换只转移已有实例，包裹回填不能再次播报获得。
        bool suppressMedalNotice = request.Source.List == InventoryListType.GuildMedal &&
            request.Destination is { List: InventoryListType.Equipment, Index: 32 } ||
            request.Destination.List == InventoryListType.GuildMedal &&
            request.Source is { List: InventoryListType.Equipment, Index: 32 };
        // 护石穿脱按整个容器46静默，连同随父护石返还的符文与已装孔清空一起同步。
        bool suppressTalismanNotice = request.Source.List == InventoryListType.Talisman &&
            request.Destination is { List: InventoryListType.Equipment, Index: 34 or 35 } ||
            request.Destination.List == InventoryListType.Talisman &&
            request.Source is { List: InventoryListType.Equipment, Index: 34 or 35 };
        InventoryListType? suppressMoveNoticeList = suppressMainNotice ? InventoryListType.Main :
            suppressAvatarNotice ? InventoryListType.Avatar : suppressPetNotice ? InventoryListType.Pet :
            suppressMedalNotice ? InventoryListType.GuildMedal :
            suppressTalismanNotice ? InventoryListType.Talisman : null;
        await projection.RefreshAsync(context, result, acknowledgedSlots, silentMoveList: silentMoveList,
            suppressMoveNoticeList: suppressMoveNoticeList);
        return CommandResult.Handled;
    }

    async Task<CommandResult> SortAsync(GameConnectionContext context, Packet packet)
    {
        var request = InventoryRequests.Sort(packet.Body);
        var result = context.Session.SortInventory(request, inventory);
        // 页面/条件取自客户端菜单，记录原值用于核对护石等特殊容器的分类语义。
        log?.Write("sort_item", new
        {
            Connection = context.Id,
            List = (byte)request.List,
            Category = (byte)request.Kind,
            request.Condition,
            result.Accepted,
            result.Error,
            Slots = result.Plan?.ChangedSlots.Length ?? 0
        });
        await context.Reply(CmdPacketType.SORT_ITEM, InventoryPackets.Sort(request, result),
            result.Accepted ? "sort_item_committed" : "sort_item_rejected",
            result.Receipt is { } receipt ? () => context.Session.CanPublishInventory(receipt) : null);
        await projection.RefreshAsync(context, result);
        return CommandResult.Handled;
    }

    async Task<CommandResult> DeleteAsync(GameConnectionContext context, Packet packet)
    {
        InventoryDeleteRequest request;
        try
        {
            request = InventoryRequests.Delete(packet.Body);
        }
        catch (InvalidDataException)
        {
            request = new(InventoryListType.Main, [], 0);
            await context.Reply(CmdPacketType.DELETE_ITEM,
                InventoryPackets.Delete(request, InventoryResult.Reject()),
                "delete_item_malformed");
            return CommandResult.Handled;
        }
        var result = context.Session.DeleteInventory(request, inventory);
        await context.Reply(CmdPacketType.DELETE_ITEM, InventoryPackets.Delete(request, result),
            result.Accepted ? "delete_item_committed" : "delete_item_rejected",
            result.Receipt is { } receipt ? () => context.Session.CanPublishInventory(receipt) : null);
        // ACK18按本次消耗量扣减材料；重复发送NOTI14会触发获得物品提示。
        var acknowledgedSlots = request.Items.Where(item => item.Type is 2 or 3)
            .Select(item => new InventorySlot(request.List, item.Slot)).ToHashSet();
        try
        {
            await projection.RefreshAsync(context, result, acknowledgedSlots);
            if (result.Accepted && result.Plan?.ColorlessSkill is { } skill &&
                (result.Receipt is not { } committed || context.Session.CanPublishInventory(committed)))
                await DfoServer.Network.Projection.BattlePassMissionProjection.RefreshAsync(context, skill.Clock.GetUtcNow());
        }
        catch (System.Data.Common.DbException error) when (result.Accepted && result.Plan?.ColorlessSkill is not null)
        {
            // 扣晶块与任务已提交，后置读取失败不能重放本次施法消耗。
            throw new IOException("Committed colorless skill publication failed", error);
        }
        return CommandResult.Handled;
    }

    private static bool IsCargo(InventoryListType list) => list is InventoryListType.PersonalCargo or InventoryListType.AccountCargo;
}
