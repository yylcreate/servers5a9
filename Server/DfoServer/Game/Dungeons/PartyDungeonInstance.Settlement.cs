using System.Collections.Immutable;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal sealed record DungeonPlayReport(ushort Actor, byte Rank, byte MaximumRank,
    ImmutableArray<ushort> Members, byte[] Body);

internal sealed record PartyDungeonSettlementWork(PartyMember Member, DungeonRunIdentity Identity,
    DungeonPlayReport Report, FormalDungeonSettlementResult? Result = null);

internal sealed partial class PartyDungeonInstance
{
    // 类型0/2在有至少两名成员时由客户端本地收尾，不保证再发191恢复。
    const byte PairedStoryType = 1;
    // 共同等待只属于原实例；各角色的上报及结算回执仍保留各自的Run和接取身份。
    readonly PartyDungeonSettlementWork?[] settlementReports = new PartyDungeonSettlementWork?[8];
    readonly byte[] storyPaused = new byte[8];
    readonly byte[] storyResumes = new byte[8];
    DungeonMap? storyMap;
    bool resultQueued;
    bool resultReleased;

    bool ResultReleased => Volatile.Read(ref resultReleased);
    internal bool ResultPending => Volatile.Read(ref resultQueued) && !ResultReleased;

    internal PartyDungeonNotice[] ReportStoryPause(GameSession session, FormalDungeonReceipt scene, byte state, byte type) =>
        Execute(current =>
        {
            var source = current.SingleOrDefault(member => ReferenceEquals(member.Actor.Session, session));
            if (source is null || !session.CanPublishNativeScene(scene) || state > 1 || type > 2) return [];
            SetStoryRoom(scene.Snapshot.CurrentMap);
            byte bit = (byte)(1 << type);
            if (state == 0)
            {
                if (type == PairedStoryType) storyPaused[source.Slot] |= bit;
                storyResumes[source.Slot] &= (byte)~bit;
                return StoryNotices(current, source.Actor.Character.Id, state, type).ToArray();
            }
            storyPaused[source.Slot] &= (byte)~bit;
            storyResumes[source.Slot] |= bit;
            return ReleaseStoryResumes(current);
        });

    void SetStoryRoom(DungeonMap? map)
    {
        if (map is not null && storyMap == map) return;
        storyMap = map;
        Array.Clear(storyPaused);
        Array.Clear(storyResumes);
    }

    PartyDungeonNotice[] ReleaseStoryResumes(PartyMember[] current)
    {
        // NOTI170的恢复分支也操作场景暂停开关；仅由实际成对的剧情类型阻挡共享恢复。
        if (storyPaused.Any(bits => bits != 0)) return [];
        var notices = new List<PartyDungeonNotice>();
        foreach (var member in party.Members)
        {
            byte bits = storyResumes[member.Slot];
            storyResumes[member.Slot] = 0;
            for (byte type = 0; type <= 2; type++)
                if ((bits & (1 << type)) != 0)
                    notices.AddRange(StoryNotices(current, member.Actor.Character.Id, 1, type));
        }
        return notices.ToArray();
    }

    static IEnumerable<PartyDungeonNotice> StoryNotices(PartyMember[] current, ushort actor, byte state, byte type) =>
        current.Select(member => new PartyDungeonNotice(PartyDungeonNoticeKind.Pause, member, current,
            member.Actor.Session.CurrentFormalDungeonScene(), Peer: actor, State: state, Option: type));

    internal bool RecordSettlementReport(GameSession session, DungeonPlayReport report) => Execute(current =>
    {
        var member = current.SingleOrDefault(candidate => ReferenceEquals(candidate.Actor.Session, session));
        if (member is null || session.CapturePartySettlementReport(report) is not { } identity || identity.InstanceId != Id)
            return false;
        if (settlementReports[member.Slot] is { } previous)
        {
            if (previous.Member != member || previous.Result is not null && previous.Identity != identity) return false;
            if (previous.Identity == identity) return previous.Report.Body.AsSpan().SequenceEqual(report.Body);
        }
        if (ResultReleased) return false;
        settlementReports[member.Slot] = new(member, identity, report);
        Volatile.Write(ref resultQueued, true);
        return true;
    });

    internal PartyDungeonSettlementWork[] ReadReadySettlement() =>
        ResultPending && Members.Any(member => member.IsCurrent() && ReferenceEquals(member.Actor.Session.PartyDungeon, this))
            ? Execute(ReadySettlement) : [];

    PartyDungeonSettlementWork[] ReadySettlement(PartyMember[] current)
    {
        if (ResultReleased || storyPaused.Any(bits => bits != 0) || pendingDeath is not null || pendingScene is not null ||
            current.Any(member => settlementReports[member.Slot] is not { } work || work.Member != member ||
                member.Actor.Session.CapturePartySettlementReport(work.Report) != work.Identity)) return [];
        return current.Select(member => settlementReports[member.Slot]!).ToArray();
    }

    internal bool RecordSettlementCommit(PartyDungeonSettlementWork work, FormalDungeonSettlementResult? result) =>
        Execute(current =>
        {
            int slot = work.Member.Slot;
            if (!current.Contains(work.Member) || !ReferenceEquals(settlementReports[slot], work)) return false;
            if (result?.Receipt is not { } receipt)
            {
                // 不把未通过业务检查的报告当作已结算；其它角色已提交的回执仍可续用。
                settlementReports[slot] = null;
                return false;
            }
            if (receipt.PartySlot != slot || receipt.Snapshot.Identity != work.Identity)
                throw new InvalidOperationException("组队结算回执不属于原成员报告");
            settlementReports[slot] = work with { Result = result };
            return true;
        });

    internal PartyDungeonSettlementWork[] ReleaseSettlement() => Execute(current =>
    {
        var ready = ReadySettlement(current);
        if (ready.Length == 0 || ready.Any(work => work.Result is null)) return [];
        Volatile.Write(ref resultReleased, true);
        foreach (var work in ready)
            settlementReports[work.Member.Slot] = work with { Result = null };
        return ready;
    });
}
