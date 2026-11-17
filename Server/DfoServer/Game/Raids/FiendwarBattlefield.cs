using System.Collections.Immutable;
using DfoServer.GameWorld.Raids;

namespace DfoServer.Game.Raids;

// 同一政策用于全部人数；总时限与罗什输出窗口不在放缓倍率中。
internal sealed record FiendwarPacing(int EnemySpawn = 2, int EnemyMove = 2, int FacilityRestore = 2,
    int DungeonLimit = 2, int MerchantStay = 2)
{
    public int TimerSeconds(string key, int seconds) => checked(seconds * (key switch
    {
        "top_create_enemy" or "mid_create_enemy" or "bot_create_enemy" => EnemySpawn,
        "move_enemy" or "warning_enemy" => EnemyMove,
        "top_restore_center" or "mid_restore_center" or "bot_restore_center" => FacilityRestore,
        _ => 1
    }));
    public bool Valid => EnemySpawn is >= 1 and <= 10 && EnemyMove is >= 1 and <= 10 &&
        FacilityRestore is >= 1 and <= 10 && DungeonLimit is >= 1 and <= 10 && MerchantStay is >= 1 and <= 10;
}

internal readonly record struct FiendwarUnit(long Serial, int Kind, int Grade = 1);
internal sealed record FiendwarAreaState(FiendwarUnit? Enemy = null, FiendwarUnit? Monster = null,
    bool Occupied = false, bool Warning = false)
{
    public string State => Occupied ? Enemy is not null ? "user_enemy" : Monster is not null ? "user_monster" : "empty" :
        Enemy is not null ? Monster is not null ? "enemy_monster" : "enemy" : Monster is not null ? "monster" : "empty";
}
internal readonly record struct FiendwarTimerKey(string Kind, int Area);
internal sealed record FiendwarTimer(DateTimeOffset Started, DateTimeOffset End, TimeSpan? FrozenRemaining = null);
internal sealed record FiendwarMerchant(int Area, int Kind, int X, int Y, DateTimeOffset End);
internal sealed record FiendwarPendingMove(long Serial, ImmutableArray<FiendwarInstruction> Actions, DateTimeOffset Due,
    long MonsterSerial = 0);
internal sealed record FiendwarPendingProduction(int Lane, FiendwarUnit Unit, DateTimeOffset Due);
internal sealed record FiendwarFieldEncounter(Guid RunId, FiendwarDungeonTarget Target);
internal sealed record FiendwarFieldState(Guid Instance, long Revision, DateTimeOffset Started, DateTimeOffset Deadline,
    ImmutableDictionary<int, FiendwarAreaState> Areas, ImmutableDictionary<string, int> Symbols,
    ImmutableDictionary<int, string> Dungeons, ImmutableDictionary<FiendwarTimerKey, FiendwarTimer> Timers,
    FiendwarMerchant? Merchant, long NextUnit, ulong RandomState, bool Cleared = false, bool Failed = false)
{
    // 成就要求本次全程未拆设施；恢复、重发和最终状态归零不能抹除既有事实。
    internal bool FacilitiesDestroyed { get; init; }
    // 原生基地危险检查6/7/8区域的敌军容器；区域倒计时Warning不是此判据。
    internal bool BaseThreatened { get; init; }
    // 原生影片与遭遇预警是执行事件；每个符号/区域只保留最后代次，不积累历史队列。
    internal long EventSequence { get; init; }
    internal ImmutableDictionary<int, long> MovieEvents { get; init; } = ImmutableDictionary<int, long>.Empty;
    internal ImmutableDictionary<int, long> WarningEvents { get; init; } = ImmutableDictionary<int, long>.Empty;
    // 本服拥塞政策：每军团一个推进意图、每路线一个已抽出的待产事实，不跨终态保留。
    internal ImmutableDictionary<long, FiendwarPendingMove> PendingMoves { get; init; } = ImmutableDictionary<long, FiendwarPendingMove>.Empty;
    internal ImmutableDictionary<int, FiendwarPendingProduction> PendingProduction { get; init; } = ImmutableDictionary<int, FiendwarPendingProduction>.Empty;
    internal ImmutableDictionary<int, FiendwarFieldEncounter> FailedTargets { get; init; } = ImmutableDictionary<int, FiendwarFieldEncounter>.Empty;
    internal ImmutableDictionary<int, DateTimeOffset> FailedTargetTimes { get; init; } = ImmutableDictionary<int, DateTimeOffset>.Empty;
}
internal sealed record FiendwarFieldEvent(FiendwarOp? Kind = null, int Id = 0, string? Key = null);
internal sealed record FiendwarFieldChange(FiendwarFieldState State, ImmutableArray<FiendwarInstruction> Effects);

// 只计算不可变战场快照。调用方在原run/owner提交边界安装结果，异常不改变已发布状态。
internal sealed class FiendwarBattlefield(FiendwarScript script, FiendwarPacing pacing)
{
    readonly int[] areaIds = script.Areas.Keys.Order().ToArray();

    internal FiendwarFieldState BossSymbols(FiendwarFieldState source, IReadOnlyDictionary<string, int> values, DateTimeOffset now)
    {
        if (values.Keys.Any(key => key is not ("[top boss state]" or "[bot boss state]" or "[boss pattern state]" or
            "[top boss hp]" or "[bot boss hp]" or "[top boss view hp]" or "[bot boss view hp]")))
            throw new ArgumentException("非罗什符号", nameof(values));
        return Apply(source, new(), now, values.Select(row => new FiendwarInstruction(FiendwarOp.SetSymbol, row.Value, Key: row.Key)).ToImmutableArray()).State;
    }

    public FiendwarFieldChange Create(Guid instance, DateTimeOffset now, ulong seed, int guideRoute = 0)
    {
        if (instance == Guid.Empty || !script.Script.Issues.IsEmpty || !pacing.Valid || guideRoute is < 0 or > 1 || !script.Guide && guideRoute != 0)
            throw new InvalidOperationException("漩涡战场定义不可执行");
        var state = new FiendwarFieldState(instance, 0, now, now.AddSeconds(script.TotalSeconds),
            script.Areas.ToImmutableDictionary(row => row.Key, _ => new FiendwarAreaState()),
            script.Script.Symbols.Keys.ToImmutableDictionary(key => key, _ => 0, StringComparer.Ordinal),
            script.Script.Phases[0].Dungeons.ToImmutableDictionary(row => row.Id, row => row.InitialState switch
            { RaidDungeonState.Hide => "hide", RaidDungeonState.Close => "close", _ => "open" }),
            ImmutableDictionary<FiendwarTimerKey, FiendwarTimer>.Empty, null, 0, seed == 0 ? 1 : seed);
        if (script.Guide)
        {
            state = state with { Symbols = state.Symbols.SetItem("[single raid type]", guideRoute) };
            var initialized = Apply(state, new(FiendwarOp.SymbolChanged, Key: "[single raid type]"), now);
            // 原引导初始化把不在本路线的另一设施直接置1；本服只在真实通关后开放增益，
            // 两条原路线、遭遇和后续设施电影规则保持，不能把缺席设施冒充已通关。
            return initialized with { State = initialized.State with {
                Symbols = initialized.State.Symbols.SetItem("[radar state]", 0).SetItem("[battery state]", 0),
                FacilitiesDestroyed = false } };
        }
        return Apply(state, new(), now);
    }

    public FiendwarFieldChange Tick(FiendwarFieldState source, DateTimeOffset now,
        IReadOnlyDictionary<int, FiendwarFieldEncounter>? encounters = null)
    {
        if (source.Cleared || source.Failed) return new(source, []);
        if (now >= source.Deadline) return new(source with { Failed = true, Revision = source.Revision + 1,
            Timers = source.Timers.Clear(), Merchant = null, PendingMoves = source.PendingMoves.Clear(),
            PendingProduction = source.PendingProduction.Clear() }, []);
        var current = source;
        var effects = ImmutableArray.CreateBuilder<FiendwarInstruction>();
        // 原timer与拥塞意图共用时间轴；迟到tick仍从各自真实End/Due开始后继周期。
        // 暂停项留在表内但不进入候选，避免原End已过时被反复选中空转。待移动/待产Due仍按原拥塞重试。
        int budget = 32768;
        while (current.Timers.Where(row => row.Value.FrozenRemaining is null)
            .Select(row => (At: row.Value.End, Type: 0, Id: (long)row.Key.Area, Key: row.Key.Kind))
            .Concat(current.PendingMoves.Values.Select(row => (At: row.Due, Type: 1, Id: row.Serial, Key: "")))
            .Concat(current.PendingProduction.Values.Select(row => (At: row.Due, Type: 2, Id: (long)row.Lane, Key: "")))
            .Where(row => row.At <= now).OrderBy(row => row.At).ThenBy(row => row.Type)
            .ThenBy(row => row.Key, StringComparer.Ordinal).ThenBy(row => row.Id).Take(1).ToArray() is [var expired])
        {
            if (--budget == 0) throw new InvalidOperationException("漩涡计时推进超过预算");
            FiendwarFieldChange change;
            if (expired.Type == 0)
            {
                current = current with { Timers = current.Timers.Remove(new(expired.Key, checked((int)expired.Id))) };
                change = Apply(current, new(FiendwarOp.TimerEnded, checked((int)expired.Id), expired.Key), expired.At,
                    encounters: encounters);
            }
            else if (expired.Type == 1)
                change = Apply(current, new(), expired.At, current.PendingMoves[expired.Id].Actions, encounters: encounters);
            else
            {
                int lane = checked((int)expired.Id);
                int destination = ProducerDestination(current, lane);
                if (destination == 0)
                {
                    var production = current.PendingProduction[lane];
                    current = current with { PendingProduction = current.PendingProduction.SetItem(lane,
                        production with { Due = expired.At.AddSeconds(5) }) };
                    continue;
                }
                change = Apply(current, new(), expired.At, [new(FiendwarOp.CreateEnemy, destination)], encounters: encounters);
            }
            current = change.State; effects.AddRange(change.Effects);
            if (current.Cleared || current.Failed) break;
        }
        if (current.Merchant is { } merchant && merchant.End <= now)
        {
            // 商人随机选择属于本次快照，重发不重抽。
            current = current with { Merchant = null };
            var change = Apply(current, new(), now, [new(FiendwarOp.CreateMerchant)]);
            current = change.State;
            effects.AddRange(change.Effects);
        }
        if (!ReferenceEquals(current, source)) current = current with { Revision = source.Revision + 1 };
        return new(current, effects.ToImmutable());
    }

    public FiendwarFieldChange Occupy(FiendwarFieldState source, int area, bool occupied, DateTimeOffset now)
    {
        if (!source.Areas.TryGetValue(area, out var old)) throw new ArgumentOutOfRangeException(nameof(area));
        // 重复占用直接返回，不重新取样，因此不会把剩余时间续长。
        if (old.Occupied == occupied || source.Cleared || source.Failed) return new(source, []);
        var change = Apply(source, new(), now, areaUpdate: (area, old with { Occupied = occupied }));
        if (change.State.Cleared || change.State.Failed ||
            !change.State.Areas.TryGetValue(area, out var updated) || updated.Occupied != occupied)
            return change;
        // 先让原规则处理进出。进入后的状态是user_enemy，到达规则不匹配。
        // 解除后若回到enemy，到达规则会重设完整时长；SetTimer留下仍暂停的原计时，这里只按剩余恢复。
        // 已被ResetTimer或终态清掉的键不会在这里放回。
        var clocks = occupied ? FreezeCombatClocks(change.State, area, now) : ResumeCombatClocks(change.State, area, now);
        return ReferenceEquals(clocks, change.State) ? change : change with { State = clocks };
    }

    public FiendwarFieldChange SetSymbol(FiendwarFieldState source, string key, int value, DateTimeOffset now) =>
        source.Symbols.ContainsKey(key) && value >= 0 ? Apply(source, new(), now, [new(FiendwarOp.SetSymbol, value, Key: key)]) :
            throw new ArgumentOutOfRangeException(nameof(key));

    public FiendwarFieldChange CompleteArea(FiendwarFieldState source, int area, DateTimeOffset now,
        FiendwarDungeonTarget? target = null, bool completePair = false)
    {
        if (!script.Areas.TryGetValue(area, out var definition) || definition.DungeonId <= 0)
            throw new ArgumentOutOfRangeException(nameof(area));
        var previous = source.Areas.TryGetValue(area, out var existing) ? existing : new FiendwarAreaState();
        var actions = ImmutableArray.CreateBuilder<FiendwarInstruction>();
        foreach (string role in definition.Roles)
        {
            string symbol = role.Replace(" area]", " state]", StringComparison.Ordinal);
            // 黑白本体完成由双世界汇合验证后提供，不能把单图clear当全团胜利。
            if (symbol is "[top boss state]" or "[bot boss state]") continue;
            if (source.Symbols.ContainsKey(symbol)) actions.Add(new(FiendwarOp.SetSymbol,
                symbol is "[radar state]" or "[battery state]" ? 1 : 0, Key: symbol));
        }

        var side = target?.Side ?? (previous.Monster is not null ? FiendwarTargetSide.Monster :
            previous.Enemy is not null ? FiendwarTargetSide.Enemy : FiendwarTargetSide.Facility);
        if (target is not null && (target.Instance != source.Instance || target.Area != area ||
            target.Dungeon != definition.DungeonId || side == FiendwarTargetSide.None ||
            side == FiendwarTargetSide.Enemy && (previous.Enemy is not { } enemy ||
                enemy.Serial != target.SelectedSerial || enemy.Grade != target.Grade) ||
            side == FiendwarTargetSide.Monster && previous.Monster?.Serial != target.SelectedSerial))
            throw new FiendwarEntryChangedException();
        if (completePair && (target is not { Side: FiendwarTargetSide.Enemy, TakeoverId: var takeover } ||
            takeover == Guid.Empty || previous.Monster?.Serial != target.MonsterSerial || target.MonsterSerial == 0))
            throw new FiendwarEntryChangedException();
        // 联合终段凭证由Battle复核；首段真实中立完成不调用本入口。
        FiendwarAreaState updated = side switch
        {
            FiendwarTargetSide.Enemy => previous with { Enemy = null, Monster = completePair ? null : previous.Monster, Warning = false },
            FiendwarTargetSide.Monster => previous with { Monster = null },
            _ => previous
        };
        if (side == FiendwarTargetSide.Enemy)
        {
            actions.Add(new(FiendwarOp.ResetTimer, area, Key: "move_enemy"));
            actions.Add(new(FiendwarOp.ResetTimer, area, Key: "warning_enemy"));
        }

        // 普通战场区域不写死 clear，避免同格残留中立怪或后续重新刷怪/移动进图被 AllowsFiendwarEntry 拦截。
        if (script.Guide || definition.Roles.Any(static role => role != "[ally area]"))
            actions.Add(new(FiendwarOp.SetDungeon, definition.DungeonId, Key: "clear"));

        return Apply(source, new(), now, actions.ToImmutable(), (area, updated));
    }

    public FiendwarFieldChange Apply(FiendwarFieldState source, FiendwarFieldEvent signal, DateTimeOffset now) =>
        Apply(source, signal, now, []);

    internal FiendwarFieldChange FailArea(FiendwarFieldState source, FiendwarDungeonTarget target, DateTimeOffset now,
        IReadOnlyDictionary<int, FiendwarFieldEncounter> encounters)
    {
        if (script.Guide || source.Failed || source.Cleared || !encounters.TryGetValue(target.Area, out var original) ||
            original.Target != target || source.FailedTargets.GetValueOrDefault(target.Area) == original)
            return new(source, []);
        // Giveup原规则要求enemy；使用精确冻结目标选择原路线动作，不靠Occupied字符串猜测。
        var rule = target.Side != FiendwarTargetSide.Enemy ? null : script.Rules.FirstOrDefault(row => row.Conditions.Any(c => c.Op == FiendwarOp.GiveupArea && c.A == target.Area) &&
            row.Conditions.All(c => c.Op is FiendwarOp.GiveupArea or FiendwarOp.AreaEquals ||
                c.Op == FiendwarOp.SymbolEquals && source.Symbols.GetValueOrDefault(c.Key!) == c.A));
        return Apply(source, new(FiendwarOp.GiveupArea, target.Area), now, rule?.Actions ?? [], encounters: encounters,
            failedTarget: target);
    }

    FiendwarFieldChange Apply(FiendwarFieldState source, FiendwarFieldEvent signal, DateTimeOffset now,
        ImmutableArray<FiendwarInstruction> actions = default, (int Area, FiendwarAreaState State)? areaUpdate = null,
        IReadOnlyDictionary<int, FiendwarFieldEncounter>? encounters = null, FiendwarDungeonTarget? failedTarget = null)
    {
        if (source.Cleared || source.Failed) return new(source, []);
        if (now < source.Started) throw new ArgumentOutOfRangeException(nameof(now));
        if (now >= source.Deadline) return new(source with { Failed = true, Revision = source.Revision + 1,
            Timers = source.Timers.Clear(), Merchant = null, PendingMoves = source.PendingMoves.Clear(),
            PendingProduction = source.PendingProduction.Clear() }, []);
        var state = source;
        var pending = new Queue<FiendwarFieldEvent>();
        var effects = ImmutableArray.CreateBuilder<FiendwarInstruction>();
        pending.Enqueue(signal);
        if (areaUpdate is { } update) Area(update.Area, update.State);
        if (failedTarget is not null) FailTarget(failedTarget.Area);
        if (!actions.IsDefault) Execute(actions);
        int budget = 2048;
        while (pending.TryDequeue(out var current) && !state.Failed && !state.Cleared)
        {
            if (--budget == 0) throw new InvalidOperationException("漩涡规则推进超过预算");
            foreach (var rule in script.Rules)
            {
                if (!rule.Conditions.All(condition => Matches(condition, current))) continue;
                // 显式失败动作已执行；不能再通过原Giveup条件重复出兵。
                if (failedTarget is not null && current.Kind == FiendwarOp.GiveupArea) continue;
                Execute(rule.Actions);
                if (state.Failed || state.Cleared) break;
            }
        }
        NormalizeProducers();
        if (!ReferenceEquals(state, source) || effects.Count != 0) state = state with { Revision = source.Revision + 1 };
        if (state.Cleared || state.Failed) state = state with { Timers = state.Timers.Clear(), Merchant = null,
            PendingMoves = state.PendingMoves.Clear(), PendingProduction = state.PendingProduction.Clear() };
        return new(state, effects.ToImmutable());

        void FailTarget(int area)
        {
            if (encounters is null || !encounters.TryGetValue(area, out var target) ||
                state.FailedTargets.GetValueOrDefault(area) == target) return;
            state = state with { FailedTargets = state.FailedTargets.SetItem(area, target),
                FailedTargetTimes = state.FailedTargetTimes.SetItem(area, now) };
        }

        bool Engaged(int area) => encounters is not null && encounters.TryGetValue(area, out var encounter) &&
            (encounter.Target.Side == FiendwarTargetSide.Enemy && state.Areas[area].Enemy is { } enemy && enemy.Serial == encounter.Target.SelectedSerial ||
             encounter.Target.Side == FiendwarTargetSide.Monster && state.Areas[area].Monster?.Serial == encounter.Target.SelectedSerial);

        void Execute(ImmutableArray<FiendwarInstruction> batch)
        {
            var move = batch.FirstOrDefault(a => a.Op == FiendwarOp.MoveEnemy);
            if (!script.Guide && move is not null && state.Areas[move.A].Enemy is { } unit)
            {
                bool replay = state.PendingMoves.TryGetValue(unit.Serial, out var oldMove);
                var sourcePresence = state.Areas[move.A];
                if (!replay && (sourcePresence.Monster is not null || failedTarget?.Area == move.A ||
                    Engaged(move.A)))
                {
                    FailTarget(move.A);
                    Area(move.A, sourcePresence with { Enemy = unit with { Grade = Math.Min(3, unit.Grade + 1) } });
                }
                var plan = new List<(int From, int To, ImmutableArray<FiendwarInstruction> Actions)>();
                bool planned = Plan(move.A, move.B, batch, new HashSet<int>());
                if (!planned)
                {
                    state = state with { PendingMoves = state.PendingMoves.SetItem(unit.Serial, new(unit.Serial, batch, now.AddSeconds(5),
                        oldMove?.MonsterSerial ?? sourcePresence.Monster?.Serial ?? 0)),
                        Timers = state.Timers.Remove(new("move_enemy", move.A)).Remove(new("warning_enemy", move.A)) };
                    return;
                }
                foreach (var step in plan)
                {
                    var sourceState = state.Areas[step.From]; var targetState = state.Areas[step.To];
                    long consumedMonster = state.PendingMoves.TryGetValue(sourceState.Enemy!.Value.Serial, out var deferred)
                        ? deferred.MonsterSerial : sourceState.Monster?.Serial ?? 0;
                    Area(step.From, sourceState with { Enemy = null,
                        Monster = sourceState.Monster?.Serial == consumedMonster ? null : sourceState.Monster, Warning = false });
                    Area(step.To, targetState with { Enemy = sourceState.Enemy, Warning = false });
                    state = state with { PendingMoves = state.PendingMoves.Remove(sourceState.Enemy!.Value.Serial),
                        Timers = state.Timers.Remove(new("move_enemy", step.From)).Remove(new("warning_enemy", step.From)) };
                }
                // 前军的恢复前哨/切生产锚等原规则尾部也必须随整链成功提交。
                foreach (var step in plan)
                    foreach (var action in step.Actions.Where(a => a.Op is not (FiendwarOp.MoveEnemy or FiendwarOp.DeleteMonster))) Act(action);
                return;

                bool Plan(int from, int to, ImmutableArray<FiendwarInstruction> originalActions, HashSet<int> visited)
                {
                    if (!visited.Add(from)) return false;
                    var targetPresence = state.Areas[to];
                    if (targetPresence.Enemy is not null)
                    {
                        // 空闲军团只堵路，不能为给后军腾位而强推。
                        if (!Engaged(to) && state.FailedTargets.GetValueOrDefault(to)?.Target.SelectedSerial != targetPresence.Enemy.Value.Serial)
                            return false;
                        FailTarget(to);
                        if (!state.PendingMoves.ContainsKey(targetPresence.Enemy.Value.Serial))
                        {
                            Area(to, targetPresence with { Enemy = targetPresence.Enemy.Value with {
                                Grade = Math.Min(3, targetPresence.Enemy.Value.Grade + 1) } });
                            var followingRule = script.Rules.FirstOrDefault(rule =>
                                rule.Conditions.Any(c => c.Op == FiendwarOp.TimerEnded && c.A == to && c.Key == "move_enemy") &&
                                rule.Conditions.All(c => Matches(c, new(FiendwarOp.TimerEnded, to, "move_enemy"))) &&
                                rule.Actions.Any(a => a.Op == FiendwarOp.MoveEnemy && a.A == to));
                            if (followingRule is null) return false;
                            state = state with { PendingMoves = state.PendingMoves.SetItem(targetPresence.Enemy.Value.Serial,
                                new(targetPresence.Enemy.Value.Serial, followingRule.Actions, now.AddSeconds(5), targetPresence.Monster?.Serial ?? 0)) };
                        }
                        var deferredActions = state.PendingMoves[targetPresence.Enemy.Value.Serial].Actions;
                        var nextMove = deferredActions.First(a => a.Op == FiendwarOp.MoveEnemy);
                        if (!Plan(to, nextMove.B, deferredActions, visited)) return false;
                    }
                    // 中立场被军团到达由Battle自动接管，不制造中立战败或军团升级。
                    else if (Engaged(to) && encounters?.GetValueOrDefault(to)?.Target.Side != FiendwarTargetSide.Monster) FailTarget(to);
                    plan.Add((from, to, originalActions));
                    return true;
                }
            }
            foreach (var action in batch) Act(action);
        }

        void NormalizeProducers()
        {
            if (script.Guide) return;
            for (int lane = 0; lane < 3; lane++)
            {
                string prefix = LaneName(lane);
                int active = ProducerArea(state, lane);
                var timers = state.Timers.RemoveRange(state.Timers.Keys.Where(key =>
                    key.Area == 19 + lane * 2 || key.Area == 27 + lane).Where(key => key.Area != active &&
                        (key.Kind == prefix + "_create_enemy" || key.Kind == "warning_enemy")));
                if (!ReferenceEquals(timers, state.Timers)) state = state with { Timers = timers };
            }
            var serials = state.Areas.Values.Where(area => area.Enemy is not null).Select(area => area.Enemy!.Value.Serial).ToHashSet();
            var moves = state.PendingMoves.RemoveRange(state.PendingMoves.Keys.Where(serial => !serials.Contains(serial)));
            if (!ReferenceEquals(moves, state.PendingMoves)) state = state with { PendingMoves = moves };
        }

        bool Matches(FiendwarInstruction c, FiendwarFieldEvent e) => c.Op switch
        {
            FiendwarOp.SymbolEquals => state.Symbols[c.Key!] == c.A,
            FiendwarOp.SymbolChanged => e.Kind == c.Op && e.Key == c.Key,
            FiendwarOp.AreaEquals => state.Areas[c.A].State == c.Key,
            FiendwarOp.DungeonEquals => state.Dungeons.GetValueOrDefault(c.A) == c.Key,
            FiendwarOp.AliveMonstersLess => state.Areas.Values.Count(a => a.Monster is not null) < c.A,
            FiendwarOp.TimerEnded => e.Kind == c.Op && e.Id == c.A && e.Key == c.Key,
            FiendwarOp.AreaChanged or FiendwarOp.DungeonChanged or FiendwarOp.EnterDungeon or FiendwarOp.EnterMap or
                FiendwarOp.GiveupArea or FiendwarOp.GiveupDungeon => e.Kind == c.Op && e.Id == c.A,
            _ => throw new InvalidOperationException("漩涡条件未实现：" + c.Op)
        };
        int Draw(int exclusive)
        {
            if (exclusive <= 0) throw new InvalidOperationException("漩涡随机池为空");
            ulong next = state.RandomState;
            next ^= next >> 12; next ^= next << 25; next ^= next >> 27;
            state = state with { RandomState = next };
            return (int)(unchecked(next * 2685821657736338717UL) % (uint)exclusive);
        }
        int Weighted(int[] weights)
        {
            int roll = Draw(checked(weights.Sum()));
            for (int i = 0; i < weights.Length; i++) if ((roll -= weights[i]) < 0) return i;
            throw new InvalidOperationException("漩涡随机权重非法");
        }
        void Symbol(string key, int value)
        {
            if (value == 0 && Enumerable.Range(0, 3).Any(lane => key == $"[{LaneName(lane)} creating enemy]" &&
                state.PendingProduction.ContainsKey(lane))) return;
            MovieEvent(key);
            if (value == 1 && key is "[radar state]" or "[battery state]")
                state = state with { FacilitiesDestroyed = true };
            if (state.Symbols.GetValueOrDefault("[movie command center on]") == 1 && value == 1 &&
                key is "[top command center state]" or "[mid command center state]" or "[bot command center state]") return;
            if (state.Symbols.GetValueOrDefault(key) == value) return;
            state = state with { Symbols = state.Symbols.SetItem(key, value) };
            if (key == "[movie command center on]" && value == 1)
                state = state with { Timers = state.Timers.RemoveRange(state.Timers.Keys.Where(k => k.Kind.EndsWith("_restore_center", StringComparison.Ordinal))) };
            pending.Enqueue(new(FiendwarOp.SymbolChanged, Key: key));
        }
        void MovieEvent(string key)
        {
            // 00D2A460的121–125不读value；真实SET 0及同值再次SET也各是新事件。
            if (!script.Script.Symbols.TryGetValue(key, out int id) || id is < 121 or > 125) return;
            long sequence = checked(state.EventSequence + 1);
            state = state with { EventSequence = sequence, MovieEvents = state.MovieEvents.SetItem(id, sequence) };
        }
        void Area(int id, FiendwarAreaState value)
        {
            var old = state.Areas[id];
            if (old == value) return;
            state = state with { Areas = state.Areas.SetItem(id, value),
                BaseThreatened = state.BaseThreatened || id is 6 or 7 or 8 && value.Enemy is not null };
            if (old.State != value.State)
            {
                string symbol = $"[{id} area state]";
                int number = value.State switch { "enemy" => 1, "monster" => 2, "user_enemy" => 3, "user_monster" => 4, "enemy_monster" => 5, _ => 0 };
                if (state.Symbols.ContainsKey(symbol)) Symbol(symbol, number);
                pending.Enqueue(new(FiendwarOp.AreaChanged, id));
            }
        }
        void Act(FiendwarInstruction a)
        {
            switch (a.Op)
            {
                case FiendwarOp.SetSymbol: Symbol(a.Key!, a.A); break;
                case FiendwarOp.SetTimer:
                    if (state.Symbols.GetValueOrDefault("[movie command center on]") == 1 &&
                        a.Key!.EndsWith("_restore_center", StringComparison.Ordinal)) break;
                    if (!script.Guide && Enumerable.Range(0, 3).Any(lane => state.PendingProduction.ContainsKey(lane) &&
                        (a.Key == LaneName(lane) + "_create_enemy" || a.Key == "warning_enemy" &&
                            (a.A == 19 + lane * 2 || a.A == 27 + lane)))) break;
                    int seconds = pacing.TimerSeconds(a.Key!, a.B);
                    if (seconds <= 0) throw new InvalidOperationException("漩涡timer必须为正数");
                    var timerKey = new FiendwarTimerKey(a.Key!, a.A);
                    // 解除占用把user_enemy打回enemy/enemy_monster时，原到达规则会重设完整时长。
                    // 区域已经不再占用、且原推进/生产仍暂停时，丢掉这次重设，留给随后的按剩余恢复。
                    // 进入不走这里：当时状态是user_enemy，到达规则不匹配。占用中的新设仍向下按完整时长暂停。
                    if (PausesWhileOccupied(a.Key!) && state.Timers.TryGetValue(timerKey, out var pausedClock) &&
                        pausedClock.FrozenRemaining is not null &&
                        state.Areas.TryGetValue(a.A, out var released) && !released.Occupied)
                        break;
                    var timer = new FiendwarTimer(now, now.AddSeconds(seconds));
                    // 占用期间新设的推进/生产从设立起暂停，剩余是完整时长，不能等下一次占用再取样。
                    if (PausesWhileOccupied(a.Key!) && state.Areas.TryGetValue(a.A, out var clockArea) && clockArea.Occupied)
                        timer = timer with { FrozenRemaining = timer.End - now };
                    state = state with { Timers = state.Timers.SetItem(timerKey, timer) };
                    break;
                case FiendwarOp.ResetTimer: state = state with { Timers = state.Timers.Remove(new(a.Key!, a.A)) }; break;
                case FiendwarOp.SetDungeon:
                    if (state.Dungeons.GetValueOrDefault(a.A) != a.Key)
                    {
                        state = state with { Dungeons = state.Dungeons.SetItem(a.A, a.Key!) };
                        pending.Enqueue(new(FiendwarOp.DungeonChanged, a.A));
                    }
                    break;
                case FiendwarOp.CreateEnemy:
                    int lane = ProductionLane(a.A);
                    FiendwarUnit created;
                    if (lane >= 0 && state.PendingProduction.TryGetValue(lane, out var production)) created = production.Unit;
                    else
                    {
                        var kind = script.EnemyRates[Weighted(script.EnemyRates.Select(r => r.Weight).ToArray())].Kind;
                        long serial = checked((uint)(state.NextUnit + 1));
                        state = state with { NextUnit = serial };
                        created = new(serial, kind);
                    }
                    if (state.Areas[a.A].Enemy is not null)
                    {
                        if (lane < 0) throw new InvalidOperationException("漩涡未知路线生产拥塞");
                        state = state with { PendingProduction = state.PendingProduction.SetItem(lane,
                            new(lane, created, now.AddSeconds(5))),
                            Timers = state.Timers.RemoveRange(state.Timers.Keys.Where(key =>
                                key.Kind == LaneName(lane) + "_create_enemy" || key.Kind == "warning_enemy" &&
                                (key.Area == 19 + lane * 2 || key.Area == 27 + lane))) };
                        break;
                    }
                    if (lane >= 0 && state.PendingProduction.ContainsKey(lane))
                    {
                        state = state with { PendingProduction = state.PendingProduction.Remove(lane) };
                        Symbol($"[{LaneName(lane)} creating enemy]", 0);
                    }
                    Area(a.A, state.Areas[a.A] with { Enemy = created });
                    break;
                case FiendwarOp.CreateSingleEnemy:
                case FiendwarOp.CreateSingleMonster:
                    if (!script.Guide || a.B <= 0) throw new InvalidOperationException("非原版引导固定遭遇");
                    state = state with { NextUnit = state.NextUnit + 1 };
                    var single = new FiendwarUnit(state.NextUnit, a.B);
                    Area(a.A, a.Op == FiendwarOp.CreateSingleEnemy ? state.Areas[a.A] with { Enemy = single } :
                        state.Areas[a.A] with { Monster = single });
                    int dungeon = script.Areas[a.A].DungeonId;
                    if (dungeon > 0) Act(new(FiendwarOp.SetDungeon, dungeon, Key: "open"));
                    break;
                case FiendwarOp.MoveEnemy:
                    var sourceArea = state.Areas[a.A]; var targetArea = state.Areas[a.B];
                    if (sourceArea.Enemy is null || sourceArea.Occupied) break;
                    // 前方已有军团时保留来源，不能把两支合成一支而悄悄吞掉敌军。
                    if (targetArea.Enemy is not null)
                    {
                        state = state with { Timers = state.Timers.SetItem(new("move_enemy", a.A), new(now, now.AddSeconds(5))) };
                        break;
                    }
                    Area(a.A, sourceArea with { Enemy = null, Warning = false });
                    Area(a.B, targetArea with { Enemy = sourceArea.Enemy, Warning = false });
                    state = state with { Timers = state.Timers.Remove(new("move_enemy", a.A)).Remove(new("warning_enemy", a.A)) };
                    break;
                case FiendwarOp.DeleteMonster: Area(a.A, state.Areas[a.A] with { Monster = null }); break;
                case FiendwarOp.WarningEnemy:
                    long sequence = checked(state.EventSequence + 1);
                    state = state with { EventSequence = sequence, WarningEvents = state.WarningEvents.SetItem(a.A, sequence) };
                    Area(a.A, state.Areas[a.A] with { Warning = true });
                    break;
                case FiendwarOp.DeleteAllEnemy:
                    foreach (int id in areaIds) Area(id, state.Areas[id] with { Enemy = null, Warning = false });
                    state = state with { Timers = state.Timers.RemoveRange(state.Timers.Keys.Where(k => k.Kind.Contains("enemy", StringComparison.Ordinal))),
                        PendingMoves = state.PendingMoves.Clear(), PendingProduction = state.PendingProduction.Clear() };
                    break;
                case FiendwarOp.CreateMonsters:
                    var available = areaIds.Where(id => script.Areas[id].DungeonId > 0 && script.Areas[id].Roles.IsEmpty &&
                        state.Areas[id] is { Enemy: null, Monster: null, Occupied: false }).ToList();
                    int count = state.Areas.Values.Count(v => v.Monster is not null);
                    while (count++ < 3 && available.Count > 0)
                    {
                        int pick = Draw(available.Count), id = available[pick]; available.RemoveAt(pick);
                        int monster = Draw(2) + 1;
                        state = state with { NextUnit = state.NextUnit + 1 };
                        Area(id, state.Areas[id] with { Monster = new(state.NextUnit, monster) });
                    }
                    break;
                case FiendwarOp.CreateMerchant:
                    var position = script.MerchantPositions[Draw(script.MerchantPositions.Length)];
                    var merchant = script.MerchantRates[Weighted(script.MerchantRates.Select(r => r.Weight).ToArray())];
                    state = state with { Merchant = new(position.Area, merchant.Kind, position.X, position.Y,
                        now.AddSeconds(checked(merchant.Seconds * pacing.MerchantStay))) };
                    break;
                case FiendwarOp.Clear: state = state with { Cleared = true }; break;
                case FiendwarOp.Fail: state = state with { Failed = true }; break;
                case FiendwarOp.MovieRadar or FiendwarOp.MovieBatteryOn or FiendwarOp.MovieBatteryOff or FiendwarOp.MovieCommandCenter:
                    MovieEvent(a.Op switch
                    {
                        FiendwarOp.MovieRadar => "[movie radar on]", FiendwarOp.MovieBatteryOn => "[movie battery on]",
                        FiendwarOp.MovieBatteryOff => "[movie battery off]", _ => "[movie command center on]"
                    });
                    effects.Add(a); break;
                case FiendwarOp.BossPatternInit or FiendwarOp.KillAllCharacters:
                    effects.Add(a); break;
                default: throw new InvalidOperationException("漩涡动作未实现：" + a.Op);
            }
        }
    }

    static string LaneName(int lane) => lane switch { 0 => "top", 1 => "mid", 2 => "bot", _ => throw new ArgumentOutOfRangeException(nameof(lane)) };
    static int ProductionLane(int destination) => destination switch { 14 or 24 => 0, 16 or 25 => 1, 18 or 26 => 2, _ => -1 };
    static int ProducerArea(FiendwarFieldState state, int lane) =>
        state.Symbols.GetValueOrDefault($"[{LaneName(lane)} outpost state]") == 1 ? 19 + lane * 2 :
        state.Symbols.GetValueOrDefault($"[{LaneName(lane)} command center state]") == 1 ? 27 + lane : 0;
    static int ProducerDestination(FiendwarFieldState state, int lane) => ProducerArea(state, lane) switch
    { 19 => 14, 21 => 16, 23 => 18, 27 => 24, 28 => 25, 29 => 26, _ => 0 };

    // 读条合同只有军团推进和前哨/兵营生产。恢复、预警、炮台不暂停。锚点是计时自己的区域，不是出生格。
    static bool PausesWhileOccupied(string kind) =>
        kind is "move_enemy" or "top_create_enemy" or "mid_create_enemy" or "bot_create_enemy";

    static FiendwarFieldState FreezeCombatClocks(FiendwarFieldState source, int area, DateTimeOffset now)
    {
        var timers = source.Timers;
        foreach (var row in source.Timers)
        {
            // End已到的留给Tick消费；不把截止改成DateTime.MaxValue。
            if (row.Key.Area != area || row.Value.FrozenRemaining is not null || !PausesWhileOccupied(row.Key.Kind) ||
                row.Value.End <= now) continue;
            timers = timers.SetItem(row.Key, row.Value with { FrozenRemaining = row.Value.End - now });
        }
        return ReferenceEquals(timers, source.Timers) ? source : source with { Timers = timers };
    }

    static FiendwarFieldState ResumeCombatClocks(FiendwarFieldState source, int area, DateTimeOffset now)
    {
        var timers = source.Timers;
        foreach (var row in source.Timers)
        {
            if (row.Key.Area != area || row.Value.FrozenRemaining is not { } remaining) continue;
            var duration = row.Value.End - row.Value.Started;
            var end = now + remaining;
            timers = timers.SetItem(row.Key, new(end - duration, end));
        }
        return ReferenceEquals(timers, source.Timers) ? source : source with { Timers = timers };
    }
}
