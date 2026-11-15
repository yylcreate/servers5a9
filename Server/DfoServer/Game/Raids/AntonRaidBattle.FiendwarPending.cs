using DfoServer.Game.Characters;
using System.Collections.Immutable;

namespace DfoServer.Game.Raids;

internal sealed partial class AntonRaidBattle
{
    readonly Dictionary<ushort, FiendwarPending> fiendwarPending = [];

    internal sealed class FiendwarPending
    {
        internal AntonRaidBattle Battle { get; }
        internal Guid Id { get; } = Guid.NewGuid();
        internal FiendwarAreaTravelReservation[] Members { get; private set; }
        internal FiendwarDungeonTarget Target { get; }
        internal Guid? RunId { get; set; }
        internal bool Cancelled { get; private set; }
        internal bool Completed { get; set; }
        internal bool Superseded { get; set; }
        internal FiendwarTakeover? Takeover { get; set; }
        internal bool HasInstalledRun
        { get { lock (Battle.gate) return RunId is { } id && Battle.dungeonRuns.TryGetValue(id, out var run) && run.Installed; } }
        internal FiendwarPending(AntonRaidBattle battle, FiendwarDungeonTarget target, FiendwarAreaTravelReservation[] members)
        { Battle = battle; Target = target; Members = members; }
        internal bool IsCurrent
        {
            get
            {
                lock (Battle.gate) return !Cancelled && !Completed && !Superseded &&
                    !TerminalRequested(Battle.current) && Members.All(row => row.Actor.IsCurrent &&
                        Battle.fiendwarPending.GetValueOrDefault(row.Actor.Character) == this) &&
                    (Takeover is { } transfer ? Battle.IsFiendwarTakeoverCurrent(transfer) : RunId is { } run ? Battle.IsFiendwarRunCurrent(run) :
                        Battle.IsFiendwarTargetCurrent(Target, Target.Dungeon, Target.MazeOrdinal));
            }
        }
        internal FiendwarTransitionReceipt Receipt(FiendwarAreaTravelReservation row, bool restoring = false) =>
            new(this, row.Actor, row.Expected, restoring ? row.Expected : row.Expected with {
                Position = row.Plan.Position!, Return = row.Plan.Return }, row.Generation, row.Epoch, restoring);
        internal void Cancel(bool notifyMembers = true)
        {
            lock (Battle.gate) Battle.CancelFiendwarPendingLocked(this, notifyMembers);
        }
        internal bool CanRestore(RaidActor actor)
        {
            lock (Battle.gate) return Cancelled && !Completed && !Superseded && actor.IsCurrent &&
                !Battle.fiendwarPending.ContainsKey(actor.Character) &&
                Battle.current.FiendwarPositions.GetValueOrDefault(actor.Character, -1) ==
                    Members.Single(row => row.Actor == actor).Expected.Position.Area;
        }
        internal void MarkCancelled() => Cancelled = true;
        internal void RemoveMember(RaidActor actor) => Members = Members.Where(row => row.Actor != actor).ToArray();
    }

    internal FiendwarPending? CaptureFiendwarPending(RaidActor actor)
    { lock (gate) return fiendwarPending.GetValueOrDefault(actor.Character) is { } pending && pending.IsCurrent ? pending : null; }

    internal FiendwarPending? FiendwarRunPending(Guid instance)
    { lock (gate) return dungeonRuns.GetValueOrDefault(instance)?.AreaPending; }

    internal void CancelFiendwarPending(RaidActor actor)
    {
        lock (gate)
            if (fiendwarPending.GetValueOrDefault(actor.Character) is { } pending && pending.Members.Any(row => row.Actor == actor))
                CancelFiendwarPendingLocked(pending);
    }

    internal bool HasInstalledFiendwarPendingRun(RaidActor actor)
    {
        lock (gate) return fiendwarPending.GetValueOrDefault(actor.Character)?.RunId is { } run &&
            dungeonRuns.TryGetValue(run, out var original) && original.Installed;
    }

    internal int FiendwarAdmissionPosition(RaidActor actor)
    { lock (gate) return CaptureFiendwarPending(actor)?.Target.Area ?? current.FiendwarPositions.GetValueOrDefault(actor.Character, FiendwarBaseArea); }

    internal FiendwarPending? ReserveFiendwarPending(FiendwarAreaTravelReservation[] rows, int source,
        FiendwarDungeonTarget target)
    {
        lock (gate)
        {
            if (fiendwarPending.Count + rows.Length > 8 || rows.Any(row => fiendwarPending.ContainsKey(row.Actor.Character)) ||
                !IsFiendwarTargetCurrent(target, target.Dungeon, target.MazeOrdinal)) return null;
            using var movement = ReserveFiendwarAreaMovement(rows.Select(row => row.Actor).ToArray(), source, target.Area);
            if (movement is null) return null;
            var pending = new FiendwarPending(this, target, rows);
            foreach (var row in rows) fiendwarPending.Add(row.Actor.Character, pending);
            RefreshFiendwarOccupancyLocked();
            return pending;
        }
    }

    void CancelFiendwarPendingLocked(FiendwarPending pending, bool notifyMembers = true)
    {
        if (pending.Cancelled || pending.Completed || pending.Superseded) return;
        pending.MarkCancelled();
        foreach (var row in pending.Members)
            if (fiendwarPending.GetValueOrDefault(row.Actor.Character) == pending) fiendwarPending.Remove(row.Actor.Character);
        RefreshFiendwarOccupancyLocked();
        // 已持原全员退出门禁的收尾者自己发布准确退场，不再向自己或队友排第二份失败。
        if (!notifyMembers) return;
        if (pending.Takeover is { Stage: not FiendwarTakeoverStage.Installed } transfer)
            DispatchFiendwarTakeoverFailure(transfer);
        // Restore只加入原发送泵的有界队列；不在Battle锁内等待owner、SQL或网络。
        foreach (var row in pending.Members) row.Restore(pending.Receipt(row, restoring: true));
    }

    // 这里只投递原固定名册；接收端不取owner/Battle锁，原资格留给退出门禁内复验。
    internal static bool DispatchFiendwarTakeoverFailure(FiendwarTakeover transfer)
    {
        if (transfer.Stage is FiendwarTakeoverStage.Installed or FiendwarTakeoverStage.Failed) return false;
        foreach (var row in transfer.Pending.Members.OrderBy(row => row.Actor.Character))
            if (row.Actor.Session.FiendwarTakeoverFailureArrived?.Invoke(transfer) == true) return true;
        return false;
    }

    void ReconcileFiendwarPendingLocked()
    {
        foreach (var pending in fiendwarPending.Values.Distinct().ToArray())
            if (!pending.IsCurrent) CancelFiendwarPendingLocked(pending);
    }

    void RefreshFiendwarOccupancyLocked()
    {
        if (current.Fiendwar is not { } field || field.Cleared || field.Failed) return;
        var occupied = FiendwarOccupiedAreas(current.FiendwarPositions);
        foreach (var area in field.Areas.Keys)
            if (field.Areas[area].Occupied != occupied.Contains(area))
                field = fiendwarEngine!.Occupy(field, area, occupied.Contains(area), lukeClock.GetUtcNow()).State;
        current = ProjectFiendwar(current with { Revision = current.Revision + 1 }, field);
        ScheduleLukeClockLocked();
    }

    int EffectiveFiendwarPosition(ushort character, int safePosition) =>
        fiendwarPending.GetValueOrDefault(character) is { Cancelled: false, Completed: false } pending
            ? pending.Target.Area : safePosition;

    HashSet<int> FiendwarOccupiedAreas(ImmutableDictionary<ushort, int> positions) =>
        positions.Select(row => EffectiveFiendwarPosition(row.Key, row.Value)).ToHashSet();

    void BindFiendwarPendingLocked(RaidDungeonRun run)
    {
        var pending = fiendwarPending.GetValueOrDefault(run.Actors[0].Actor.Character);
        if (pending is null) return;
        pending.RunId = run.Id;
        run.AreaPending = pending;
    }

    void ReleaseFiendwarPendingMemberLocked(RaidDungeonRun run, RaidActor actor)
    {
        if (run.Active.Count == 0 || run.AreaPending is not { Cancelled: false, Completed: false, Superseded: false } pending ||
            pending.RunId != run.Id) return;
        if (fiendwarPending.GetValueOrDefault(actor.Character) == pending) fiendwarPending.Remove(actor.Character);
        pending.RemoveMember(actor);
    }
}
