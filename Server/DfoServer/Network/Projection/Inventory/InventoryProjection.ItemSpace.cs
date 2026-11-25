using DfoServer.Game.Inventory.Models;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection.Inventory;

internal sealed partial class InventoryProjection
{
    public async Task SynchronizeItemSpaceAsync(GameConnectionContext context, InventoryCommitReceipt snapshot)
    {
        bool CanSend() => context.Session.CanPublishInventory(snapshot);
        if (!CanSend()) return;
        // 编码及冻结在owner锁外完成；末尾ACK也属于同一个有界FIFO消息。
        var frames = ItemSpaceFrames(context, snapshot.Character.Inventory)
            .Append(new(1, (ushort)CmdPacketType.SYNC_ITEM_SPACE, new byte[] { 1 }, "inventory_sync_completed")).ToArray();
        await context.Sender.SendBatch(frames, CanSend, () => context.Session.CanContinueInventorySynchronization(snapshot));
    }

    internal async Task SynchronizeItemSpaceContentsAsync(GameConnectionContext context, InventoryCommitReceipt snapshot,
        IReadOnlySet<InventoryListType>? lists = null)
    {
        bool CanSend() => context.Session.CanPublishInventory(snapshot);
        if (!CanSend()) return;
        foreach (var frame in ItemSpaceFrames(context, snapshot.Character.Inventory, lists))
            await context.Sender.Send(frame.Kind, frame.Opcode, frame.Body.ToArray(), frame.Action, CanSend);
    }

    IEnumerable<GameConnectionSender.BatchFrame> ItemSpaceFrames(GameConnectionContext context, InventorySnapshot inventory,
        IReadOnlySet<InventoryListType>? lists = null)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // 恢复详情及完整容器；只读重放不重载数据库或改写资产。
        if (lists is null || lists.Contains(InventoryListType.Pet))
            yield return new(0, (ushort)NotiPacketType.CREATURE_ITEM_LIST, InventoryPackets.Creatures(inventory), "inventory_sync_creatures");
        if (lists is null || lists.Contains(InventoryListType.Main))
            yield return new(0, (ushort)NotiPacketType.ITEM_LIST, InventoryPackets.Full(inventory, now), "inventory_sync_main");
        foreach (var list in new[] { InventoryListType.Avatar, InventoryListType.Pet, InventoryListType.Equipment, InventoryListType.AccountCommon })
            if (lists is null || lists.Contains(list))
                yield return new(0, (ushort)NotiPacketType.ITEM_LIST, town.SpecialFull(context, inventory, list, now), "inventory_sync_container");
        if (lists is null || lists.Contains(InventoryListType.Avatar) || lists.Contains(InventoryListType.Equipment))
            yield return new(0, (ushort)NotiPacketType.SRC_AVATAR_INFO_OF_CLONE, ClearAvatarPackets.Sources(inventory), "inventory_sync_clone_sources");
        foreach (var frame in LockFrames(inventory, inventory.Items.Where(item => item.Position.List is
            (InventoryListType.Main or InventoryListType.Avatar or InventoryListType.Pet or InventoryListType.Equipment or InventoryListType.AccountCommon) &&
            (lists is null || lists.Contains(item.Position.List)))
            .Select(item => item.Position)))
            yield return frame;
    }
}
