using System.Collections.Immutable;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    static void VerifyFailuresAndProduction(FiendwarScript script)
    {
        var engine = new FiendwarBattlefield(script, new());
        var now = DateTimeOffset.FromUnixTimeSeconds(1793410200);
        var initial = engine.Create(Guid.NewGuid(), now, 1283).State;
        var empty = initial with { Areas = initial.Areas.ToImmutableDictionary(row => row.Key, _ => new FiendwarAreaState()),
            Timers = initial.Timers.Clear(), Merchant = null, NextUnit = 500 };
        var monster = Target(13, 101, 201, FiendwarTargetSide.Monster);
        var occupied = empty with { Areas = empty.Areas.SetItem(13, new(new(101, 4), new(201, 1), true, true))
                .SetItem(12, new(Enemy: new(102, 2))),
            Timers = empty.Timers.Add(new("move_enemy", 13), new(now, now.AddSeconds(1))) };
        var context = Context(monster);
        var blocked = engine.Tick(occupied, now.AddSeconds(1), context).State;
        That(blocked.FailedTargets.GetValueOrDefault(13) == context[13] && blocked.Areas[13].Enemy == new FiendwarUnit(101, 4, 2) &&
            blocked.Areas[13].Monster?.Serial == 201 && blocked.Areas[12].Enemy?.Serial == 102 && blocked.PendingMoves.Count == 1,
            "被吃中立遭遇立即失败且军团升级一次，堵路时完整保留原中立和两军团");
        var retried = engine.Tick(blocked, now.AddSeconds(6), context).State;
        That(retried.Areas[13].Enemy == blocked.Areas[13].Enemy && retried.Areas[13].Monster == blocked.Areas[13].Monster &&
            retried.NextUnit == blocked.NextUnit && retried.RandomState == blocked.RandomState && retried.PendingMoves.Count == 1,
            "5秒重试不重复升级、不重抽Kind、不吞堵路军团");
        var freed = retried with { Areas = retried.Areas.SetItem(12, new()) };
        var moved = engine.Tick(freed, now.AddSeconds(11), context).State;
        That(moved.Areas[13] is { Enemy: null, Monster: null } && moved.Areas[12].Enemy == new FiendwarUnit(101, 4, 2) &&
            moved.PendingMoves.IsEmpty, "腾位后整条原移动安装，原中立只在成功推进时消费");
        var immediatelyFreed = blocked with { Areas = blocked.Areas.SetItem(12, new()) };
        var lateMove = engine.Tick(immediatelyFreed, now.AddSeconds(400), context).State;
        var steppedMove = immediatelyFreed;
        for (int second = 6; second <= 400; second++) steppedMove = engine.Tick(steppedMove, now.AddSeconds(second), context).State;
        That(Equivalent(lateMove, steppedMove), "迟到tick与分步tick的待推进、派生行军截止及随机状态相同");

        var plain = empty with { Areas = empty.Areas.SetItem(13, new(Enemy: new(301, 1))),
            Timers = empty.Timers.Add(new("move_enemy", 13), new(now, now.AddSeconds(1))) };
        That(engine.Tick(plain, now.AddSeconds(1)).State.Areas[12].Enemy == new FiendwarUnit(301, 1),
            "纯空格推进不升级军团");
        var cap = occupied with { Areas = occupied.Areas.SetItem(13, occupied.Areas[13] with { Enemy = new(101, 4, 3) }) };
        That(engine.Tick(cap, now.AddSeconds(1), context).State.Areas[13].Enemy?.Grade == 3, "动态军团升级封顶三级");

        var pursued = Target(12, 102, 0, FiendwarTargetSide.Enemy);
        var chase = plain with { Areas = plain.Areas.SetItem(12, new(Enemy: new(102, 2), Occupied: true))
            .SetItem(8, new(Enemy: new(103, 3))) };
        var chaseContext = Context(pursued);
        var chain = engine.Tick(chase, now.AddSeconds(1), chaseContext).State;
        That(chain.FailedTargets.GetValueOrDefault(12) == chaseContext[12] && chain.Areas[12].Enemy == new FiendwarUnit(102, 2, 2) &&
            chain.Areas[8].Enemy == new FiendwarUnit(103, 3) && chain.PendingMoves.Count == 2 &&
            chain.Areas.Values.Count(area => area.Enemy is not null) == 3,
            "追赶只使有效攻略原Run失败，空闲前军堵路不能被强推，整链无吞并");
        foreach (var route in new[] { (Back: 24, Front: 20, To: 14, Prefix: "top", Anchor: 19),
            (Back: 0, Front: 25, To: 16, Prefix: "mid", Anchor: 21),
            (Back: 26, Front: 22, To: 18, Prefix: "bot", Anchor: 23) })
        {
            // 中路25没有另一条原资源Move可追入，直接触发其原截止，覆盖相同完整规则安装。
            var frontTarget = Target(route.Front, 202, 0, FiendwarTargetSide.Enemy);
            var laneAreas = empty.Areas.SetItem(route.Front, new(Enemy: new(202, 2), Occupied: true));
            if (route.Back != 0) laneAreas = laneAreas.SetItem(route.Back, new(Enemy: new(201, 1)));
            var laneState = empty with { Areas = laneAreas,
                Symbols = empty.Symbols.SetItem($"[{route.Prefix} outpost state]", 0).SetItem("[top outpost state]", 0),
                Timers = empty.Timers.Add(new("move_enemy", route.Back == 0 ? route.Front : route.Back), new(now, now.AddSeconds(1))) };
            var advanced = engine.Tick(laneState, now.AddSeconds(1),
                Context(frontTarget)).State;
            That(advanced.Areas[route.To].Enemy == new FiendwarUnit(202, 2, 2) &&
                (route.Back == 0 ? advanced.Areas[route.Front].Enemy is null : advanced.Areas[route.Front].Enemy?.Serial == 201) &&
                advanced.Symbols[$"[{route.Prefix} outpost state]"] == 1 &&
                advanced.Timers.ContainsKey(new(route.Prefix + "_create_enemy", route.Anchor)),
                "追赶跨恢复节点保留前军完整原规则，恢复前哨及本路生产时钟");
        }

        var producing = empty with { Areas = empty.Areas.SetItem(14, new(Enemy: new(401, 1))),
            Timers = empty.Timers.Add(new("top_create_enemy", 19), new(now, now.AddSeconds(1))) };
        var pending = engine.Tick(producing, now.AddSeconds(1)).State;
        var pendingAgain = engine.Tick(pending, now.AddSeconds(6)).State;
        That(pending.PendingProduction.Count == 1 && pendingAgain.PendingProduction[0].Unit == pending.PendingProduction[0].Unit &&
            pendingAgain.NextUnit == pending.NextUnit && pendingAgain.RandomState == pending.RandomState &&
            pendingAgain.Areas[14].Enemy?.Serial == 401 && !pendingAgain.Timers.Keys.Any(key => key.Kind == "top_create_enemy"),
            "每路满格待产只抽一次并暂停下一周期，不覆盖已有军团");
        var delivered = engine.Tick(pendingAgain with { Areas = pendingAgain.Areas.SetItem(14, new()) }, now.AddSeconds(11)).State;
        That(delivered.PendingProduction.IsEmpty && delivered.Areas[14].Enemy == pending.PendingProduction[0].Unit &&
            delivered.Timers[new("top_create_enemy", 19)].End == now.AddSeconds(611),
            "待产实际落位之后才从该时刻开启下一生产周期");
        var productionFreed = pending with { Areas = pending.Areas.SetItem(14, new()) };
        var lateProduction = engine.Tick(productionFreed, now.AddSeconds(700)).State;
        var steppedProduction = productionFreed;
        for (int second = 6; second <= 700; second++)
            steppedProduction = engine.Tick(steppedProduction, now.AddSeconds(second)).State;
        That(Equivalent(lateProduction, steppedProduction), "待产以原Due落位，派生到期生产/行军继续同一时间轴，迟到tick不赠送时间");

        var neutralOnly = empty with { Areas = empty.Areas.SetItem(13, new(Monster: new(201, 1), Occupied: true)) };
        var neutralTarget = Target(13, 0, 201, FiendwarTargetSide.Monster);
        var oldRun = Context(neutralTarget);
        var firstFailure = engine.FailArea(neutralOnly, neutralTarget, now.AddSeconds(1), oldRun).State;
        var newRun = Context(neutralTarget);
        var secondFailure = engine.FailArea(firstFailure, neutralTarget, now.AddSeconds(2), newRun).State;
        That(firstFailure.Areas[13].Monster?.Serial == 201 && firstFailure.FailedTargets[13].RunId == oldRun[13].RunId &&
            secondFailure.FailedTargets[13].RunId == newRun[13].RunId && oldRun[13].RunId != newRun[13].RunId,
            "同serial同target中立可由新Run再试和再失败，旧失败事实不永久锁死目标");

        var switched = engine.SetSymbol(initial, "[top outpost state]", 0, now.AddSeconds(10)).State;
        That(!switched.Timers.ContainsKey(new("top_create_enemy", 19)) && !switched.Timers.ContainsKey(new("warning_enemy", 19)) &&
            switched.Timers[new("top_create_enemy", 27)].End == now.AddSeconds(610) &&
            switched.Timers[new("mid_create_enemy", 21)] == initial.Timers[new("mid_create_enemy", 21)],
            "前哨被拆仅将本路锚切换到兵营，旧锚两时钟清除，其它路线End保留");
        var terminal = engine.Tick(pendingAgain, empty.Deadline).State;
        That(terminal.Failed && terminal.PendingMoves.IsEmpty && terminal.PendingProduction.IsEmpty,
            "整团终态清除全部待推进和待产，不跨代残留");
        VerifyCombatClockHold(engine, initial, empty, now);

        FiendwarDungeonTarget Target(int area, long enemy, long neutral, FiendwarTargetSide side) =>
            new(initial.Instance, area, script.Areas[area].DungeonId, 1, 0, enemy, neutral, side == FiendwarTargetSide.Monster ? 5 : 0)
            { Side = side };
        static Dictionary<int, FiendwarFieldEncounter> Context(FiendwarDungeonTarget target) =>
            new() { [target.Area] = new(Guid.NewGuid(), target) };
        static bool Equivalent(FiendwarFieldState left, FiendwarFieldState right) =>
            left.Areas.Count == right.Areas.Count && left.Areas.All(row => right.Areas.GetValueOrDefault(row.Key) == row.Value) &&
            left.Timers.Count == right.Timers.Count && left.Timers.All(row => right.Timers.GetValueOrDefault(row.Key) == row.Value) &&
            left.Symbols.All(row => right.Symbols.GetValueOrDefault(row.Key) == row.Value) &&
            left.PendingMoves.Count == right.PendingMoves.Count && left.PendingMoves.All(row => right.PendingMoves.GetValueOrDefault(row.Key) == row.Value) &&
            left.PendingProduction.Count == right.PendingProduction.Count && left.PendingProduction.All(row => right.PendingProduction.GetValueOrDefault(row.Key) == row.Value) &&
            left.NextUnit == right.NextUnit && left.RandomState == right.RandomState && left.Failed == right.Failed;
    }

    static void VerifyCombatClockHold(FiendwarBattlefield engine, FiendwarFieldState initial, FiendwarFieldState empty,
        DateTimeOffset now)
    {
        var move = new FiendwarTimerKey("move_enemy", 13);
        var outpost = new FiendwarTimerKey("top_create_enemy", 19);
        var restore = new FiendwarTimerKey("top_restore_center", 27);
        var both = empty with
        {
            Areas = empty.Areas.SetItem(13, new(Enemy: new(301, 1))),
            Timers = empty.Timers
                .Add(move, new(now, now.AddSeconds(10)))
                .Add(outpost, new(now, now.AddSeconds(10)))
                .Add(restore, new(now, now.AddSeconds(8)))
        };
        var dungeons = ImmutableDictionary<int, FiendwarTimer>.Empty.Add(13, new(now, now.AddSeconds(720)));
        var before = RaidCombatProjection.FiendwarTimerSnapshot(View(both, dungeons));
        var held = engine.Occupy(both, 13, true, now.AddSeconds(1)).State;
        That(both.Timers[move].FrozenRemaining is null && held.Areas[13].Occupied &&
            held.Timers[move].FrozenRemaining == TimeSpan.FromSeconds(9) &&
            held.Timers[move].End == now.AddSeconds(10) && held.Timers[move].End != DateTimeOffset.MaxValue &&
            held.Timers[outpost].FrozenRemaining is null && held.Timers[restore].FrozenRemaining is null &&
            held.Areas[13].Enemy?.Serial == 301,
            "进入区域只暂停该格推进，前哨生产和设施恢复继续，输入快照不变");
        var hidden = RaidCombatProjection.FiendwarTimerSnapshot(View(held, dungeons));
        That(RaidCombatProjection.FiendwarTimerDelta(before, hidden) is [{ Area: 13, Kind: 0, End: 0, Duration: 0 }] &&
            hidden[(19, 2)] == new FiendwarTimerRow(19, 2, 1793410210, 10) &&
            hidden[(27, 2)] == new FiendwarTimerRow(27, 2, 1793410208, 8) &&
            hidden[(13, 12)] == new FiendwarTimerRow(13, 12, 1793410920, 720) &&
            !hidden.ContainsKey((13, 0)),
            "暂停只隐藏本格kind0完整行，其他kind2和局部kind12仍是原截止");
        var restoreHeld = engine.Occupy(empty with { Timers = empty.Timers.Add(restore, new(now, now.AddSeconds(8))) },
            27, true, now.AddSeconds(1)).State;
        var restoreDone = engine.Tick(restoreHeld, now.AddSeconds(8)).State;
        That(restoreHeld.Timers[restore].FrozenRemaining is null && !restoreDone.Timers.ContainsKey(restore),
            "同格设施恢复不暂停，占用期间到点仍消费");
        var past = engine.Tick(held with { Timers = held.Timers.Remove(restore) }, now.AddSeconds(20)).State;
        That(past.Areas[13].Enemy?.Serial == 301 && past.Timers[move].FrozenRemaining == TimeSpan.FromSeconds(9) &&
            past.Timers[move].End == now.AddSeconds(10) && past.Areas[14].Enemy is not null &&
            past.Deadline == held.Deadline,
            "超过原推进截止仍不移动；其他区域生产照常，总时限不变");
        var again = engine.Occupy(past, 13, true, now.AddSeconds(50)).State;
        That(ReferenceEquals(again, past) && again.Timers[move].FrozenRemaining == TimeSpan.FromSeconds(9),
            "重复占用不重新取样，也不延长剩余");
        var left = engine.Occupy(again, 13, false, now.AddSeconds(50)).State;
        That(left.Timers[move].FrozenRemaining is null && left.Timers[move].End == now.AddSeconds(59) &&
            left.Timers[move].End - left.Timers[move].Started == TimeSpan.FromSeconds(10),
            "离开后按原剩余续计，读条总长度不变");
        var laneWarning = new FiendwarTimerKey("warning_enemy", 13);
        That(!held.Timers.ContainsKey(laneWarning) &&
            left.Timers[laneWarning].FrozenRemaining is null &&
            left.Timers[laneWarning].End == now.AddSeconds(240) &&
            left.Timers[laneWarning].End - left.Timers[laneWarning].Started == TimeSpan.FromSeconds(190) &&
            left.Timers[move].End != now.AddSeconds(250),
            "回到enemy会按原规则重开预警，进入user_enemy不会；暂停中的推进不重开成200秒");
        var restored = RaidCombatProjection.FiendwarTimerDelta(
            RaidCombatProjection.FiendwarTimerSnapshot(View(again, dungeons)),
            RaidCombatProjection.FiendwarTimerSnapshot(View(left, dungeons)));
        That(restored is [{ Area: 13, Kind: 0, End: 1793410259, Duration: 10 }],
            "解除占用恢复完整推进行，不是零行");
        var early = engine.Tick(left, now.AddSeconds(58)).State;
        var moved = engine.Tick(early, now.AddSeconds(59)).State;
        That(early.Areas[13].Enemy?.Serial == 301 && moved.Areas[13].Enemy is null && moved.Areas[12].Enemy?.Serial == 301,
            "原剩余耗尽才推进，提前一刻不推进");

        var due = empty with
        {
            Areas = empty.Areas.SetItem(13, new(Enemy: new(301, 1))),
            Timers = empty.Timers.Add(move, new(now, now.AddSeconds(5)))
        };
        var atEnd = engine.Occupy(due, 13, true, now.AddSeconds(5)).State;
        var fired = engine.Tick(atEnd, now.AddSeconds(5)).State;
        That(atEnd.Timers[move].FrozenRemaining is null && fired.Areas[12].Enemy?.Serial == 301,
            "占用时刻已经到期的推进仍消费一次，不留在候选里");

        var spawn = engine.Occupy(empty with { Timers = empty.Timers.Add(outpost, new(now, now.AddSeconds(30))) },
            14, true, now.AddSeconds(1)).State;
        var anchor = engine.Occupy(spawn, 19, true, now.AddSeconds(2)).State;
        That(spawn.Timers[outpost].FrozenRemaining is null &&
            anchor.Timers[outpost].FrozenRemaining == TimeSpan.FromSeconds(28) &&
            anchor.Timers[outpost].End == now.AddSeconds(30),
            "生产计时只认前哨锚点，占出生格不暂停");
        var anchorPast = engine.Tick(anchor, now.AddSeconds(40)).State;
        That(anchorPast.Timers[outpost].FrozenRemaining == TimeSpan.FromSeconds(28) &&
            anchorPast.PendingProduction.IsEmpty && anchorPast.Areas[14].Enemy is null,
            "前哨被占用时超过原生产截止不出兵");
        var anchorLeft = engine.Occupy(anchorPast, 19, false, now.AddSeconds(40)).State;
        That(anchorLeft.Timers[outpost].End == now.AddSeconds(68), "前哨解除占用后按原剩余续计");
        var anchorEarly = engine.Tick(anchorLeft, now.AddSeconds(67)).State;
        var anchorDone = engine.Tick(anchorEarly, now.AddSeconds(68)).State;
        That(anchorEarly.Areas[14].Enemy is null && anchorEarly.PendingProduction.IsEmpty &&
            anchorDone.Areas[14].Enemy is not null && anchorDone.NextUnit == anchorLeft.NextUnit + 1,
            "前哨原剩余耗尽才生产，不在暂停期间抽单位");
        var occupiedOutpost = empty with
        {
            Areas = empty.Areas.SetItem(19, new(Enemy: new(501, 1))),
            Timers = empty.Timers.Add(outpost, new(now, now.AddSeconds(30)))
        };
        var occupiedOutpostHeld = engine.Occupy(occupiedOutpost, 19, true, now.AddSeconds(2)).State;
        var occupiedOutpostPast = engine.Tick(occupiedOutpostHeld, now.AddSeconds(40)).State;
        var occupiedOutpostLeft = engine.Occupy(occupiedOutpostPast, 19, false, now.AddSeconds(40)).State;
        That(occupiedOutpostHeld.Areas[19].State == "user_enemy" &&
            occupiedOutpostHeld.Timers[outpost].FrozenRemaining == TimeSpan.FromSeconds(28) &&
            occupiedOutpostPast.Timers[outpost].FrozenRemaining == TimeSpan.FromSeconds(28) &&
            occupiedOutpostPast.Areas[14].Enemy is null &&
            occupiedOutpostLeft.Areas[19].State == "enemy" &&
            occupiedOutpostLeft.Timers[outpost].FrozenRemaining is null &&
            occupiedOutpostLeft.Timers[outpost].End == now.AddSeconds(68) &&
            occupiedOutpostLeft.Timers[outpost].End - occupiedOutpostLeft.Timers[outpost].Started == TimeSpan.FromSeconds(30),
            "前哨锚从user_enemy回到enemy后，生产仍按原剩余续计，不重开成资源完整时长");

        var producing = empty with
        {
            Areas = empty.Areas.SetItem(14, new(Enemy: new(401, 1))),
            Timers = empty.Timers.Add(outpost, new(now, now.AddSeconds(1)))
        };
        var pending = engine.Tick(producing, now.AddSeconds(1)).State;
        var unit = pending.PendingProduction[0].Unit;
        var congested = engine.Occupy(pending, 19, true, now.AddSeconds(2)).State;
        var retried = engine.Tick(congested, now.AddSeconds(6)).State;
        That(congested.PendingProduction[0].Unit == unit && congested.PendingProduction[0].Due == pending.PendingProduction[0].Due &&
            retried.PendingProduction[0].Unit == unit && retried.NextUnit == pending.NextUnit &&
            retried.RandomState == pending.RandomState,
            "占用前哨不丢已抽出的待产，五秒重试不重抽");
        var delivered = engine.Tick(retried with { Areas = retried.Areas.SetItem(14, new()) }, retried.PendingProduction[0].Due).State;
        That(delivered.Areas[14].Enemy == unit && delivered.PendingProduction.IsEmpty, "腾位后仍交付原来的待产单位");

        var blockedMove = empty with
        {
            Areas = empty.Areas.SetItem(13, new(Enemy: new(301, 1))).SetItem(12, new(Enemy: new(102, 2))),
            Timers = empty.Timers.Add(move, new(now, now.AddSeconds(1)))
        };
        var waiting = engine.Tick(blockedMove, now.AddSeconds(1)).State;
        var waitingHeld = engine.Occupy(waiting, 13, true, now.AddSeconds(2)).State;
        That(waiting.PendingMoves.TryGetValue(301, out var waitingMove) &&
            waitingHeld.PendingMoves.TryGetValue(301, out var heldMove) &&
            heldMove.Actions == waitingMove.Actions && heldMove.Due == waitingMove.Due &&
            waitingHeld.Areas[13].Enemy?.Serial == 301,
            "占用不改写已拥塞的原推进意图");

        var pre = engine.Occupy(initial, 27, true, now.AddSeconds(9)).State;
        var born = engine.SetSymbol(pre, "[top outpost state]", 0, now.AddSeconds(10)).State;
        var barracks = new FiendwarTimerKey("top_create_enemy", 27);
        That(born.Areas[27].Occupied && !born.Timers.ContainsKey(outpost) &&
            born.Timers[barracks].FrozenRemaining == TimeSpan.FromSeconds(600) &&
            born.Timers[barracks].End == now.AddSeconds(610) &&
            born.Timers[new("mid_create_enemy", 21)] == initial.Timers[new("mid_create_enemy", 21)] &&
            (!born.Timers.ContainsKey(new("warning_enemy", 27)) || born.Timers[new("warning_enemy", 27)].FrozenRemaining is null),
            "兵营锚在占用中新建的生产计时立即暂停，预警和其他路线不暂停");
        var bornStill = engine.Tick(born, now.AddSeconds(10)).State;
        That(bornStill.Timers[barracks].FrozenRemaining == TimeSpan.FromSeconds(600) &&
            bornStill.Timers[barracks].End == now.AddSeconds(610),
            "新建的兵营生产在原截止前不被Tick拿走");
        var bornLeft = engine.Occupy(bornStill, 27, false, now.AddSeconds(30)).State;
        That(bornLeft.Timers[barracks].FrozenRemaining is null && bornLeft.Timers[barracks].End == now.AddSeconds(630) &&
            bornLeft.Timers[barracks].End - bornLeft.Timers[barracks].Started == TimeSpan.FromSeconds(600),
            "占用期间新建的兵营生产离开后按完整时长续计");
        var quietBarracks = bornLeft with
        {
            Timers = ImmutableDictionary<FiendwarTimerKey, FiendwarTimer>.Empty.Add(barracks, bornLeft.Timers[barracks]),
            Merchant = null,
            PendingMoves = ImmutableDictionary<long, FiendwarPendingMove>.Empty,
            PendingProduction = ImmutableDictionary<int, FiendwarPendingProduction>.Empty,
            Areas = bornLeft.Areas.SetItem(24, new())
        };
        var barracksEarly = engine.Tick(quietBarracks, now.AddSeconds(629)).State;
        var barracksDone = engine.Tick(barracksEarly, now.AddSeconds(630)).State;
        That(barracksEarly.Areas[24].Enemy is null && barracksEarly.PendingProduction.IsEmpty &&
            barracksEarly.NextUnit == quietBarracks.NextUnit &&
            barracksDone.NextUnit > quietBarracks.NextUnit &&
            (barracksDone.Areas[24].Enemy is not null || barracksDone.PendingProduction.Count == 1),
            "兵营原剩余耗尽才生产，暂停期间不抽单位");
        var barracksHost = engine.Occupy(empty with { Areas = empty.Areas.SetItem(27, new(Enemy: new(701, 1))) },
            27, true, now.AddSeconds(9)).State;
        var barracksBorn = engine.SetSymbol(barracksHost, "[top outpost state]", 0, now.AddSeconds(10)).State;
        var barracksWarning = new FiendwarTimerKey("warning_enemy", 27);
        var barracksPast = engine.Tick(barracksBorn, now.AddSeconds(30)).State;
        var barracksReleased = engine.Occupy(barracksPast, 27, false, now.AddSeconds(30)).State;
        That(barracksHost.Areas[27].State == "user_enemy" &&
            barracksBorn.Timers[barracks].FrozenRemaining == TimeSpan.FromSeconds(600) &&
            barracksBorn.Timers[barracksWarning].FrozenRemaining is null &&
            barracksPast.Timers[barracks].FrozenRemaining == TimeSpan.FromSeconds(600) &&
            barracksPast.Areas[24].Enemy is null &&
            barracksReleased.Areas[27].State == "enemy" &&
            barracksReleased.Timers[barracks].FrozenRemaining is null &&
            barracksReleased.Timers[barracks].End == now.AddSeconds(630) &&
            barracksReleased.Timers[barracks].End - barracksReleased.Timers[barracks].Started == TimeSpan.FromSeconds(600) &&
            barracksReleased.Timers[barracksWarning].End == barracksBorn.Timers[barracksWarning].End &&
            barracksReleased.Timers[barracksWarning].FrozenRemaining is null,
            "兵营锚回到enemy时不重放生产规则；新建的生产按完整剩余续计，预警保持原截止");

        var doomed = engine.Occupy(both, 13, true, now.AddSeconds(1)).State;
        var cleared = engine.CompleteArea(doomed, 13, now.AddSeconds(2)).State;
        var afterClear = engine.Occupy(cleared, 13, false, now.AddSeconds(3)).State;
        That(!cleared.Timers.ContainsKey(move) && !afterClear.Timers.ContainsKey(move),
            "通关重置过的推进不会在解除占用时恢复");
        var failed = engine.Tick(doomed, doomed.Deadline).State;
        That(failed.Failed && failed.Timers.IsEmpty &&
            ReferenceEquals(engine.Occupy(failed, 13, false, failed.Deadline.AddSeconds(1)).State, failed),
            "总时限失败清空暂停计时，终态解除占用不恢复");

        var merchant = initial.Merchant!;
        var merchantField = empty with
        {
            Areas = empty.Areas.SetItem(13, new(Enemy: new(301, 1))),
            Timers = empty.Timers.Add(move, new(now, now.AddSeconds(30))),
            Merchant = merchant
        };
        var merchantHeld = engine.Occupy(merchantField, 13, true, now).State;
        var merchantDone = engine.Tick(merchantHeld, merchant.End).State;
        That(merchantDone.Areas[13].Enemy?.Serial == 301 && merchantDone.Merchant != merchant &&
            merchantDone.Deadline == merchantField.Deadline &&
            merchantDone.Timers[move].FrozenRemaining == TimeSpan.FromSeconds(30),
            "商人到点仍换位，暂停中的推进和总时限不变");

        static AntonRaidBattleView View(FiendwarFieldState field, ImmutableDictionary<int, FiendwarTimer> dungeonTimers) =>
            new(field.Instance, 0, 0, AntonRaidBattleState.Fighting, field.Symbols,
                ImmutableDictionary<int, RaidDungeonState>.Empty, ImmutableDictionary<RaidTimer, int>.Empty)
            { Fiendwar = field, FiendwarDungeonTimers = dungeonTimers };
    }
}
