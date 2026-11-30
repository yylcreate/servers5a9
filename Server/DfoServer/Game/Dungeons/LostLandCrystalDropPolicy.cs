using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

// 遗忘之地普通怪与领主地区晶石可配置规则；官服 df_game_r 原表在当前 PVF/ARAD 中零残余，
// 这里以显式可调默认规则与 JSON 配置补齐普通怪/绿名/领主晶石掉落，不冒充官服精确概率。
internal sealed record LostLandCrystalDropRules
{
    public const int BlueCrystalId = 10092844;
    public const int RedCrystalId = 10092845;
    public const int WhiteCrystalId = 10092846;
    public const int BlackCrystalId = 10092847;
    public const int GoldCrystalId = 10092848;
    public const int RainbowCrystalId = 10092849;

    public static ImmutableDictionary<string, int> DefaultRegionCrystals { get; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["map/forgotten_land/"] = BlueCrystalId,
            ["map/forgotten_land_hiden/"] = BlueCrystalId,
            ["map/lost_land/distraction_forest/"] = RedCrystalId,
            ["map/lost_land/snowflower_mountain/"] = WhiteCrystalId,
            ["map/lost_land/disappeared_town/"] = BlackCrystalId,
            ["map/forgotten_land_jungle/"] = GoldCrystalId,
            ["map/forgotten_land_jungle_h/"] = GoldCrystalId,
            ["map/lost_land/lasttemple/"] = RainbowCrystalId
        }.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);

    public bool Enabled { get; init; } = true;
    public int NormalPermille { get; init; } = 350;
    public int NormalMinCount { get; init; } = 1;
    public int NormalMaxCount { get; init; } = 2;
    public int NamedPermille { get; init; } = 650;
    public int NamedMinCount { get; init; } = 2;
    public int NamedMaxCount { get; init; } = 4;
    public int BossPermille { get; init; } = 1000;
    public int BossMinCount { get; init; } = 5;
    public int BossMaxCount { get; init; } = 8;
    public int BossRainbowPermille { get; init; } = 300;
    public int BossRainbowMinCount { get; init; } = 1;
    public int BossRainbowMaxCount { get; init; } = 2;
    public int FeverMultiplier { get; init; } = 2;
    public IReadOnlyDictionary<string, int>? RegionCrystals { get; init; }

    public static LostLandCrystalDropRules Parse(string json)
    {
        LostLandCrystalDropRules rules;
        try
        {
            rules = JsonSerializer.Deserialize<LostLandCrystalDropRules>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }) ?? throw new InvalidDataException("遗忘之地晶石掉落配置不能为空");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("遗忘之地晶石掉落配置JSON格式无效", error);
        }
        rules.Validate();
        return rules;
    }

    public ImmutableArray<(string Prefix, int ItemId)> NormalizedRegionMappings()
    {
        var source = RegionCrystals ?? DefaultRegionCrystals;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var builder = ImmutableArray.CreateBuilder<(string Prefix, int ItemId)>(source.Count);
        foreach (var (rawPrefix, itemId) in source)
        {
            string normalized = NormalizePrefix(rawPrefix);
            if (!seen.Add(normalized))
                throw new InvalidDataException("遗忘之地晶石区域目录前缀重复: " + rawPrefix);
            if (itemId <= 0)
                throw new InvalidDataException("遗忘之地晶石物品ID必须为正整数: " + rawPrefix);
            builder.Add((normalized, itemId));
        }
        return builder.OrderByDescending(row => row.Prefix.Length).ThenBy(row => row.Prefix, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
    }

    public void Validate()
    {
        ValidateTier(NormalPermille, NormalMinCount, NormalMaxCount, "普通怪");
        ValidateTier(NamedPermille, NamedMinCount, NamedMaxCount, "绿名怪");
        ValidateTier(BossPermille, BossMinCount, BossMaxCount, "领主");
        ValidateTier(BossRainbowPermille, BossRainbowMinCount, BossRainbowMaxCount, "领主七彩额外");
        if (FeverMultiplier is < 1 or > 10)
            throw new InvalidDataException("遗忘之地Fever倍率须在1至10之间");
        var mappings = NormalizedRegionMappings();
        if (mappings.IsEmpty)
            throw new InvalidDataException("遗忘之地晶石区域映射表不能为空");

        static void ValidateTier(int permille, int min, int max, string label)
        {
            if (permille is < 0 or > 1000 || min < 1 || max < min || max > 500)
                throw new InvalidDataException($"遗忘之地{label}晶石概率或数量范围无效");
        }
    }

    internal static string NormalizePrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            throw new InvalidDataException("遗忘之地晶石区域目录前缀不能为空");
        string trimmed = prefix.Trim().Replace('\\', '/');
        return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
    }
}

internal sealed class LostLandCrystalDropPolicy
{
    public const string Rule = "lost-land-crystal-local-v1";
    readonly LostLandCrystalDropRules rules;
    readonly ImmutableArray<(string Prefix, int ItemId, DungeonItemDropPool Pool)> regions;
    readonly DungeonItemDropPool rainbowPool;

    public LostLandCrystalDropPolicy(LostLandCrystalDropRules rules, Func<int, ItemTemplate> resolveItem)
    {
        rules.Validate();
        this.rules = rules;
        var mappings = rules.NormalizedRegionMappings();
        var builder = ImmutableArray.CreateBuilder<(string, int, DungeonItemDropPool)>(mappings.Length);
        var pools = new Dictionary<int, DungeonItemDropPool>();
        foreach (var (prefix, itemId) in mappings)
        {
            if (!pools.TryGetValue(itemId, out var pool))
            {
                pool = PoolFor(itemId);
                pools.Add(itemId, pool);
            }
            builder.Add((prefix, itemId, pool));
        }
        regions = builder.MoveToImmutable();
        rainbowPool = pools.TryGetValue(LostLandCrystalDropRules.RainbowCrystalId, out var cachedRainbow)
            ? cachedRainbow
            : PoolFor(LostLandCrystalDropRules.RainbowCrystalId);

        DungeonItemDropPool PoolFor(int itemId)
        {
            var template = resolveItem(itemId);
            if (template.Id != itemId || template.Kind != ItemKind.Material || template.StackLimit < 1 || !template.Expiration.SupportsCreation)
                throw new InvalidDataException("遗忘之地转移晶石模板必须是可创建的材料: " + itemId);
            return new([new DungeonWeightedDropItem(template, 1)]);
        }
    }

    public static bool CanReward(DungeonEntryPlan entry, DungeonPlannedMonster monster) =>
        entry.LostLand is not null && !entry.IsPractice && !entry.IsQuestReplay && !entry.DisableItemDrops &&
        monster.SourceMap is not null && monster.Source is not null && monster.CanReportDeath &&
        !monster.IsFriendly && !monster.IsScriptedBoss && !monster.IsDummyMapBoss &&
        !monster.IsScriptedRetirement && monster.SpawnType <= 3 &&
        monster.AiCharacter is null && monster.AltarActor is null && monster.HellWave is null &&
        monster.ObjectKey != entry.CharacterId;

    public string? ResolveRegionKey(DungeonEntryPlan entry, DungeonPlannedMonster monster) =>
        rules.Enabled && CanReward(entry, monster) ? ResolveRegion(monster.SourceMap!.Path)?.Prefix : null;

    (string Prefix, int ItemId, DungeonItemDropPool Pool)? ResolveRegion(string mapPath)
    {
        string normalized = mapPath.Replace('\\', '/');
        foreach (var entry in regions)
        {
            if (normalized.StartsWith(entry.Prefix, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    public DungeonDropGenerationPlan Extend(DungeonDropGenerationPlan plan, DungeonEntryPlan entry,
        DungeonPlannedMonster monster, bool feverActive = false)
    {
        if (!rules.Enabled || !CanReward(entry, monster)) return plan;
        if (ResolveRegion(monster.SourceMap!.Path) is not { } region) return plan;

        bool isBoss = monster.IsBoss;
        bool isNamed = !isBoss && (monster.SpawnType is 1 or 2 ||
            string.Equals(monster.Source!.RankKind, "[named]", StringComparison.OrdinalIgnoreCase));
        int permille, minCount, maxCount;
        if (isBoss)
        {
            permille = rules.BossPermille; minCount = rules.BossMinCount; maxCount = rules.BossMaxCount;
        }
        else if (isNamed)
        {
            permille = rules.NamedPermille; minCount = rules.NamedMinCount; maxCount = rules.NamedMaxCount;
        }
        else
        {
            permille = rules.NormalPermille; minCount = rules.NormalMinCount; maxCount = rules.NormalMaxCount;
        }

        int feverScale = feverActive && rules.FeverMultiplier > 1 ? rules.FeverMultiplier : 1;
        var added = new List<DungeonDropTrial>(2);
        if (permille > 0)
            added.Add(BuildTrial(region.Pool, permille, minCount, maxCount, feverScale));
        if (isBoss && region.ItemId != LostLandCrystalDropRules.RainbowCrystalId && rules.BossRainbowPermille > 0)
            added.Add(BuildTrial(rainbowPool, rules.BossRainbowPermille, rules.BossRainbowMinCount, rules.BossRainbowMaxCount, feverScale));
        if (added.Count == 0) return plan;
        string source = feverScale > 1 ? $"{plan.ResourceSource};{Rule};fever" : $"{plan.ResourceSource};{Rule}";
        return new(source, plan.Trials.AddRange(added), plan.ReferenceQuality, plan.Amplification, plan.Sarpoza)
            { OrdinaryLukeDailySource = plan.OrdinaryLukeDailySource };

        static DungeonDropTrial BuildTrial(DungeonItemDropPool pool, int basePermille, int baseMin, int baseMax, int scale)
        {
            int effectivePermille = Math.Min(1000, checked(basePermille * scale));
            int effectiveMin = Math.Min(500, checked(baseMin * scale));
            int effectiveMax = Math.Min(500, Math.Max(effectiveMin, checked(baseMax * scale)));
            return new(effectivePermille, pool, effectiveMin, effectiveMax,
                ProbabilityDenominator: 1000, Category: DungeonDropCategory.Materials);
        }
    }
}
