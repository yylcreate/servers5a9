using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

internal static class ParticularHellEntryCost
{
    internal const int PassItemId = 10161611;

    // 仅替代316已证的精炼时空石费用；优先使用时空石结晶及同分组通行证。
    public static DungeonRequiredItem? Select(int dungeonId, DungeonRequiredItem? required, InventorySnapshot inventory,
        EpicPieceCatalog? pieces, DateTimeOffset utcNow, ImmutableArray<DungeonFreePassCost> passes = default) =>
        dungeonId == 316 ? DungeonFreePassEntryCost.Select(dungeonId, required, inventory, pieces, utcNow, passes) : required;
}
