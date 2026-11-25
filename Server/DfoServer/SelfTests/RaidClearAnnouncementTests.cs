using System.Collections.Immutable;
using System.Buffers.Binary;
using DfoServer.Game.Characters;
using System.Net;
using System.Net.Sockets;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class RaidClearAnnouncementTests
{
    internal static void CheckChat(byte[] body, string challenge)
    {
        That(body.Length > 5 && body[0] == 2 && BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(1)) == body.Length - 5,
            "特殊副本公告使用NOTI502/type2及真实CP936字节长度");
        string text = CharacterName.Encoding.GetString(body, 5, body.Length - 5);
        That(text.StartsWith("恭喜", StringComparison.Ordinal) && text.EndsWith($"成功通关{challenge}！", StringComparison.Ordinal),
            "公告只含角色显示名和本次玩法，不含账号或内部事件键");
    }
    internal static void RunCore()
    {
        int before = Count;
        foreach (var kind in Enum.GetValues<RaidKind>())
        foreach (bool guide in new[] { false, true })
            Bytes(RaidClearAnnouncementPackets.Body(kind, "团队", "勇士", guide),
                [(byte)kind, 0, 0, 0, 4, 0, 0, 0, 0xCD, 0xC5, 0xB6, 0xD3,
                 4, 0, 0, 0, 0xD3, 0xC2, 0xCA, 0xBF, guide ? (byte)1 : (byte)0, 0],
                "626四种玩法及团队/引导均保留两个i32字节长度CP936串和两个u8");
        Reject<ArgumentOutOfRangeException>(() => RaidClearAnnouncementPackets.Body((RaidKind)4, "A", "B", false), "拒绝未知玩法");
        Reject<ArgumentOutOfRangeException>(() => RaidClearAnnouncementPackets.Body(RaidKind.Luke, new string('A', 256), "B", false), "256字节到达原生容量边界必须拒绝");
        That(RaidClearAnnouncementPackets.Body(RaidKind.Luke, new string('A', 255), "B", false).Length == 270, "严格小于256字节的边界合法");
        using var world = new EquipmentUpgradeAnnouncementTests.World();
        var leader = world.Add("clear-leader", "Leader", 2, 10);
        var peer = world.Add("clear-peer", "Peer", 2, 11);
        var other = world.Add("clear-other", "Other", 3, 10);
        var loading = world.Add("clear-loading", "Loading", 2, 12, ready: false);
        var roster = world.Add("clear-roster", "Roster", 2, 13, select: false);
        using var log = new ServerLog(Path.Combine(world.Root, "Logs"));
        var projection = new RaidClearAnnouncementProjection(world.Online, log);
        var actor = new RaidActor(leader.Session, leader.Owner, leader.Session.SelectionEpoch,
            leader.Session.Selected!.Id, "Leader", new(2, 10));
        Lifecycle(actor);
        var notice = new RaidClearAnnouncement(Guid.NewGuid(), Guid.NewGuid(), RaidKind.Luke, 1, 2, "Original Team", "Leader", null);
        projection.Publish(notice);
        That(leader.Pending.Count == 1 && peer.Pending.Count == 1 && other.Pending.Count == 0 && loading.Pending.Count == 0 && roster.Pending.Count == 0,
            "团队公告跨频道但不跨服务器组，未就绪/选角连接不收");
        That(peer.Pending[0].Opcode == 626 && ReferenceEquals(peer.Pending[0].Body, leader.Pending[0].Body), "所有接收者共用一个只读包体");
        leader.Session.ReturnToRoster();
        That(peer.Pending[0].Current() && !leader.Pending[0].Current(), "队长离线/退选角不撤销其他接收者的历史胜利，本人旧epoch失效");
        peer.Session.ReturnToRoster(); peer.Session.Select(0); peer.Session.MarkReady();
        That(!peer.Pending[0].Current(), "同角色重选不能复活旧排队公告");
        var guideActor = new RaidActor(peer.Session, peer.Owner, peer.Session.SelectionEpoch, peer.Session.Selected!.Id, "Peer", new(2, 11));
        projection.Publish(notice with { GuideRecipient = guideActor, LeaderName = "Peer" });
        That(peer.Pending.Count == 2 && leader.Pending.Count == 1 && peer.Pending[^1].Current() && peer.Pending[^1].Body[^2] == 1,
            "引导按正式模式只发原本人，单人文案使用第二字符串");
        using (world.Owners.Acquire(peer.Owner.Account, () => { }))
            That(!peer.Pending[^1].Current(), "接管使原连接公告守卫失效");
        Console.WriteLine($"RaidClearAnnouncementTests: {Count - before} passed");
    }

    static void Lifecycle(RaidActor actor)
    {
        var policy = new LukeRaidCompletionPolicy("fixture/announcement", 2,
            new(DayOfWeek.Sunday, new(6, 0), TimeSpan.FromHours(8)),
            Enumerable.Range(0, 2).Select(phase => new LukePhaseCompletionPolicy(0, 2,
                new("fixture/announcement", [new(0, 1, [new(1, 1)], [])], new(0, (byte)phase, 0, 0, 0, 0)))).ToImmutableArray(),
            LukeParticipationCutoff.TerminalCommittedFacts);
        var battle = new AntonRaidBattle(global::DfoServer.AntonRaidBattleTests.Script(10, 20), kind: RaidKind.Luke, completion: policy);
        That(battle.JoinStart(actor), "原成员加入合成正式结算实例");
        var notices = new List<RaidClearAnnouncement>();
        battle.ConfigureClearAnnouncement(new(1, 1, "Frozen Team", "Frozen Team"u8.ToArray(), actor.Channel,
            actor.Character, [new(actor, 0, 1)], 8, 1), notices.Add);
        for (int phase = 0; phase < 2; phase++)
        {
            var run = new DungeonRunIdentity(actor.Character, 0, 1, Guid.NewGuid(), 1);
            using var reservation = battle.ReserveDungeon(new(battle.Instance, phase, 1, RaidKind.Luke), (uint)(phase == 0 ? 10 : 20), [(actor, run)]);
            That(reservation is not null, "阶段使用真实预留Run");
            reservation!.Install();
            battle.CompleteLukeDungeon([(actor, new(run, (uint)(phase == 0 ? 10 : 20), [Guid.NewGuid()])
                { ClearMap = new DungeonMap("boss", new(0, 0), 77, "fixture/announcement.map") })]);
            var candidate = battle.PendingLukeSettlement()!;
            battle.PublishClearAnnouncement();
            That(notices.Count == 0, "最终候选在持久回执确认前不公告");
            var receipt = new LukePhaseCommit(candidate.Members.Select(member => new RaidPhaseEligibility(candidate.Instance,
                candidate.RaidType, phase, candidate.Event, candidate.Anchor.ToUnixTimeSeconds(), member.Character,
                phase == 1, false, "fixture/no-reward", candidate.Policy.Rewards.Source, candidate.Week, candidate.Policy.Rewards.Offers)).ToImmutableArray());
            Reject<InvalidDataException>(() => battle.AcceptLukeSettlement(candidate, receipt with
                { Members = receipt.Members.SetItem(0, receipt.Members[0] with { Event = Guid.NewGuid() }) }), "错误事件回执不能产生公告");
            battle.AcceptLukeSettlement(candidate, receipt);
            Parallel.For(0, 16, _ => battle.PublishClearAnnouncement());
            That(notices.Count == phase && (phase == 0 || battle.View.State != AntonRaidBattleState.Completed),
                "第一阶段不播，最终持久结算后立即播一次，无需等待旧Run退出或翻牌");
            battle.AcceptLukeSettlement(candidate, receipt);
            battle.PublishClearAnnouncement();
            That(notices.Count == phase, "重复SQL回执和重复投影不重播");
            battle.ReleaseDungeon(actor, run.InstanceId);
        }
        That(notices is [{ Phase: 1, TeamName: "Frozen Team", LeaderName: "Leader" }] && notices[0].Event != Guid.Empty,
            "公告绑定原实例终局Event及冻结文字");
    }

    internal static async Task RunTransportAsync()
    {
        using var world = new EquipmentUpgradeAnnouncementTests.World();
        var slow = world.Add("notice-slow", "Slow", 2, 10);
        var fast = world.Add("notice-fast", "Fast", 2, 11);
        using var log = new ServerLog(Path.Combine(world.Root, "Logs"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpPeer(((IPEndPoint)listener.LocalEndpoint).Port);
        using var socket = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var slowStop = new CancellationTokenSource();
        using var fastStop = new CancellationTokenSource();
        using var heldStream = new GameSenderBudgetTests.HeldStream();
        await using var slowSender = new GameConnectionSender(slow.Owner, heldStream, slowStop, 0, (_, _, _, _, _) => { });
        await using var fastSender = new GameConnectionSender(fast.Owner, socket.GetStream(), fastStop, 0, (_, _, _, _, _) => { });
        world.Online.RegisterConnection(1, slow.Session, (_, _, _) => throw new InvalidOperationException("unguarded"),
            guardedProbe: (opcode, body, action, guard) => slowSender.TryPost(0, opcode, body, action, guard));
        world.Online.RegisterConnection(2, fast.Session, (_, _, _) => throw new InvalidOperationException("unguarded"),
            guardedProbe: (opcode, body, action, guard) => fastSender.TryPost(0, opcode, body, action, guard));
        var held = slowSender.Send(0, 22, [0], "hold-before-announcement");
        await heldStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var projection = new RaidClearAnnouncementProjection(world.Online, log);
        projection.Publish(new(Guid.NewGuid(), Guid.NewGuid(), RaidKind.Luke, 1, 2, "Team", "Leader", null));
        await fastSender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        peer.Expect(0, 626, [1, 0, 0, 0, 4, 0, 0, 0, 84, 101, 97, 109,
            6, 0, 0, 0, 76, 101, 97, 100, 101, 114, 0, 0]);
        That(!held.IsCompleted && slowSender.PendingBytes <= GameConnectionSender.MaxPendingBytes,
            "原生626经真实发送泵及TCP帧/CRC/sequence核对，慢连接不阻塞同组其他频道");
        slow.Session.ReturnToRoster();
        heldStream.Release.TrySetResult();
        await held.WaitAsync(TimeSpan.FromSeconds(5));
        await slowSender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        That(heldStream.Frames.Count == 1 && slowSender.PendingBytes == 0,
            "实际写前守卫丢弃退选角后的旧公告并归还队列额度");
    }
}
