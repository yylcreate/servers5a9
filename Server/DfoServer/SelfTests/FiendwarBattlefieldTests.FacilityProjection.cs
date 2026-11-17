using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using DfoServer.Network;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    static async Task RunFacilityProjectionAsync(FiendwarScript team, FiendwarScript guide)
    {
        int before = Count;
        foreach (var (source, route) in new[] { (team, 0), (guide, 0), (guide, 1) })
        {
            // 在已有真实资源克隆上同时保留事件和时钟，验证三种投影水位互不覆盖。
            var script = EventScript(source);
            var initial = script.Rules[0];
            script = script with { Rules = script.Rules.SetItem(0, initial with {
                Actions = initial.Actions.Add(new(FiendwarOp.SetTimer, script.Areas.Keys.Min(), 60, "move_enemy")) }) };
            await FacilityConnectionAsync(script, route);
        }
        await FacilityGuardAsync(BoardScript(team));
        foreach (int outcome in new[] { 0, 1, 2 })
            await FacilityActiveWriteAsync(BoardScript(team), outcome);
        Console.WriteLine($"PASS {Count - before} 漩涡设施状态差量与发送边界断言");
    }

    static async Task FacilityConnectionAsync(FiendwarScript script, int route)
    {
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.FromUnixTimeSeconds(1793410200));
        var battle = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar, clock: clock,
            fiendwar: script, fiendwarRoute: route);
        using var owner = new AccountOwners().Acquire("fiendwar-facility-" + script.Guide + route, () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new GameSenderBudgetTests.HeldStream();
        var frames = new List<(ushort Opcode, byte[] Body)>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, opcode, _, body, _) => frames.Add((opcode, body.ToArray())));
        var context = BoardContext(owner, sender, stream, stop);
        var held = sender.Send(0, 2, [1], "fiendwar_facility_fixture_hold");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        That(context.FiendwarFacilityDisplays.Count == 0 && context.FiendwarFacilityDisplayInstance == Guid.Empty,
            "两份相同设施快照入队不提前确认水位");
        stream.Release.TrySetResult();
        await held.WaitAsync(TimeSpan.FromSeconds(5));
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        CheckFacilities(complete: true);
        That(context.FiendwarFacilityDisplayInstance == battle.Instance && context.FiendwarFacilityDisplays.Count == 8 &&
            context.FiendwarFacilityDisplays.Values.All(value => value == 0),
            "首次八个零设施完整写出，同FIFO第二份相同快照不重复设施消息");
        That(Rows().Count(row => row.Id is >= 121 and <= 125) == 5 && frames.Count(row => row.Opcode == 1524) == 1,
            "设施差量不吞同帧的真实初始电影与预警");
        uint remaining = BinaryPrimitives.ReadUInt32LittleEndian(frames.Single(row => row.Opcode == 597).Body.AsSpan(1));
        frames.Clear();
        clock.Advance(1);
        owner.Execute(() => { context.FiendwarTimers = context.FiendwarTimers.Clear(); return true; });
        await Post();
        CheckFacilities(complete: false);
        That(BinaryPrimitives.ReadUInt32LittleEndian(frames.Single(row => row.Opcode == 597).Body.AsSpan(1)) == remaining - 1 &&
            frames.Any(row => row.Opcode == 1528 && row.Body[0] > 0) &&
            frames.All(row => row.Opcode != 1524) && Rows().All(row => row.Id is < 121 or > 125),
            "仅时钟推进和区域时钟恢复继续发送597/1528，不重放设施或电影预警");
        foreach (int value in new[] { 1, 0 })
        {
            frames.Clear();
            That(battle.SetMechanism(battle.Instance, battle.View.Revision, "[top outpost state]", value) is not null,
                "沿原Battle机制入口提交设施合法状态变化");
            await Post();
            That(Rows().Where(row => row.Id is >= 81 and <= 88).ToArray() is [var facility] &&
                facility == (83u, (uint)value) && context.FiendwarFacilityDisplays[83] == value,
                "设施0到1再到0各完整发送真实变化，其他七个设施不重发");
        }
        frames.Clear();
        sender.Post(0, 1522, [], "fiendwar_facility_stale_start", () => false, context.ResetFiendwarFacilityDisplay);
        await Post();
        CheckFacilities(complete: false);
        That(frames.All(row => row.Opcode != 1522) && context.FiendwarFacilityDisplays.Count == 8,
            "未写出的START不清设施显示水位");
        frames.Clear();
        sender.Post(0, 1522, [], "fiendwar_facility_restart", () => true, context.ResetFiendwarFacilityDisplay);
        await Post();
        CheckFacilities(complete: true);
        That(frames.FindIndex(row => row.Opcode == 1522) < frames.FindIndex(row => row.Opcode == 1530) &&
            frames.All(row => row.Opcode != 1524) && Rows().All(row => row.Id is < 121 or > 125),
            "同实例START成功后完整恢复设施，并保持历史电影预警水位");
        frames.Clear();
        var next = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar, clock: clock,
            fiendwar: script, fiendwarRoute: route);
        RaidCombatProjection.PostFiendwarSnapshot(context, next, next.View, () => true);
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        CheckFacilities(complete: true);
        That(context.FiendwarFacilityDisplayInstance == next.Instance && context.FiendwarFacilityDisplays.Count == 8 &&
            context.FiendwarEventDisplayInstance == next.Instance && frames.Count(row => row.Opcode == 1524) == 1 &&
            Rows().Count(row => row.Id is >= 121 and <= 125) == 5 && sender.PendingBytes == 0,
            "新实例先写预警也不冒认设施水位，相同值仍完整同步，事件各发一次");

        async Task Post()
        {
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        (uint Id, uint Value)[] Rows() => frames.Where(row => row.Opcode == 1530)
            .SelectMany(row => EventSymbolRows(row.Body)).ToArray();
        void CheckFacilities(bool complete) => That(Rows().Where(row => row.Id is >= 81 and <= 88)
            .Select(row => row.Id).Order().SequenceEqual(complete ? Enumerable.Range(81, 8).Select(id => (uint)id) : Enumerable.Empty<uint>()),
            complete ? "设施恢复完整八行且无重复" : "普通重放没有未变化设施行");
    }

    static async Task FacilityGuardAsync(FiendwarScript script)
    {
        var battle = BoardBattle(script);
        using var owner = new AccountOwners().Acquire("fiendwar-facility-guard", () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new GameSenderBudgetTests.HeldStream();
        var frames = new List<(ushort Opcode, byte[] Body)>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, opcode, _, body, _) => frames.Add((opcode, body.ToArray())));
        var context = BoardContext(owner, sender, stream, stop);
        var held = sender.Send(0, 2, [1], "fiendwar_facility_guard_hold");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        BoardRadar(battle, 1);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => false);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, BoardBattle(script).View, () => true);
        stream.Release.TrySetResult();
        await held.WaitAsync(TimeSpan.FromSeconds(5));
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        That(frames.All(row => row.Opcode != 1530) && context.FiendwarFacilityDisplays.Count == 0 &&
            context.FiendwarFacilityDisplayInstance == Guid.Empty,
            "写前旧revision、失效actor及错误实例不占设施水位");
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        That(frames.Where(row => row.Opcode == 1530).SelectMany(row => EventSymbolRows(row.Body))
            .Count(row => row.Id is >= 81 and <= 88) == 8 && context.FiendwarFacilityDisplays[81] == 1,
            "失效队列不吞最新完整设施快照");
    }

    // 0成功、1真实帧写失败、2写入中owner被替换；只阻塞1530，不用睡眠猜竞态。
    static async Task FacilityActiveWriteAsync(FiendwarScript script, int outcome)
    {
        var battle = BoardBattle(script);
        var owners = new AccountOwners();
        string account = "fiendwar-facility-active-" + outcome;
        using var owner = owners.Acquire(account, () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new BoardHeldStream(1530, fail: outcome == 1);
        var frames = new List<byte[]>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, opcode, _, body, _) => { if (opcode == 1530) frames.Add(body.ToArray()); });
        var context = BoardContext(owner, sender, stream, stop);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        That(context.FiendwarFacilityDisplays.Count == 0, "实际1530仍阻塞时不确认设施水位");
        That(battle.SetMechanism(battle.Instance, battle.View.Revision, "[top outpost state]", 1) is not null,
            "1530慢写期间提交新的设施revision");
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        var barrier = sender.DrainAsync();
        using var replacement = outcome == 2 ? owners.Acquire(account, () => { }) : null;
        stream.Release.TrySetResult();
        if (outcome == 1)
        {
            await stream.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool failed = false;
            try { await barrier.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (IOException) { failed = true; }
            That(failed, "1530实际写失败使可靠队列屏障失败，不能伪装成功");
            await sender.DisposeAsync();
        }
        else if (outcome == 2)
        {
            bool stale = false;
            try { await barrier.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (InvalidOperationException error) when (error.Message == "Stale account generation") { stale = true; }
            That(stale, "1530在途owner被替换后原发送泵拒绝Written");
            await sender.DisposeAsync();
        }
        else
            await barrier.WaitAsync(TimeSpan.FromSeconds(5));
        if (outcome == 0)
        {
            That(frames.Count == 2 && EventSymbolRows(frames[0]).Count(row => row.Id is >= 81 and <= 88) == 8 &&
                EventSymbolRows(frames[1]).Where(row => row.Id is >= 81 and <= 88).ToArray() is [var changed] &&
                changed == (83u, 1u) && context.FiendwarFacilityDisplays[83] == 1 && sender.PendingBytes == 0,
                "已开始旧帧成功仍记真实已写基线，下一revision仅补真实设施边沿");
        }
        else
        {
            That(context.FiendwarFacilityDisplayInstance == Guid.Empty && context.FiendwarFacilityDisplays.Count == 0 &&
                sender.PendingBytes == 0 && (outcome != 1 || stop.IsCancellationRequested),
                "实际1530写失败或在途owner失效不确认设施水位，并回收发送预算");
        }
    }
}
