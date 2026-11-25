using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

internal static class DaybreakEntryCost
{
    internal const int PassItemId = 490011739;
    internal const int DailyAttendancePassItemId = 490013045;

    // 黎明通行证统一委托至 DungeonFreePassEntryCost；保留既定两款默认券兼容性。
    public static DungeonRequiredItem? Select(int dungeonId, DungeonRequiredItem? required, InventorySnapshot inventory,
        EpicPieceCatalog? pieces, DateTimeOffset utcNow, ImmutableArray<DungeonFreePassCost> passes = default) =>
        dungeonId == 530 ? DungeonFreePassEntryCost.Select(dungeonId, required, inventory, pieces, utcNow, passes) : required;
}
