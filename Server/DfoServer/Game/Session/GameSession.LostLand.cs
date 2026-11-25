using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Session;

internal sealed record LostLandMoveMapResult(InventoryResult Inventory, FormalDungeonReceipt? Move);

internal sealed partial class GameSession
{
    public LostLandMoveMapResult UseLostLandMoveMapConsumable(InventorySlot source, byte sourceX, byte sourceY,
        ItemCatalog catalog, TimeProvider? clock = null)
    {
        var sourcePoint = new DungeonPoint(sourceX, sourceY);
        var captured = owner.Execute(() =>
            Ready && Selected is not null && Phase == SessionPhase.Dungeon && PartyDungeon is null &&
            formalDungeon is { CharacterDead: false, Entry.LostLand: not null, PendingTutorialClear: null } active &&
            !active.Ground.HasPendingOperation && !HasPendingQuestScene &&
            active.Run.Phase == SinglePlayerDungeonPhase.Dungeon &&
            active.Run.Snapshot.CurrentMap.Position == sourcePoint
                ? (DungeonId: active.Entry.DungeonId, Identity: active.Run.Snapshot.Identity,
                    CurrentPos: active.Run.Snapshot.CurrentMap.Position, WarpMaps: active.Entry.Maze.WarpMaps)
                : ((uint DungeonId, DungeonRunIdentity Identity, DungeonPoint CurrentPos,
                    IReadOnlyList<DungeonWarpMap> WarpMaps)?)null);
        if (captured is null) return new(InventoryResult.Reject(19), null);

        DungeonPoint? plannedTarget = null;
        FormalDungeonReceipt? movedReceipt = null;
        var inventory = PlanAndCommitInventory(character =>
        {
            var item = character.Inventory.Find(source);
            if (item is null || catalog.ActionConsumable(item.Core.ItemId) is not
                {
                    Label: "[move map]",
                    Parameters: [var destX, var destY, >= 0 and <= ushort.MaxValue, >= 0 and <= ushort.MaxValue, 0],
                    AllowedDungeons: { Count: > 0 } allowed
                } definition ||
                !allowed.Contains(captured.Value.DungeonId) ||
                !definition.AllowsDungeon(captured.Value.DungeonId, inRaid: false))
                return InventoryResult.Reject(19);
            var target = new DungeonPoint(destX, destY);
            if (target == captured.Value.CurrentPos ||
                !captured.Value.WarpMaps.Any(warp => warp.Source == new DungeonPoint(-1, -1) && warp.Destination == target))
                return InventoryResult.Reject(19);
            plannedTarget = target;
            return InventoryActionConsumableService.Plan(character, source, definition, "[dungeon]",
                clock ?? timeProvider ?? TimeProvider.System);
        }, 19, requireTown: false, allowSettlement: false, requiredPhase: SessionPhase.Dungeon,
            additionalGuard: () =>
                PartyDungeon is null &&
                formalDungeon is { CharacterDead: false, Entry.LostLand: not null, PendingTutorialClear: null } active &&
                !active.Ground.HasPendingOperation && !HasPendingQuestScene &&
                active.Run.Snapshot.Identity == captured.Value.Identity &&
                active.Run.Snapshot.CurrentMap.Position == captured.Value.CurrentPos &&
                (plannedTarget is null
                    ? active.Run.Phase == SinglePlayerDungeonPhase.Dungeon
                    : active.Run.CanMoveByLostLandCapsule(captured.Value.Identity, plannedTarget.Value)),
            usedItem: source,
            onCommitted: () =>
            {
                if (plannedTarget is { } target && formalDungeon is { } active &&
                    active.Run.MoveByLostLandCapsule(captured.Value.Identity, Guid.NewGuid(), target).Outcome == DungeonRunOutcome.Accepted)
                {
                    CancelHostedDungeonEligibility();
                    SetState(SessionPhase.Loading);
                    movedReceipt = FormalReceipt();
                }
            });
        return new(inventory, movedReceipt);
    }

    public LostLandTimerReceipt? StartedLostLandTimer(FormalDungeonReceipt loaded) => owner.Execute(() =>
    {
        if (!loaded.LostLandStarted || formalDungeon?.Run.LostLandClock is not { Started: true } clock) return null;
        // 加载包发送期间的正常资产提交不能让本实例丢失到期任务；这里绑定实例而非旧角色revision。
        var candidate = new LostLandTimerReceipt(loaded.Generation, loaded.SelectionEpoch, loaded.Snapshot.Identity.InstanceId,
            clock.Admission.OpaqueValue, clock.Remaining, clock.Expired);
        return MatchesLostLandTimer(candidate) ? candidate : null;
    });

    public bool CanPublishLostLandTimer(LostLandTimerReceipt receipt) => owner.Execute(() =>
        MatchesLostLandTimer(receipt) && formalDungeon!.Run.LostLandClock!.Expired == receipt.Expired);

    public LostLandTimerReceipt? TickLostLandTimer(LostLandTimerReceipt receipt) => owner.Execute(() =>
    {
        if (!MatchesLostLandTimer(receipt)) return null;
        var clock = formalDungeon!.Run.LostLandClock!;
        if (clock.TryExpire()) SetState(SessionPhase.Settlement);
        return LostLandTimer(clock);
    });

    public TownTravelReceipt? ReturnFromExpiredLostLand(LostLandTimerReceipt receipt) => owner.Execute(() =>
        receipt.Expired && MatchesLostLandTimer(receipt) && formalDungeon!.Run.LostLandClock!.Expired
            ? ReturnFromFormalDungeonCore(false) : null);

    bool MatchesLostLandTimer(LostLandTimerReceipt receipt) => Ready && Selected is not null &&
        owner.Generation == receipt.Generation && SelectionEpoch == receipt.SelectionEpoch &&
        Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement &&
        formalDungeon is { Run.LostLandClock.Started: true } dungeon &&
        dungeon.Run.Snapshot.Identity.InstanceId == receipt.InstanceId && dungeon.Run.Snapshot.Identity.CharacterId == Selected.Id;

    LostLandTimerReceipt LostLandTimer(LostLandRunClock clock) => new(owner.Generation, SelectionEpoch,
        formalDungeon!.Run.Snapshot.Identity.InstanceId, clock.Admission.OpaqueValue, clock.Remaining, clock.Expired);
}
