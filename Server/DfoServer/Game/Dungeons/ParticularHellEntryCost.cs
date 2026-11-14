using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

internal static class ParticularHellEntryCost
{
    internal const int PassItemId = 10161611;

    // 仅替代316已证的精炼时空石费用；次数、疲劳和提交时的实际选票沿原入场事务。
    public static DungeonRequiredItem? Select(int dungeonId, DungeonRequiredItem? required, InventorySnapshot inventory,
        EpicPieceCatalog? pieces, DateTimeOffset utcNow)
    {
        if (dungeonId != 316 || required is not { ItemId: 10158964, Count: 2, Flag: 1 } || pieces is null)
            return required;
        return InventoryMaterialConsumptionService.Plan(inventory, [new(PassItemId, 1)], pieces, utcNow).Accepted
            ? new(PassItemId, 1, 1) : required;
    }
}
