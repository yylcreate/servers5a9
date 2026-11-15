using DfoServer.Game.Inventory.Models;
using DfoServer.Network.Builders;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class ClearRewardProjection
{
    internal static async Task PublishAsync(GameConnectionContext context, ClearRewardDelivery? delivery, Func<bool> guard)
    {
        if (delivery is null) return;
        bool Current() => guard() && context.Owner.Execute(() => ReferenceEquals(context.Session.Selected, delivery.Character));
        foreach (var group in delivery.Inventory.ChangedSlots.GroupBy(slot => slot.List).OrderBy(group => group.Key))
            await context.Notify(NotiPacketType.UPDATE_ITEM_LIST, InventoryPackets.Delta(delivery.Character.Inventory,
                group.Key, [..group]), "clear_reward_inventory", Current);
        if (!delivery.MailIds.IsEmpty)
            await context.Notify(NotiPacketType.MAILBOX_ALARM, MailboxPackets.Alarm(), "clear_reward_overflow", Current);
    }
}
