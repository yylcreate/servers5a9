using System.Collections.Immutable;
using PvfLib;

namespace DfoServer.GameWorld.Dungeons;

internal readonly record struct DazzlementWeightedCount(int Count, int Weight);

internal readonly record struct DazzlementOpenSlotRule(int Floor, int SlotIndex);

internal readonly record struct DazzlementDungeonEntry(int DungeonId, int Grade, int Weight);

internal readonly record struct DazzlementDropEntry(int ItemId, int Weight, int Count);

internal sealed record DazzlementDropPool(int Grade, int RollCount, ImmutableArray<DazzlementDropEntry> Entries, long TotalWeight);

internal sealed class DazzlementTowerCatalog
{
    public const string ResourcePath = "etc/towerofdazzlement.etc";
    public const int SelectSlotCount = 4;

    public int MaxLayer { get; }
    public int BasicRewardItemId { get; }
    public ImmutableArray<DazzlementWeightedCount> BasicRewardDropCounts { get; }
    public long BasicRewardTotalWeight { get; }
    public int BaseLayerDungeonId { get; }
    public int OpenSlotKeyItemId { get; }
    public ImmutableDictionary<int, int> OpenRewardSlots { get; }
    public ImmutableArray<DazzlementDungeonEntry> Dungeons { get; }
    public ImmutableDictionary<int, DazzlementDungeonEntry> DungeonsById { get; }
    public long TotalDungeonWeight { get; }
    public ImmutableDictionary<int, DazzlementDropPool> DropListsByGrade { get; }

    public DazzlementTowerCatalog(PvfArchive archive) : this(archive.ReadTokens(ResourcePath), archive.ResolveString) { }

    internal DazzlementTowerCatalog(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve)
    {
        var document = new PvfTokenDocument(tokens, resolve);
        if (!document.Diagnostics.IsEmpty) throw new InvalidDataException("眩惑之塔专表块结构异常");
        var sections = document.Sections;

        MaxLayer = Scalar("max layer", 1, 100);
        BasicRewardItemId = Scalar("basic reward item index", 1, int.MaxValue);
        BaseLayerDungeonId = Scalar("base layer dungeon index", 1, int.MaxValue);
        OpenSlotKeyItemId = Scalar("open slot key item index", 1, int.MaxValue);

        var basicTokens = Integers("basic reward drop count");
        if (basicTokens.Length % 2 != 0) throw new InvalidDataException("眩惑之塔 [basic reward drop count] 须为成对整数");
        var basicBuilder = ImmutableArray.CreateBuilder<DazzlementWeightedCount>(basicTokens.Length / 2);
        long basicWeight = 0;
        for (int i = 0; i < basicTokens.Length; i += 2)
        {
            int count = basicTokens[i], weight = basicTokens[i + 1];
            if (count <= 0 || weight <= 0) throw new InvalidDataException("眩惑之塔基础奖励数量与权重须为正整数");
            basicWeight = checked(basicWeight + weight);
            basicBuilder.Add(new(count, weight));
        }
        if (basicWeight <= 0 || basicWeight > int.MaxValue) throw new InvalidDataException("眩惑之塔基础奖励总权重无效");
        BasicRewardDropCounts = basicBuilder.MoveToImmutable();
        BasicRewardTotalWeight = basicWeight;

        var openSlotTokens = Integers("open reward slot");
        if (openSlotTokens.Length % 2 != 0) throw new InvalidDataException("眩惑之塔 [open reward slot] 须为成对整数");
        var openSlots = ImmutableDictionary.CreateBuilder<int, int>();
        var usedSlotIndexes = new HashSet<int>();
        for (int i = 0; i < openSlotTokens.Length; i += 2)
        {
            int floor = openSlotTokens[i], slot = openSlotTokens[i + 1];
            if (floor < 1 || floor > MaxLayer || slot is < 1 or >= SelectSlotCount)
                throw new InvalidDataException($"眩惑之塔开槽规则越界: floor={floor}, slot={slot}");
            if (!openSlots.TryAdd(floor, slot) || !usedSlotIndexes.Add(slot))
                throw new InvalidDataException($"眩惑之塔开槽楼层或槽位重复: floor={floor}, slot={slot}");
        }
        OpenRewardSlots = openSlots.ToImmutable();

        var dungeonTokens = Integers("dungeon list");
        if (dungeonTokens.Length % 3 != 0) throw new InvalidDataException("眩惑之塔 [dungeon list] 须为三元组");
        var dungeonBuilder = ImmutableArray.CreateBuilder<DazzlementDungeonEntry>(dungeonTokens.Length / 3);
        var dungeonMap = ImmutableDictionary.CreateBuilder<int, DazzlementDungeonEntry>();
        long totalDungeonWeight = 0;
        for (int i = 0; i < dungeonTokens.Length; i += 3)
        {
            int dungeonId = dungeonTokens[i], grade = dungeonTokens[i + 1], weight = dungeonTokens[i + 2];
            if (dungeonId <= 0 || grade < 0 || weight <= 0)
                throw new InvalidDataException($"眩惑之塔地下城条目非法: id={dungeonId}, grade={grade}, weight={weight}");
            var entry = new DazzlementDungeonEntry(dungeonId, grade, weight);
            if (!dungeonMap.TryAdd(dungeonId, entry))
                throw new InvalidDataException($"眩惑之塔地下城编号重复: {dungeonId}");
            totalDungeonWeight = checked(totalDungeonWeight + weight);
            dungeonBuilder.Add(entry);
        }
        if (totalDungeonWeight <= 0 || totalDungeonWeight > int.MaxValue || !dungeonMap.ContainsKey(BaseLayerDungeonId))
            throw new InvalidDataException("眩惑之塔地下城池权重或基础入口缺失");
        Dungeons = dungeonBuilder.MoveToImmutable();
        DungeonsById = dungeonMap.ToImmutable();
        TotalDungeonWeight = totalDungeonWeight;

        var dropBlocks = sections.Where(row => row.Name == "drop list").ToArray();
        if (dropBlocks.Length == 0) throw new InvalidDataException("眩惑之塔缺少 [drop list]");
        var dropPools = ImmutableDictionary.CreateBuilder<int, DazzlementDropPool>();
        foreach (var block in dropBlocks)
        {
            if (!block.IsBlock || block.Values.Length < 5 || block.Values.Any(v => v.Type != 0))
                throw new InvalidDataException("眩惑之塔 [drop list] 须为块级整数列表");
            int grade = block.Values[0].Value;
            int rollCount = block.Values[1].Value;
            if (grade < 0 || rollCount <= 0 || (block.Values.Length - 2) % 3 != 0)
                throw new InvalidDataException($"眩惑之塔 [drop list] 格式非法: grade={grade}, rollCount={rollCount}");
            var entries = ImmutableArray.CreateBuilder<DazzlementDropEntry>((block.Values.Length - 2) / 3);
            long poolWeight = 0;
            for (int i = 2; i < block.Values.Length; i += 3)
            {
                int itemId = block.Values[i].Value, weight = block.Values[i + 1].Value, count = block.Values[i + 2].Value;
                if (itemId <= 0 || weight <= 0 || count <= 0)
                    throw new InvalidDataException($"眩惑之塔掉落条目非法: grade={grade}, item={itemId}, weight={weight}, count={count}");
                poolWeight = checked(poolWeight + weight);
                entries.Add(new(itemId, weight, count));
            }
            if (poolWeight <= 0 || poolWeight > int.MaxValue)
                throw new InvalidDataException($"眩惑之塔掉落池总权重无效: grade={grade}");
            if (!dropPools.TryAdd(grade, new(grade, rollCount, entries.MoveToImmutable(), poolWeight)))
                throw new InvalidDataException($"眩惑之塔 [drop list] 档位重复: {grade}");
        }
        DropListsByGrade = dropPools.ToImmutable();
        foreach (var entry in Dungeons)
        {
            if (!DropListsByGrade.ContainsKey(entry.Grade))
                throw new InvalidDataException($"眩惑之塔地下城 {entry.DungeonId} 缺少档位 {entry.Grade} 掉落表");
        }

        int Scalar(string name, int minimum, int maximum)
        {
            var row = Required(name);
            if (row.IsBlock || row.Values.Length != 1) throw new InvalidDataException("眩惑之塔标量形状非法: " + name);
            int value = Integer(row.Values[0]);
            return value >= minimum && value <= maximum ? value : throw new InvalidDataException("眩惑之塔标量越界: " + name);
        }
        ImmutableArray<int> Integers(string name)
        {
            var row = Required(name);
            if (!row.IsBlock || row.Values.Length == 0) throw new InvalidDataException("眩惑之塔列表缺失: " + name);
            return [.. row.Values.Select(Integer)];
        }
        PvfTokenSection Required(string name)
        {
            var found = sections.Where(row => row.Name == name).ToArray();
            return found.Length == 1 ? found[0] : throw new InvalidDataException("眩惑之塔专表字段缺失或重复: " + name);
        }
        static int Integer(PvfToken value) => value.Type == 0 ? value.Value : throw new InvalidDataException("眩惑之塔专表需要整数");
    }

    public DazzlementDungeonEntry SelectDungeon(Func<int, int> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        int roll = draw(checked((int)TotalDungeonWeight));
        if (roll < 0 || roll >= TotalDungeonWeight) throw new InvalidDataException("眩惑之塔抽图随机值越界");
        long acc = 0;
        foreach (var entry in Dungeons)
        {
            acc += entry.Weight;
            if (roll < acc) return entry;
        }
        return Dungeons[^1];
    }

    public int RollBasicRewardCount(Func<int, int> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        int roll = draw(checked((int)BasicRewardTotalWeight));
        if (roll < 0 || roll >= BasicRewardTotalWeight) throw new InvalidDataException("眩惑之塔基础数量随机值越界");
        long acc = 0;
        foreach (var entry in BasicRewardDropCounts)
        {
            acc += entry.Weight;
            if (roll < acc) return entry.Count;
        }
        return BasicRewardDropCounts[^1].Count;
    }

    public ImmutableArray<(int ItemId, int Count)> RollStashDrops(int grade, Func<int, int> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        if (!DropListsByGrade.TryGetValue(grade, out var pool))
            throw new InvalidDataException($"眩惑之塔缺少档位 {grade} 掉落表");
        var result = ImmutableArray.CreateBuilder<(int ItemId, int Count)>(pool.RollCount);
        int totalWeight = checked((int)pool.TotalWeight);
        for (int i = 0; i < pool.RollCount; i++)
        {
            int roll = draw(totalWeight);
            if (roll < 0 || roll >= totalWeight) throw new InvalidDataException("眩惑之塔储物箱随机值越界");
            long acc = 0;
            DazzlementDropEntry picked = pool.Entries[^1];
            foreach (var entry in pool.Entries)
            {
                acc += entry.Weight;
                if (roll < acc) { picked = entry; break; }
            }
            result.Add((picked.ItemId, picked.Count));
        }
        return result.MoveToImmutable();
    }

    public int? UnlockedSlotForFloor(int floor) =>
        OpenRewardSlots.TryGetValue(floor, out int slot) ? slot : null;

    public bool IsDungeon(int dungeonId) => DungeonsById.ContainsKey(dungeonId);
}
