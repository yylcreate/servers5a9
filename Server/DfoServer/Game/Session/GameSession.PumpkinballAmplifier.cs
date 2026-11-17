using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Quests;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    // 规划和提交均核对实际所在地图；活动版本同时进入既有库存事务的CAS前置条件。
    public InventoryResult PlanAndCommitPumpkinballInventory(ServerEventService events,
        Func<Character, InventoryEventPrecondition, InventoryResult> plan, ushort error)
    {
        bool AtMachine() => Selected is { } character &&
            towns.Areas.TryGetValue((character.Position.Town, character.Position.Area), out var area) &&
            PumpkinballAmplifierPolicy.HasMachine(area.Map(QuestEligibility.Completed(character)));
        return PlanAndCommitInventory(character =>
        {
            var state = events.Read(PumpkinballAmplifierPolicy.EventId);
            if (!state.Active || !AtMachine()) return InventoryResult.Reject(error);
            return plan(character, new(state.Schedule, timeProvider ?? TimeProvider.System));
        }, error, requireTown: true, allowSettlement: false, additionalGuard: AtMachine);
    }
}
