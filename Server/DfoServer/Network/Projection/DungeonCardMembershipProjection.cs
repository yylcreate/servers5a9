using DfoServer.Network.Builders;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class DungeonCardMembershipProjection
{
    public static async Task RefreshAsync(GameConnectionContext context, bool includeOverview = true, DateTimeOffset? frozenAt = null)
    {
        var receipt = context.Session.CardMembershipForClient();
        if (receipt is null) return;
        bool CanSend() => context.Session.CanPublishCardMembership(receipt);
        var now = frozenAt ?? DateTimeOffset.UtcNow;
        if (includeOverview && context.Premiums is { } premiums) await premiums.ContractsAsync(receipt.Character, now, CanSend);
        else if (includeOverview) await context.Notify(NotiPacketType.PREMIUM_INFO_LIST,
            PremiumPackets.SelectEntries(receipt.Character.Inventory.AccountWallet, now, context.Session.PremiumPcRoom), "premium_info_committed", CanSend);
        await context.Reply(CmdPacketType.PREMIUM_SERVICE,
            DungeonCardMembershipPackets.DevilService0(receipt.Membership, now.ToUnixTimeSeconds()), "card_devil_service0_state", CanSend);
    }
}
