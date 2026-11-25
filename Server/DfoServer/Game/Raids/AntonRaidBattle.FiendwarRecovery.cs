namespace DfoServer.Game.Raids;

internal sealed partial class AntonRaidBattle
{
    void CaptureFiendwarFailuresLocked(AntonRaidBattleView candidate)
    {
        // 失效也可能来自全局清兵或代次更替；只有原Run/target及实际发生时刻齐备才是战败。
        foreach (var run in dungeonRuns.Values)
            if (run.Installed && !run.Cleared && candidate.FiendwarExpiredRuns.Contains(run.Id) &&
                !candidate.FiendwarBridgeReturns.ContainsKey(run.Id) && run.AreaPending is not { Superseded: true } &&
                candidate.Fiendwar is { } field && run.FiendwarTarget is { } target &&
                field.FailedTargets.GetValueOrDefault(target.Area) is { } failed && failed.RunId == run.Id &&
                failed.Target == target && field.FailedTargetTimes.TryGetValue(target.Area, out var failedAt))
                run.FiendwarFailureAt ??= failedAt;
    }

    internal bool CanReturnFiendwarDefeat(RaidActor actor, Guid run)
    {
        lock (gate) return actor.IsCurrent && Kind == RaidKind.Fiendwar && dungeonRuns.TryGetValue(run, out var original) &&
            original.Active.Contains(actor) && original.Installed && !original.Cleared && original.FiendwarFailureAt is not null &&
            original.AreaPending is not { Superseded: true } && current.FiendwarExpiredRuns.Contains(run) &&
            !current.FiendwarBridgeReturns.ContainsKey(run);
    }

    // 次数归本Battle的原角色，不另建在线目录；每个正式Run中的个人事实只消费一次。
    void RecordFiendwarFailureLocked(RaidDungeonRun run, IEnumerable<RaidActor> actors, DateTimeOffset failedAt)
    {
        if (Kind != RaidKind.Fiendwar || !run.Installed || run.Cleared || run.AreaPending is { Superseded: true } ||
            current.FiendwarBridgeReturns.ContainsKey(run.Id) ||
            current.FiendwarExpiredRuns.Contains(run.Id) && run.FiendwarFailureAt is null ||
            fiendwarDefinition is not { } definition || definition.DieImprisonSeconds.IsDefaultOrEmpty) return;
        var durations = definition.DieImprisonSeconds;
        var counts = current.FiendwarFailureCounts;
        var ends = current.FiendwarRecoveryEnds;
        foreach (var actor in actors)
        {
            if (!actor.IsCurrent || !run.Actors.Any(row => row.Actor == actor) || !run.FiendwarFailedMembers.Add(actor.Character)) continue;
            int before = counts.GetValueOrDefault(actor.Character);
            int count = before == int.MaxValue ? int.MaxValue : before + 1;
            var personalAt = run.FiendwarDepartureTimes.GetValueOrDefault(actor.Character, failedAt);
            if (personalAt > failedAt) personalAt = failedAt;
            uint end = checked((uint)personalAt.AddSeconds(durations[Math.Min(count, durations.Length) - 1]).ToUnixTimeSeconds());
            counts = counts.SetItem(actor.Character, count);
            ends = ends.SetItem(actor.Character, end);
        }
        if (counts != current.FiendwarFailureCounts)
            current = current with { FiendwarFailureCounts = counts, FiendwarRecoveryEnds = ends, Revision = current.Revision + 1 };
    }

    bool FiendwarImprisonedLocked(ushort character) =>
        current.FiendwarRecoveryEnds.GetValueOrDefault(character) > lukeClock.GetUtcNow().ToUnixTimeSeconds();

    internal bool FiendwarImprisoned(RaidActor actor)
    { lock (gate) return Kind == RaidKind.Fiendwar && actor.IsCurrent && FiendwarImprisonedLocked(actor.Character); }

    internal bool CanEnterFiendwarEncounter(RaidActor actor)
    { lock (gate) return actor.IsCurrent && members.ContainsKey(actor) && !FiendwarImprisonedLocked(actor.Character); }

    // 驻留遇敌不创建移动预留，也不能抢占正在旅行、准备或战斗的场地。
    internal bool CanEnterFiendwarResidentEncounter(RaidActor actor, int area)
    {
        lock (gate) return CanEnterFiendwarEncounter(actor) &&
            current.FiendwarPositions.GetValueOrDefault(actor.Character, -1) == area &&
            !fiendwarPending.ContainsKey(actor.Character) && !fiendwarAreaTravels.Contains(area) &&
            !fiendwarMovements.ContainsKey(actor.Character) && !fiendwarMovements.Values.Any(move => move.Destination == area) &&
            !fiendwarPending.Values.Any(pending => pending.Target.Area == area) &&
            !fiendwarEncounters.Values.Any(encounter => encounter.Area == area) &&
            !dungeonRuns.Values.Any(run => run.Active.Contains(actor));
    }
}
