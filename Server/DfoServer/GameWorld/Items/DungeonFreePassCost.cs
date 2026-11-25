using System.Collections.Immutable;
using PvfLib;

namespace DfoServer.GameWorld.Items;

// etc/freepassitem.etc [freepass item] 声明的非深渊入场通行证四元组：(世界地图ID, 子区键, 道具ID, 数量)。
// 当角色背包或账号金库同时持有常规入场材料与匹配通行证时，按声明顺序优先消耗通行证并照常计次。
internal readonly record struct DungeonFreePassCost(int WorldMapId, int SubKey, int ItemId, int Count)
{
    public static ImmutableArray<DungeonFreePassCost> Load(PvfArchive archive) => archive.Contains(CosmoPassCost.Path)
        ? Parse(archive.ReadTokens(CosmoPassCost.Path), archive.ResolveString)
        : [];

    internal static ImmutableArray<DungeonFreePassCost> Parse(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve)
    {
        var document = new PvfTokenDocument(tokens, resolve);
        var sections = document.Sections.Where(section => section.Name == "freepass item").ToArray();
        if (sections.Length == 0) return [];
        if (!document.Diagnostics.IsEmpty || sections.Length > 1 ||
            sections[0] is not { Children.Length: 0, IsBlock: true } section ||
            section.Values.Length % 4 != 0 || section.Values.Any(value => value.Type != 0))
            throw new InvalidDataException("通用副本通行证声明须为唯一完整整数四元组表");
        var rows = ImmutableArray.CreateBuilder<DungeonFreePassCost>(section.Values.Length / 4);
        var seen = new HashSet<(int WorldMapId, int SubKey, int ItemId)>();
        for (int at = 0; at < section.Values.Length; at += 4)
        {
            int worldMapId = section.Values[at].Value;
            int subKey = section.Values[at + 1].Value;
            int itemId = section.Values[at + 2].Value;
            int count = section.Values[at + 3].Value;
            if (worldMapId <= 0 || itemId <= 0 || count <= 0)
                throw new InvalidDataException("通用副本通行证编号或数量无效");
            if (seen.Add((worldMapId, subKey, itemId)))
                rows.Add(new(worldMapId, subKey, itemId, count));
        }
        return rows.ToImmutable();
    }
}
