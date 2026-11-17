using DfoServer.Game.Dungeons;

namespace DfoServer.Game.Raids;

internal sealed partial class AntonRaidBattle
{
    internal enum FiendwarTakeoverStage { Intent, Retired, Preparing, Installed, Failed }

    // 凭证归原Pending，不建第二套Run目录。旧Pending永远Superseded，不能在新准备收尾后复活。
    internal sealed class FiendwarTakeover(FiendwarPending source, FiendwarDungeonTarget target,
        DateTimeOffset started, DateTimeOffset deadline, bool restart)
    {
        internal Guid Id => Target.TakeoverId;
        internal FiendwarPending Source { get; } = source;
        internal FiendwarPending Pending { get; set; } = null!;
        internal Guid? SourceRun { get; } = source.RunId;
        internal FiendwarDungeonTarget Target { get; } = target;
        internal DateTimeOffset Started { get; } = started;
        internal DateTimeOffset Deadline { get; } = deadline;
        internal bool Restart { get; } = restart;
        internal FiendwarTakeoverStage Stage { get; set; }
        internal bool Current => Source.Battle.IsFiendwarTakeoverCurrent(this);
    }

    internal bool IsFiendwarTakeoverCurrent(FiendwarTakeover transfer)
    {
        lock (gate) return transfer.Stage != FiendwarTakeoverStage.Failed && !transfer.Pending.Cancelled &&
            !transfer.Pending.Superseded && !transfer.Pending.Completed && pendingTransition is null && !TerminalRequested(current) &&
            current.Fiendwar is { Failed: false, Cleared: false } field && lukeClock.GetUtcNow() < transfer.Deadline &&
            lukeClock.GetUtcNow() < field.Deadline &&
            transfer.Pending.Members.All(row => row.Actor.IsCurrent && fiendwarPending.GetValueOrDefault(row.Actor.Character) == transfer.Pending) &&
            MatchesFiendwarTakeoverPresence(transfer.Target, field.Areas[transfer.Target.Area]) &&
            current.DungeonGenerations.GetValueOrDefault(transfer.Target.Dungeon) == transfer.Target.Generation;
    }

    bool MatchesFiendwarTakeoverPresence(FiendwarDungeonTarget target, FiendwarAreaState presence) =>
        target.TakeoverId != Guid.Empty && fiendwarPending.Values.Any(pending => pending.Takeover is { } transfer &&
            transfer.Id == target.TakeoverId && transfer.Target == target && !pending.Cancelled && !pending.Superseded &&
            transfer.Stage != FiendwarTakeoverStage.Failed) &&
        target.EnemySerial != 0 && presence.Enemy is { } enemy && enemy.Serial == target.EnemySerial &&
        target.MonsterSerial != 0 && presence.Monster?.Serial == target.MonsterSerial &&
        (target.Side == FiendwarTargetSide.Monster ? target.Grade == 1 :
            target.Side == FiendwarTargetSide.Enemy && enemy.Grade == target.Grade);

    FiendwarTakeover? BeginFiendwarTakeoverLocked(FiendwarPending source, FiendwarFieldState field, bool restart)
    {
        if (source.Takeover is not null || source.Cancelled || source.Completed || source.Superseded ||
            fiendwarDefinition is not { Guide: false } || source.Target is not { Side: FiendwarTargetSide.Monster, FacilitySerial: 0 } old ||
            field.Areas[old.Area] is not { Enemy: { } enemy, Monster: { } monster } || monster.Serial != old.MonsterSerial ||
            current.DungeonGenerations.GetValueOrDefault(old.Dungeon) != old.Generation ||
            field.Failed || field.Cleared || TerminalRequested(current)) return null;
        int ordinal = restart ? old.MazeOrdinal : enemy.Kind switch { 1 => 0, 2 => 1, 3 => 2, 4 => 3, _ => -1 };
        if (ordinal < 0) return null;
        var now = lukeClock.GetUtcNow();
        var times = source.RunId is { } id && fiendwarEncounters.TryGetValue(id, out var encounter)
            ? (encounter.Started, encounter.Deadline) : (now, now.AddSeconds(checked(fiendwarDefinition.Areas[old.Area].LimitSeconds * fiendwarPolicy.DungeonLimit)));
        var deadline = times.Item2 < field.Deadline ? times.Item2 : field.Deadline;
        if (now >= deadline) return null;
        var target = old with { EnemySerial = enemy.Serial, MonsterSerial = monster.Serial, MazeOrdinal = ordinal,
            Side = restart ? FiendwarTargetSide.Monster : FiendwarTargetSide.Enemy,
            Grade = restart ? 1 : enemy.Grade, TakeoverId = Guid.NewGuid() };
        var transfer = new FiendwarTakeover(source, target, times.Item1, deadline, restart);
        var next = new FiendwarPending(this, target, source.Members) { Takeover = transfer };
        transfer.Pending = next;
        source.Superseded = true;
        foreach (var member in next.Members) fiendwarPending[member.Actor.Character] = next;
        fiendwarMazes[old.Dungeon] = (old.Generation, enemy.Serial, monster.Serial, ordinal);
        return transfer;
    }

    bool IsFiendwarIncomingCandidate(FiendwarPending pending, FiendwarFieldState? previous, FiendwarFieldState field) =>
        fiendwarDefinition is { Guide: false } && previous is not null && !field.Failed && !field.Cleared &&
        pending.Target.Side == FiendwarTargetSide.Monster && pending.Takeover is null &&
        !pending.Cancelled && !pending.Completed && !pending.Superseded &&
        previous.Areas[pending.Target.Area].Enemy is null && field.Areas[pending.Target.Area] is { Enemy: not null, Monster: { } monster } &&
        monster.Serial == pending.Target.MonsterSerial && lukeClock.GetUtcNow() < field.Deadline &&
        (pending.RunId is not { } id || !fiendwarEncounters.TryGetValue(id, out var encounter) || lukeClock.GetUtcNow() < encounter.Deadline);

    void CaptureFiendwarIncomingLocked(FiendwarFieldState? previous, FiendwarFieldState field)
    {
        foreach (var pending in fiendwarPending.Values.Distinct().ToArray())
            if (IsFiendwarIncomingCandidate(pending, previous, field))
                _ = BeginFiendwarTakeoverLocked(pending, field, !pending.HasInstalledRun);
    }

    internal FiendwarTakeover? CaptureFiendwarTakeover(RaidActor actor)
    {
        lock (gate) return fiendwarPending.GetValueOrDefault(actor.Character)?.Takeover is { Stage: FiendwarTakeoverStage.Intent } transfer &&
            transfer.Current ? transfer : null;
    }

    internal AntonRaidBattleChange? CompleteFiendwarNeutralSegment((RaidActor Actor, DungeonClearFact Fact)[] facts)
    {
        lock (gate)
        {
            if (facts.Length is < 1 or > 4 || !dungeonRuns.TryGetValue(facts[0].Fact.Identity.InstanceId, out var run) ||
                !run.Installed || run.Cleared || run.AreaPending is not { } pending || !pending.IsCurrent ||
                pending.Target is not { Side: FiendwarTargetSide.Monster, EnemySerial: > 0 } ||
                !run.Active.SetEquals(facts.Select(row => row.Actor)) || facts.Any(row => !row.Actor.IsCurrent ||
                    row.Fact.ConfirmedDeathEvents.Count == 0 || row.Fact.Identity.InstanceId != run.Id || row.Fact.DungeonId != run.Dungeon)) return null;
            // 自动重准备首段仍可进入唯一终段，不形成无限的中立重试链。
            if (pending.Takeover is { Restart: true } restart) pending.Takeover = null;
            var before = current;
            if (BeginFiendwarTakeoverLocked(pending, current.Fiendwar!, restart: false) is null) return null;
            current = current with { Revision = current.Revision + 1 };
            return new(before, current);
        }
    }

    internal bool RetireFiendwarTakeover(FiendwarTakeover transfer, bool abort = false)
    {
        lock (gate)
        {
            if (abort ? transfer.Stage == FiendwarTakeoverStage.Installed : !transfer.Current || transfer.Stage != FiendwarTakeoverStage.Intent) return false;
            if (transfer.SourceRun is { } id && dungeonRuns.TryGetValue(id, out var run))
            {
                if (run.AreaPending != transfer.Source) return false;
                foreach (var actor in run.Actors) entries.Remove((id, actor.Actor.Character));
                dungeonRuns.Remove(id); fiendwarEncounters.Remove(id); fiendwarBossReports.Remove(id);
                current = current with { FiendwarExpiredRuns = current.FiendwarExpiredRuns.Remove(id),
                    FiendwarBridgeReturns = current.FiendwarBridgeReturns.Remove(id),
                    FiendwarDungeonTimers = current.FiendwarDungeonTimers.Remove(transfer.Target.Area) };
                run.Active.Clear();
            }
            if (!abort) transfer.Stage = FiendwarTakeoverStage.Retired;
            current = current with { Revision = current.Revision + 1 };
            ScheduleLukeClockLocked();
            return true;
        }
    }
}
