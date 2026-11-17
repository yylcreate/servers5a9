using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Game.Events;

internal static class PumpkinballAmplifierPolicy
{
    public const ushort EventId = 2522;
    public const int NpcId = 400001108;
    public const int ShopId = 400000099;
    public const int MaterialId = 490013732;
    public static bool HasMachine(TownMap? map) => map is { Error: null } && map.Npcs.Any(npc => npc.Id == NpcId);
    public static bool Matches(InventoryEventPrecondition? required) => required is not null &&
        required.Schedule.EventId == EventId && required.Active && required.Matches(required.Schedule);
}
