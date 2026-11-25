using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal sealed partial class SinglePlayerDungeonRun
{
    static readonly DungeonPoint LostLandCapsuleSource = new(-1, -1);

    private bool CanUseLostLandWarp(DungeonLostLandWarp warp)
    {
        if (warp.RequiredDeadMonsterId is not { } monsterId) return true;
        var targets = current.Plan.Monsters
            .Where(monster => monster.MonsterId == monsterId && monster.CanReportDeath)
            .ToArray();
        return targets.Length > 0 && targets.All(monster => current.Dead.Contains(monster.ObjectKey));
    }

    internal bool CanMoveByLostLandCapsule(DungeonRunIdentity expected, DungeonPoint target) =>
        scriptedReturn is null && !HasPendingDeath && Matches(expected) &&
        Phase == SinglePlayerDungeonPhase.Dungeon && CanAdvance() &&
        current.Elevator is not { Completed: false } && !HasPendingLayer() &&
        entry.LostLand is not null && rooms.ContainsKey(target) &&
        target != current.Plan.Room.Map.Position &&
        entry.Maze.WarpMaps.Any(warp => warp.Source == LostLandCapsuleSource && warp.Destination == target);

    // 遗忘之地瞬移胶囊沿DGN (-1,-1)->dest 有向声明切房，不依赖当前房普通门，也不重置1800秒时限或房间缓存。
    public DungeonRunResult MoveByLostLandCapsule(DungeonRunIdentity expected, Guid actionId, DungeonPoint target)
    {
        if (scriptedReturn is not null) return Result(DungeonRunOutcome.Rejected);
        if (Replay(expected, actionId, "lost-land-capsule-move", target) is { } replay)
            return replay;
        if (actionId == Guid.Empty || !CanMoveByLostLandCapsule(expected, target))
            return Result(DungeonRunOutcome.Rejected);
        var next = rooms[target];
        acceptedActions.Add(actionId, new(expected, "lost-land-capsule-move", target));
        current = next;
        FreezeCurrentRoom();
        mapOperation = DungeonMapOperation.Current;
        mapPayload = current.Loaded ? DungeonMapPayload.Cached : DungeonMapPayload.Build;
        pendingLayerBaseAck = null;
        Phase = SinglePlayerDungeonPhase.Loading;
        Advance();
        return Result(DungeonRunOutcome.Accepted);
    }
}
