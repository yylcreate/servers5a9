using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Marriage;

internal static class MarriageRefundPlanner
{
    public static IReadOnlyList<MailboxDelivery> Create(MarriageRecord before, ImmutableArray<MarriageWeddingRefund> ledger,
        Func<ushort, MailboxRecipient?> findRecipient, ItemCatalog items, DateTimeOffset time)
    {
        List<MailboxDelivery> result = [];
        foreach (var refund in ledger)
        {
            var recipient = findRecipient(refund.CharacterId) ?? throw new InvalidOperationException("婚礼退款角色不存在");
            ImmutableArray<InventoryItem> attachments = [];
            if (refund.Item.Count > 0)
            {
                var template = items.Get(refund.Item.ItemId);
                attachments = [InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Main, 0),
                    InventoryRewardGrantService.Create(template, refund.Item.Count, time))];
            }
            uint remaining = refund.Gold;
            int part = 0;
            do
            {
                uint gold = Math.Min(remaining, 100_000_000u);
                result.Add(new($"marriage:{before.Id:N}:{before.Wedding!.Id:N}:refund:{refund.CharacterId}:{refund.GiftId:N}:{part}",
                    recipient, "结婚系统", "婚礼取消，退还实际支付的费用。", gold, part == 0 ? attachments : [], time.ToUnixTimeSeconds()));
                remaining -= gold;
                part++;
            } while (remaining > 0);
        }
        return result;
    }
}
