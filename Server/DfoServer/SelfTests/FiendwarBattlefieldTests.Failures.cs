using System.Collections.Immutable;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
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
}
