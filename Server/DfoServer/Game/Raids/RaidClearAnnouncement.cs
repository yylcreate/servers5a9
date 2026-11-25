namespace DfoServer.Game.Raids;

internal sealed record RaidClearAnnouncement(Guid Instance, Guid Event, RaidKind Kind, int Phase,
    byte Server, string TeamName, string LeaderName, RaidActor? GuideRecipient);

internal sealed partial class AntonRaidBattle
{
    Action<RaidClearAnnouncement>? announceClear;
    RaidClearAnnouncement? clearAnnouncement;
    bool clearAnnouncementClaimed;

    // 开团时冻结真实模式和文字；后续离线、散团不能撤回已经提交的胜利。
    internal void ConfigureClearAnnouncement(RaidParty party, Action<RaidClearAnnouncement>? publish)
    {
        lock (gate)
        {
            if (clearAnnouncement is not null) throw new InvalidOperationException("攻坚公告身份已经绑定");
            clearAnnouncement = new(Instance, Guid.Empty, Kind, -1, party.Channel.ServerIndex,
                party.Title, party.LeaderName, party.Guide ? party.Members.Single(row => row.Actor.Character == party.Leader).Actor : null);
            announceClear = publish;
        }
    }

    // 仅在原候选及持久回执验证成功后、持有Battle gate时调用。
    void SealClearAnnouncement(Guid completedEvent, int phase)
    {
        if (phase + 1 == PhaseCount && clearAnnouncement is { Event: var original } && original == Guid.Empty)
            clearAnnouncement = clearAnnouncement with { Event = completedEvent, Phase = phase };
    }

    // 调用方必须已释放账号、结算和Battle锁。领取属于原实例，不依赖每成员投影或领奖状态。
    internal void PublishClearAnnouncement()
    {
        RaidClearAnnouncement notice;
        Action<RaidClearAnnouncement> publish;
        lock (gate)
        {
            if (clearAnnouncementClaimed || announceClear is null || clearAnnouncement is not { } candidate || candidate.Event == Guid.Empty) return;
            clearAnnouncementClaimed = true;
            notice = candidate;
            publish = announceClear;
        }
        publish(notice);
    }
}
