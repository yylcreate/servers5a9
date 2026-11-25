using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class DungeonClearAnnouncementProjection
{
    internal static void Personal(GameConnectionContext context, FormalDungeonReceipt receipt, string challenge)
    {
        byte server = context.Channel.ServerIndex;
        var current = context.Session.CaptureServerBroadcastGuard(server);
        if (current is null || !context.Session.TryClaimDungeonClearAnnouncement(receipt)) return;
        context.Sender.Post(0, (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE,
            ServerNoticePackets.Chat($"恭喜{receipt.Character.Name}成功通关{challenge}！"), "dungeon_clear_announcement", current);
    }

    internal static void Despair(GameConnectionContext context, DungeonDespairClearReceipt receipt, OnlineSessionDirectory? online)
    {
        if (!context.Session.TryClaimDungeonClearAnnouncement(receipt.Dungeon)) return;
        string text = $"恭喜{receipt.Commit.Character.Name}成功通关绝望之塔第{receipt.Pending.Entry.Layer}层！";
        byte[] body = ServerNoticePackets.Chat(text);
        if (receipt.Pending.Entry.Layer == 100 && online is not null)
            online.PostServerGroup(context.Channel.ServerIndex, (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE,
                body, "despair_clear_announcement", static () => true);
        else if (context.Session.CaptureServerBroadcastGuard(context.Channel.ServerIndex) is { } current)
            context.Sender.Post(0, (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE, body, "despair_clear_announcement", current);
    }

    internal static void Special(GameConnectionContext context, FormalDungeonReceipt receipt)
    {
        // 只取本次正式准入的模式，不按编号或组队人数猜测；魔界大战战役和TAG另有终局回执。
        if (receipt.Entry.RaidEntry is not null || receipt.Entry.IsPractice) return;
        string? challenge = receipt.Entry.IsTayberrs ? "泰波尔斯" :
            receipt.Entry.Hope is not null ? "代号：希望" :
            receipt.Entry.DungeonId == EvildomWarChallengeEntryPolicy.DungeonId ? "魔界大战挑战模式" : null;
        if (challenge is not null) Personal(context, receipt, challenge);
    }
}
