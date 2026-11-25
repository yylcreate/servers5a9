using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class RaidClearAnnouncementProjection(OnlineSessionDirectory online, ServerLog log)
{
    internal void Publish(RaidClearAnnouncement notice)
    {
        try
        {
            byte[] body = RaidClearAnnouncementPackets.Body(notice.Kind, notice.TeamName, notice.LeaderName, notice.GuideRecipient is not null);
            int queued;
            if (notice.GuideRecipient is { } actor)
            {
                var target = online.FindConnectionByCharacterId(actor.Character);
                var current = target is not null && ReferenceEquals(target.Session, actor.Session)
                    ? target.Session.CaptureServerBroadcastGuard(notice.Server) : null;
                queued = current is not null && target!.GuardedProbe?.Invoke((ushort)NotiPacketType.CLEAR_RAID_BUFF,
                    body, "raid_clear_announcement", () => actor.IsCurrent && current()) == true ? 1 : 0;
            }
            else
                queued = online.PostServerGroup(notice.Server, (ushort)NotiPacketType.CLEAR_RAID_BUFF,
                    body, "raid_clear_announcement", static () => true);
            log.Write("raid_clear_announcement", new { notice.Instance, notice.Event, notice.Kind, notice.Phase,
                notice.Server, Guide = notice.GuideRecipient is not null, Queued = queued });
        }
        catch (Exception error)
        {
            // 展示失败不得重试已经提交的胜利或整批重播，奖励及原战况发布继续执行。
            log.Write("raid_clear_announcement_failed", new { notice.Instance, notice.Event, Reason = error.GetType().Name, error.Message });
        }
    }
}
