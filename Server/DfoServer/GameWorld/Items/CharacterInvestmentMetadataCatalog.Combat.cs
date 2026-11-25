using System.Collections.Concurrent;
using System.Collections.Immutable;
using PvfLib;

namespace DfoServer.GameWorld.Items;

// 官方风格战斗力（cp-official/v1）只读取装备脚本中的静态数值与伤害词条；不执行条件脚本，不读客户端面板。
// Stat 为规范化名称；Mode 为 `+`/`%`；Element 仅白字使用，`all` 表示无属性白字。Conditional 区分条件阶梯与普通叠加。
internal sealed record CombatEffectRow(string Stat, string Mode, string Element, double Value, bool Conditional = false)
{
    public bool Standing { get; init; }
    public bool RevisedOnly { get; init; }
    public bool ExcludedFromRework { get; init; }
    public int? HighestElementWhiteGroup { get; init; }
    public int WhiteSelector { get; init; } = -1;
    public bool StaticAttribute => Mode is "+" or "%" && Stat is "physical attack" or "magical attack" or
        "equipment physical attack" or "equipment magical attack" or "separate attack" or
        "physical critical hit" or "magical critical hit" or "all elemental attack" or
        "fire attack" or "water attack" or "dark attack" or "light attack" or
        "unique increase damage" or "add increase damage" or "unique increase critical damage" or
        "add increase critical damage" or "all attack bonus rate" or "skill attack bonus rate" or "add absolute damage buff";
    public bool AppliesToStaticScore(int upgrade) => !ExcludedFromRework &&
        (MinimumUpgrade is not { } minimum || upgrade >= minimum && upgrade <= MaximumUpgrade) &&
        (!Conditional || Standing || MinimumUpgrade is not null || StaticAttribute && Value > 0);
    public bool AppliesToStandingScore(int upgrade) => !ExcludedFromRework && (!Conditional || Standing ||
        (MinimumUpgrade is { } minimum && upgrade >= minimum && upgrade <= MaximumUpgrade));
    public int? MinimumUpgrade { get; init; }
    public int MaximumUpgrade { get; init; }
}
internal sealed record CombatSetTier(int Threshold, ImmutableArray<CombatEffectRow> Rows);

internal sealed partial class CharacterInvestmentMetadataCatalog
{
    readonly ConcurrentDictionary<int, Lazy<ImmutableArray<CombatEffectRow>>> combatItems = new();
    readonly ConcurrentDictionary<int, Lazy<ImmutableArray<CombatSetTier>>> combatSets = new();
    readonly Lazy<ImmutableDictionary<int, ImmutableArray<CombatEffectRow>>> combatCollectBox;

    public ImmutableArray<CombatEffectRow> ReadCombatCollectBox(int rewardId) =>
        combatCollectBox.Value.TryGetValue(rewardId, out var rows)
            ? rows : throw new InvalidDataException("战斗力收集箱奖励不存在");

    ImmutableDictionary<int, ImmutableArray<CombatEffectRow>> ReadCombatCollectBoxRewards()
    {
        var rewards = ImmutableDictionary.CreateBuilder<int, ImmutableArray<CombatEffectRow>>();
        foreach (var reward in Roots(Document("localization/collectbox/collectboxbuffinfo.etc"), "enchant info"))
        {
            if (!reward.IsBlock || reward.Values is not [{ Type: 0, Value: > 0 } id] || rewards.ContainsKey(id.Value))
                throw new InvalidDataException("战斗力收集箱奖励编号无效");
            var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
            CollectRows(reward.Children, rows, true, false);
            rewards.Add(id.Value, rows.ToImmutable());
        }
        return rewards.ToImmutable();
    }

    // 根级数值（力量/智力/三攻/暴击/属强）只取根声明；伤害词条（白字/黄字/爆伤/黄追/爆追/技攻/所攻）
    // 可能位于 [if]/[then] 等条件块内，按“装备常驻面板口径”递归收集。
    static readonly ImmutableHashSet<string> RootStats = ImmutableHashSet.Create(StringComparer.Ordinal,
        "physical attack", "magical attack", "equipment physical attack", "equipment magical attack", "separate attack",
        "physical critical hit", "magical critical hit", "all elemental attack", "fire attack", "water attack",
        "dark attack", "light attack");
    static readonly ImmutableHashSet<string> StatBlockStats = ImmutableHashSet.Create(StringComparer.Ordinal,
        "physical attack", "magical attack", "equipment physical attack", "equipment magical attack", "separate attack",
        "physical critical hit", "magical critical hit", "all elemental attack", "fire attack", "water attack",
        "dark attack", "light attack", "skill attack bonus rate", "all attack bonus rate", "add increase damage",
        "add increase critical damage");

    // 仅供资源自测普查；运行时按已穿戴物品逐件查询。
    internal IEnumerable<int> CombatEquipmentIds => equipment.Keys;

    public ImmutableArray<CombatEffectRow> ReadCombatEffects(int itemId)
    {
        if (!equipment.TryGetValue(itemId, out var path))
            throw new InvalidDataException("战斗力装备模板不存在");
        return combatItems.GetOrAdd(itemId, _ => new(() =>
        {
            var chain = EquipmentChain(Path("equipment", path));
            var names = chain.SelectMany(document => document.Sections.Select(row => row.Name)).Distinct(StringComparer.Ordinal);
            var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
            var effective = names.Where(name => name != "piece set ability")
                .ToDictionary(name => name, name => CombatEffective(chain, name), StringComparer.Ordinal);
            // 子层声明覆盖父层，与建设套装/附魔口径一致。保留源文档相邻 if/then 的门槛关系。
            foreach (var document in chain)
            {
                CollectRows(document.Sections, rows, true, false,
                    row => effective.TryGetValue(row.Name, out var section) &&
                        section.Any(candidate => ReferenceEquals(candidate, row)));
            }
            return rows.ToImmutable();
        })).Value;
    }

    // 战斗力只需成员归属：取子层优先的首个正整数套装编号；不复用建设分的严格阶梯校验（真实资源大量空阶梯/重复件数）。
    public int? ReadCombatSetId(int itemId)
    {
        if (!equipment.TryGetValue(itemId, out var path))
            throw new InvalidDataException("战斗力装备模板不存在");
        var declaration = CombatEffective(EquipmentChain(Path("equipment", path)), "part set index");
        foreach (var row in declaration)
            if (!row.IsBlock && row.Values.FirstOrDefault(t => t.Type == 0).Value is > 0 and var id) return id;
        return null;
    }

    public ImmutableArray<CombatSetTier> ReadCombatSetTiers(int setId)
    {
        return combatSets.GetOrAdd(setId, id => new(() =>
        {
            var tiers = CombatEffective(EquipmentChain(SetPath(id)), "piece set ability");
            // 同件数重复声明合并词条（子层已优先），空效果阶梯仍计件数分；件数头非法才拒绝。
            var merged = new SortedDictionary<int, ImmutableArray<CombatEffectRow>.Builder>();
            foreach (var tier in tiers)
            {
                if (!tier.IsBlock || tier.Values.Length != 1 || tier.Values[0].Type != 0 || tier.Values[0].Value <= 0)
                    throw new InvalidDataException("战斗力套装阶梯无效");
                if (!merged.TryGetValue(tier.Values[0].Value, out var rows))
                    merged.Add(tier.Values[0].Value, rows = ImmutableArray.CreateBuilder<CombatEffectRow>());
                CollectRows(tier.Children, rows, true, false);
            }
            return merged.Select(pair => new CombatSetTier(pair.Key, pair.Value.ToImmutable())).ToImmutableArray();
        })).Value;
    }

    public ImmutableArray<CombatEffectRow> ReadCombatEnchant(int cardId, byte index)
    {
        if (cardId <= 0 || !stackable.TryGetValue(cardId, out var path))
            throw new InvalidDataException("战斗力附魔卡不存在");
        var document = Document(Path("stackable", path));
        var table = One(document, "enchant table");
        if (table is null || !table.IsBlock) throw new InvalidDataException("战斗力附魔表缺失");
        var entry = table.Children.FirstOrDefault(row => row.Name == "enchant index" && row.Values.Length == 1 &&
            row.Values[0].Type == 0 && row.Values[0].Value == index);
        if (entry is null) throw new InvalidDataException("战斗力附魔索引缺失");
        var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
        CollectRows(entry.Children, rows, true, false);
        return rows.ToImmutable();
    }

    void CollectRows(ImmutableArray<PvfTokenSection> sections, ImmutableArray<CombatEffectRow>.Builder output,
        bool root, bool conditional, Func<PvfTokenSection, bool>? included = null)
    {
        PvfTokenSection? condition = null;
        foreach (var row in sections)
        {
            if (included is not null && !included(row))
            {
                condition = null;
                continue;
            }
            if (row.Name == "then" && condition is { IsBlock: true })
            {
                var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
                Collect(row, rows, root, conditional);
                bool highestElement = IsHighestElementWhiteCondition(condition, row, out int whiteGroup);
                bool standing = IsStandingCondition(condition, row, out int? minimum, out int maximum);
                foreach (var effect in rows)
                    output.Add(highestElement ? effect with
                    {
                        Standing = true,
                        HighestElementWhiteGroup = whiteGroup
                    } : standing ? effect with
                    {
                        Standing = minimum is null,
                        MinimumUpgrade = minimum,
                        MaximumUpgrade = maximum
                    } : effect);
            }
            else
                Collect(row, output, root, conditional);
            condition = row.Name == "if" && !conditional ? row : null;
        }
    }

    // 周期按最高属强选择的同组属白是常驻互斥分支；不能把四种属性各算一份。
    bool IsHighestElementWhiteCondition(PvfTokenSection condition, PvfTokenSection action, out int group)
    {
        group = 0;
        if (!condition.IsBlock || !action.IsBlock || condition.Values.Length != 0 || action.Values.Length != 0 ||
            condition.Children.Length != 2 || action.Children.Length != 3)
            return false;
        var times = condition.Children.Where(row => row.Name == "time").ToArray();
        var comparisons = condition.Children.Where(row => row.Name == "compare stat").ToArray();
        if (times.Length != 1 || comparisons.Length != 1) return false;
        var time = times[0];
        if (time.IsBlock || time.Values.Length != 3 || !time.Children.IsEmpty ||
            Number(time.Values[0]) is not (> 0 and <= 5000) || Number(time.Values[1]) != 1 ||
            Number(time.Values[2]) is not { } initial || initial != 0 && initial != Number(time.Values[0]))
            return false;
        var comparison = comparisons[0];
        if (!comparison.IsBlock || !comparison.Values.IsEmpty || comparison.Children.Length != 1)
            return false;
        var selector = comparison.Children[0];
        if (selector.Name != "compare target stat" || selector.IsBlock || !selector.Children.IsEmpty ||
            selector.Values.Length != 2 || Text(selector.Values[1]) != "maximum") return false;
        string? element = Text(selector.Values[0]) switch
        {
            "fire attack" => "fire", "water attack" => "water", "light attack" => "light", "dark attack" => "dark",
            _ => null
        };
        if (element is null) return false;
        var targets = action.Children.Where(row => row.Name == "target").ToArray();
        var durations = action.Children.Where(row => row.Name == "equipment duration").ToArray();
        var whites = action.Children.Where(row => row.Name == "add absolute damage buff").ToArray();
        if (targets.Length != 1 || durations.Length != 1 || whites.Length != 1) return false;
        var target = targets[0];
        var duration = durations[0];
        var white = whites[0];
        if (target.IsBlock || !target.Children.IsEmpty || target.Values.Length != 2 ||
            Text(target.Values[0]) != "myself" || Number(target.Values[1]) != -1 ||
            duration.IsBlock || !duration.Children.IsEmpty || duration.Values.Length != 1 ||
            Number(duration.Values[0]) is not { } lifetime || lifetime != 0 && lifetime < Number(time.Values[0]) ||
            white.IsBlock || !white.Children.IsEmpty || white.Values.Length != 4 || white.Values[0].Type != 0 ||
            Text(white.Values[1]) != element || Text(white.Values[2]) != "%" || Number(white.Values[3]) is not > 0)
            return false;
        group = white.Values[0].Value;
        return true;
    }

    bool IsStandingCondition(PvfTokenSection condition, PvfTokenSection action, out int? minimum, out int maximum)
    {
        minimum = null;
        maximum = 31;
        if (condition.Values.Length != 0 || action.Values.Length != 0) return false;
        double interval = 0;
        foreach (var predicate in condition.Children)
        {
            var args = predicate.Values;
            if (!predicate.Children.IsEmpty) return false;
            if (predicate.Name == "stat change" && !predicate.IsBlock && args.Length == 4 && Text(args[0]) == "hp" &&
                Text(args[1]) == ">" && Text(args[2]) == "%" && Number(args[3]) == 0)
                continue;
            else if (predicate.Name == "equipment upgrade" && args.Length == 8 &&
                Text(args[0]) == "upgrade" && Text(args[4]) == "amplify" && Text(args[1]) == Text(args[5]) &&
                Text(args[1]) is "=" or ">=" && args[2].Type == 0 && args[6].Type == 0 &&
                Number(args[3]) == 0 && Number(args[7]) == 0 &&
                args[2].Value == args[6].Value && args[2].Value is >= 0 and <= 31)
            {
                minimum = args[2].Value;
                if (Text(args[1]) == "=") maximum = minimum.Value;
            }
            else if (predicate.Name == "module" && predicate.IsBlock &&
                args.Any(token => Text(token) is "[dungeon]" or "[dungeon type]") &&
                args.All(token => Text(token) is "[dungeon]" or "[dungeon type]" or "[dead tower]" or
                    "[tournament dungeon]" or "[war room]" or "[assault]" or "[blood system]"))
                continue;
            else if (predicate.Name == "time" && !predicate.IsBlock && interval == 0 && args.Length == 3 &&
                Number(args[0]) is > 0 and <= 5000 and var period && Number(args[1]) == 1 &&
                Number(args[2]) is { } initial && (initial == 0 || initial == period))
                interval = period;
            else
                return false;
        }
        // 同一效果能按周期续上，或由资源声明为不限时。明确排除攻击、施放、随机、血量阈值等触发。
        return interval > 0 && action.Children.Count(effect => effect.Name == "target") == 1 &&
            action.Children.Count(effect => effect.Name == "equipment duration") == 1 &&
            action.Children.All(effect => !effect.IsBlock && effect.Name switch
        {
            "target" => effect.Values.Length == 2 && Text(effect.Values[0]) == "myself" && Number(effect.Values[1]) == -1,
            "equipment duration" => effect.Values.Length == 1 && Number(effect.Values[0]) is { } duration &&
                (duration == 0 || duration >= interval),
            "stat" or "stat by condition" or "unique stat by condition" or "unique increase damage" or
                "unique increase critical damage" or "add absolute damage buff" => true,
            _ => false
        });
    }

    void Collect(PvfTokenSection row, ImmutableArray<CombatEffectRow>.Builder rows, bool root, bool conditional = false)
    {
        conditional |= row.Name is "stat by condition" or "if" or "then" or "else" or "condition";
        InvalidDataException Invalid() => new("战斗力词条无效: " + row.Name);
        double Amount(int index)
        {
            if (index >= row.Values.Length || Number(row.Values[index]) is not { } value)
                throw Invalid();
            return value;
        }
        switch (row.Name)
        {
            case "pvp":
                var pvp = ImmutableArray.CreateBuilder<CombatEffectRow>();
                CollectRows(row.Children, pvp, false, conditional);
                foreach (var effect in pvp) rows.Add(effect with { ExcludedFromRework = true });
                return;
            case var name when root && RootStats.Contains(name):
                if (row.IsBlock || row.Values.IsEmpty) throw Invalid();
                // 根属性允许资源中的数值向量，但不能越过坏字段寻找后续数值。
                if (row.Values.Any(t => Number(t) is null)) throw Invalid();
                rows.Add(new(name, "+", "", Amount(0), conditional));
                return;
            case "add physical critical hit" or "add magical critical hit" when root:
                if (row.IsBlock || row.Values.Length != 1) throw Invalid();
                rows.Add(new(row.Name[4..], "+", "", Amount(0), conditional) { RevisedOnly = true });
                return;
            case "add physical attack" or "add magical attack" or "add equipment physical attack" or
                "add equipment magical attack" or "add separate attack" when root:
                if (row.IsBlock || row.Values.IsEmpty || row.Values.Any(token => Number(token) is null)) throw Invalid();
                // 原生附加属性别名落入相同面板；数值向量是一项属性，不能按上下界重复累加。
                rows.Add(new(row.Name[4..], "+", "", Amount(0), conditional) { RevisedOnly = true });
                return;
            case "stat":
            case "stat by condition":
            case "unique stat by condition":
                int offset = row.Name == "unique stat by condition" ? 1 : 0;
                if (row.Values.Length <= offset || Text(row.Values[offset]) is not { } stat) throw Invalid();
                if (!StatBlockStats.Contains(stat)) break;
                if (row.Values.Length < offset + 3 || Text(row.Values[offset + 1]) is not ("+" or "%")) throw Invalid();
                rows.Add(new(stat, Text(row.Values[offset + 1])!, "", Amount(offset + 2), conditional)
                {
                    RevisedOnly = offset != 0
                });
                break;
            case "unique increase damage":
            case "unique increase critical damage":
                if (row.Values.Length < 3 || row.Values[0].Type != 0 || Text(row.Values[1]) != "%") throw Invalid();
                rows.Add(new(row.Name, "%", "", Amount(2), conditional));
                break;
            case "add absolute damage buff":
                if (row.Values.Length < 4 || row.Values[0].Type != 0 ||
                    Text(row.Values[1]) is not ("all" or "fire" or "water" or "dark" or "light") ||
                    Text(row.Values[2]) is not ("+" or "%")) throw Invalid();
                double white = Amount(3);
                // 合法的 + 为固定追加伤害，不属于百分比白字乘区；仍验证结构与数值。
                if (Text(row.Values[2]) == "%")
                    rows.Add(new(row.Name, "%", Text(row.Values[1])!, white, conditional)
                        { WhiteSelector = row.Values[0].Value });
                break;
        }
        CollectRows(row.Children, rows, false, conditional);
    }

    // 与 Effective 同为子层优先，但允许同名字段同时出现在条件块内（伤害词条常见）。
    static PvfTokenSection[] CombatEffective(IEnumerable<PvfTokenDocument> chain, string name)
    {
        foreach (var document in chain)
        {
            var rows = document.Sections.Where(row => row.Name == name).ToArray();
            if (rows.Length != 0) return rows;
        }
        return [];
    }

    string? Text(PvfToken token) => token.Type is 6 or 7 ? resolve(token.Value) : null;
    static double? Number(PvfToken token)
    {
        double value = token.Type switch
        {
            0 => token.Value,
            2 => BitConverter.Int32BitsToSingle(token.Value),
            _ => double.NaN
        };
        return double.IsFinite(value) ? value : null;
    }
}
