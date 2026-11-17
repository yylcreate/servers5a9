using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    static async Task RunBoardTimersAsync(FiendwarScript team)
    {
        var script = BoardScript(team);
        var initial = script.Rules[0];
        script = script with { Rules = script.Rules.SetItem(0, initial with { Actions = [.. initial.Actions,
            new(FiendwarOp.SetTimer, 14, 130, "move_enemy"),
            new(FiendwarOp.SetTimer, 16, 130, "move_enemy"),
            new(FiendwarOp.SetTimer, 18, 130, "move_enemy"),
            new(FiendwarOp.SetTimer, 9, 150, "move_enemy"),
            new(FiendwarOp.SetTimer, 14, 300, "top_create_enemy")] }) };
        await BoardTimerReplayAsync(script);
        await BoardGradeUpdateAsync(script);
        await BoardTimerWriteAsync(script, 1526, 0);
        foreach (int outcome in new[] { 0, 1, 2 })
            await BoardTimerWriteAsync(script, 1527, outcome);
    }

    static async Task BoardGradeUpdateAsync(FiendwarScript script)
    {
        var battle = BoardBattle(script);
        using var owner = new AccountOwners().Acquire("fiendwar-board-grade", () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new MemoryStream();
        var frames = new List<(ushort Opcode, byte[] Body)>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, opcode, _, body, _) => frames.Add((opcode, body.ToArray())));
        var context = BoardContext(owner, sender, stream, stop);
        await Post();
        var timers = context.FiendwarTimers;
        foreach (int grade in new[] { 1, 2, 3 })
        {
            frames.Clear();
            var field = battle.View.Fiendwar!;
            SetFiendwarState(battle, field with { Areas = field.Areas.SetItem(14, field.Areas[14] with {
                Enemy = field.Areas[14].Enemy!.Value with { Grade = grade } }) });
            await Post();
            var packet = frames.Single(frame => frame.Opcode == 1527).Body;
            var rows = Enumerable.Range(0, packet[0]).Select(index => packet.AsSpan(1 + index * 14, 14).ToArray()).ToArray();
            That(rows.All(row => BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(6)) == 1) &&
                BinaryPrimitives.ReadUInt32LittleEndian(rows.Single(row => row[0] == 14).AsSpan(10)) == (uint)(grade + 1),
                "纯Grade变化仅op1更新，RawFlags2/3/4按已证帧显示LV1/2/3");
            That(context.FiendwarEnemies[14].Grade == grade && context.FiendwarEnemies[14].Kind == 0 &&
                timers.Count == context.FiendwarTimers.Count && timers.All(row => context.FiendwarTimers[row.Key] == row.Value) &&
                frames.Where(frame => frame.Opcode == 1528).All(frame => frame.Body[0] == 0),
                "隐藏问号保留正确Grade，纯升级不删除敌军、不清原推进timer及End");
        }
        async Task Post()
        {
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    static async Task BoardTimerReplayAsync(FiendwarScript script)
    {
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.FromUnixTimeSeconds(1793410200));
        var battle = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar, clock: clock, fiendwar: script);
        using var owner = new AccountOwners().Acquire("fiendwar-board-timer-replay", () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new MemoryStream();
        var frames = new List<(ushort Opcode, byte[] Body)>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, opcode, _, body, _) => frames.Add((opcode, body.ToArray())));
        var context = BoardContext(owner, sender, stream, stop);
        await PostTwice();
        var original = context.FiendwarTimers;
        That(original.Count == 5 && original[(14, 0)] == new FiendwarTimerRow(14, 0, 1793410460, 260),
            "真实初始1528写出三路推进、无关区域及设施时钟");
        foreach (int radar in new[] { 1, 0 })
        {
            frames.Clear();
            clock.AdvanceWithoutCallbacks(7);
            BoardRadar(battle, radar);
            await PostTwice();
            var timers = frames.Where(row => row.Opcode == 1528).Select(row => BoardTimerRows(row.Body)).ToArray();
            That(timers.Length == 2 && timers[0].OrderBy(row => row.Area).SequenceEqual(
                new byte[] { 14, 16, 18 }.Select(area => original[(area, 0)])) && timers[1].Length == 0 &&
                context.FiendwarTimers.Count == original.Count && context.FiendwarTimers.All(row => original[row.Key] == row.Value),
                "头像删后加的同FIFO1528恢复原End/Duration，第二份相同快照不重发");
            That(frames.FindIndex(row => row.Opcode == 1526) < frames.FindIndex(row => row.Opcode == 1527) &&
                frames.FindIndex(row => row.Opcode == 1527) < frames.FindIndex(row => row.Opcode == 1528) &&
                sender.PendingBytes == 0, "保持1526、1527、1528包序并回收队列预算");
        }

        async Task PostTwice()
        {
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // 已真实写出初始timer，再暂停第二份含Operation2的单位帧；不以首份纯添加帧代替删除边界。
    static async Task BoardTimerWriteAsync(FiendwarScript script, ushort opcode, int outcome)
    {
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.FromUnixTimeSeconds(1793410200));
        var battle = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar, clock: clock, fiendwar: script);
        var owners = new AccountOwners();
        string account = "fiendwar-board-timer-write-" + opcode + outcome;
        using var owner = owners.Acquire(account, () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new BoardHeldStream(opcode, fail: outcome == 1, occurrence: 2);
        var frames = new List<(ushort Opcode, byte[] Body)>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, sent, _, body, _) => frames.Add((sent, body.ToArray())));
        var context = BoardContext(owner, sender, stream, stop);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        // 种入其它原生槽的已写水位，只检验1527的局部失效边界，不伪造Battle领域时钟。
        var otherSlots = new byte[] { 3, 4, 5, 6, 7, 8, 9, 12 }
            .Select(kind => new FiendwarTimerRow(14, kind, 1793410800, 600)).ToArray();
        sender.Post(0, 1528, FiendwarPackets.Timers(otherSlots), "fiendwar_board_timer_fixture", written: () =>
        {
            foreach (var row in otherSlots) context.FiendwarTimers = context.FiendwarTimers.SetItem((row.Area, row.Kind), row);
        });
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var original = context.FiendwarTimers;
        var enemies = context.FiendwarEnemies;
        frames.Clear();
        BoardRadar(battle, 1);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        That(ReferenceEquals(original, context.FiendwarTimers), "删除帧prepare及阻塞写期间不提前失效计时水位");
        // 已开始旧单位帧仍会写成，后续旧1528必须被revision守卫拒绝。
        BoardRadar(battle, 0);
        var barrier = sender.DrainAsync();
        using var replacement = outcome == 2 ? owners.Acquire(account, () => { }) : null;
        stream.Release.TrySetResult();
        if (outcome == 0)
            await barrier.WaitAsync(TimeSpan.FromSeconds(5));
        else
        {
            bool rejected = false;
            try { await barrier.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (IOException) when (outcome == 1) { rejected = true; }
            catch (InvalidOperationException error) when (outcome == 2 && error.Message == "Stale account generation") { rejected = true; }
            That(rejected, "实际写失败或在途owner接管使可靠屏障失败");
            await sender.DisposeAsync();
        }
        if (outcome != 0 || opcode == 1526)
        {
            That(ReferenceEquals(original, context.FiendwarTimers) && ReferenceEquals(enemies, context.FiendwarEnemies) &&
                sender.PendingBytes == 0 && (outcome != 1 || stop.IsCancellationRequested),
                "1526删除、1527写失败和旧owner均不改变已写计时缓存");
            return;
        }
        var deletes = BoardRows(frames.Single(row => row.Opcode == 1527).Body, enemy: true)
            .Where(row => row.Operation == 2).Select(row => row.Area).Order().ToArray();
        That(deletes.SequenceEqual(new byte[] { 14, 16, 18 }) && frames.All(row => row.Opcode != 1528) &&
            context.FiendwarTimers.Count == original.Count - deletes.Length &&
            original.All(row => deletes.Contains(row.Key.Area) && row.Key.Kind == 0
                ? !context.FiendwarTimers.ContainsKey(row.Key) : context.FiendwarTimers[row.Key] == row.Value),
            "旧revision删除成功即承认清零，仅失效实际删除area的kind0，保留其它area及kind2至9/12");
        frames.Clear();
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, battle.View, () => true);
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var restored = BoardTimerRows(frames.Single(row => row.Opcode == 1528).Body);
        That(restored.Where(row => row.Kind == 0).OrderBy(row => row.Area).SequenceEqual(
                deletes.Select(area => original[(area, 0)])) && sender.PendingBytes == 0,
            "旧1528被守卫跳过后，下一有效快照仍按原期限恢复推进时钟");
    }

    static FiendwarTimerRow[] BoardTimerRows(byte[] body)
    {
        That(body.Length == 1 + body[0] * 10, "1528行完整保留area/kind/截止/持续时间");
        return Enumerable.Range(0, body[0]).Select(index =>
        {
            int at = 1 + index * 10;
            return new FiendwarTimerRow(body[at], body[at + 1],
                BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 2)),
                BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 6)));
        }).ToArray();
    }
}
