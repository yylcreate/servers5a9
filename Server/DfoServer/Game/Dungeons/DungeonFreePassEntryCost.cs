using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

// 统一优先选择 PVF `etc/freepassitem.etc` `[freepass item]` 声明的各副本入场通行证；
// 若当前没有有效/未到期通行证，则返回原副本材料要求（由后续入场提交校验材料是否充足）。
internal static class DungeonFreePassEntryCost
{
    static readonly ImmutableArray<DungeonFreePassCost> DefaultDaybreakPasses =
    [
        new(49, 72, DaybreakEntryCost.PassItemId, 1),
        new(49, 72, DaybreakEntryCost.DailyAttendancePassItemId, 1),
    ];

    static readonly ImmutableArray<DungeonFreePassCost> DefaultParticularHellPasses =
    [
        new(39, 46, ParticularHellEntryCost.PassItemId, 1),
    ];

    public static DungeonRequiredItem? Select(int dungeonId, DungeonRequiredItem? required, InventorySnapshot inventory,
        EpicPieceCatalog? pieces, DateTimeOffset utcNow, ImmutableArray<DungeonFreePassCost> passes = default)
    {
        if (required is not { Flag: 1, Count: > 0 } || pieces is null)
            return required;
        if (!MatchesOriginalCost(dungeonId, required))
            return required;

        var candidates = CandidatesForDungeon(dungeonId, passes);
        if (candidates.Length == 0)
            return required;

        foreach (var candidate in candidates)
        {
            if (InventoryMaterialConsumptionService.Plan(inventory, [new ItemMaterialCost(candidate.ItemId, candidate.Count)],
                pieces, utcNow).Accepted)
                return new(candidate.ItemId, candidate.Count, 1);
        }
        return required;
    }

    public static DungeonRequiredItem? SelectAncientInfinite(InventorySnapshot inventory, EpicPieceCatalog? pieces,
        DateTimeOffset utcNow, ImmutableArray<DungeonFreePassCost> passes = default)
    {
        if (pieces is null || passes.IsDefaultOrEmpty)
            return null;
        foreach (var candidate in passes)
        {
            if (candidate.WorldMapId != 13 || candidate.SubKey != -1) continue;
            if (InventoryMaterialConsumptionService.Plan(inventory, [new ItemMaterialCost(candidate.ItemId, candidate.Count)],
                pieces, utcNow).Accepted)
                return new(candidate.ItemId, candidate.Count, 1);
        }
        return null;
    }

    public static ItemMaterialCost SelectAssault(AssaultModeMissionRequirement requirement, InventorySnapshot inventory,
        EpicPieceCatalog pieces, DateTimeOffset utcNow, ImmutableArray<DungeonFreePassCost> passes = default)
    {
        if (!passes.IsDefaultOrEmpty)
        {
            foreach (var candidate in passes)
            {
                if (candidate.WorldMapId != 49 || candidate.SubKey is not (71 or 73)) continue;
                if (InventoryMaterialConsumptionService.Plan(inventory, [new ItemMaterialCost(candidate.ItemId, candidate.Count)],
                    pieces, utcNow).Accepted)
                    return new(candidate.ItemId, candidate.Count);
            }
        }
        return new(requirement.ItemId, requirement.ItemCount);
    }

    static bool MatchesOriginalCost(int dungeonId, DungeonRequiredItem required) => dungeonId switch
    {
        // 泰波尔斯(普通/单人) 10158964x1、泰波尔斯(引导) 10158700x6
        291100320 or 291100322 => required is { ItemId: 10158964, Count: 1, Flag: 1 },
        5349 => required is { ItemId: 10158700, Count: 6, Flag: 1 },
        // 黎明裂缝 10161610x20
        530 => required is { ItemId: 10161610, Count: 20, Flag: 1 },
        // 魔界裂缝 10158964x2
        316 => required is { ItemId: 10158964, Count: 2, Flag: 1 },
        // 艾肯 10161610x5
        5097 or 5098 => required is { ItemId: 10161610, Count: 5, Flag: 1 },
        // 魔兽 10303752x1
        >= 5335 and <= 5339 => required is { ItemId: 10303752, Count: 1, Flag: 1 },
        _ => false,
    };

    static DungeonFreePassCost[] CandidatesForDungeon(int dungeonId, ImmutableArray<DungeonFreePassCost> passes)
    {
        if (passes.IsDefault)
        {
            return dungeonId switch
            {
                530 => [.. DefaultDaybreakPasses],
                316 => [.. DefaultParticularHellPasses],
                _ => []
            };
        }
        if (passes.IsEmpty)
            return [];

        return dungeonId switch
        {
            291100320 or 291100322 or 5349 => passes.Where(row => row.WorldMapId == 45 && row.SubKey == -1).ToArray(),
            530 => passes.Where(row => row.WorldMapId == 49 && row.SubKey is 70 or 72).ToArray(),
            // 魔界裂缝优先使用 (39,46)（含时空石结晶 10161611），再使用 (39,44) 活动通行证。
            316 => [.. passes.Where(row => row.WorldMapId == 39 && row.SubKey == 46),
                    .. passes.Where(row => row.WorldMapId == 39 && row.SubKey == 44)],
            5097 or 5098 => passes.Where(row => row.WorldMapId == 48 && row.SubKey == -1).ToArray(),
            >= 5335 and <= 5339 => passes.Where(row => row.WorldMapId == 46 && row.SubKey == -1).ToArray(),
            _ => []
        };
    }
}
