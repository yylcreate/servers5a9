using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Characters;

// 官方「我的战斗力值」乘区模型的本服实现（cp-official/v1）。规格与假设见 Docs/模块/官方战斗力.md。
// 战斗力 = 基础属性分 × (1+白字) × (1+黄字) × (1+爆伤) × (1+装备)。
internal readonly record struct CombatPowerBreakdown(int YellowBp, int YellowExtraBp, int CritDamageBp,
    int CritExtraBp, int EquipmentBp, int SkillAttackBp);

internal sealed record CombatPowerRework(
    int EquipmentPoints, int TalismanPoints, int RunePoints, int FinalDamageBp, int ElementalWhiteBp,
    int Physical, int Magical, int Independent, int Strength, int Intelligence, int Element,
    int PhysicalCritBp, int MagicalCritBp, int AvatarPoints,
    int PhysicalRateBp, int MagicalRateBp, int IndependentRateBp, int StrengthRateBp, int IntelligenceRateBp);

internal sealed record CombatPowerSources(Func<int, TalismanDefinition?> Talisman, Func<int, RuneDefinition?> Rune,
    Func<ImmutableArray<CombatEffectRow>> CollectBoxEffects);

internal sealed record CombatPowerResult(ushort CharacterId, long CharacterRevision, long ObservedAt, bool Partial,
    int Total, int BaseScore, int WhiteBp, int YellowBp, int CritDamageBp, int EquipmentBp, int Grade,
    int MainStat, int Attack, int CritRate, int Element, ImmutableArray<string> Notes, CombatPowerBreakdown Breakdown)
{
    public string GradeName => CombatPowerScore.GradeNames[Grade];
    public string Profession { get; init; } = "";
    public CombatPowerRework? Rework { get; init; }
}

internal static class CombatPowerScore
{
    public const string Profile = "cp-official";
    public const string Version = "v1";
    public const string ReworkVersion = "v2";
    // 旧兼容计分保留原门槛；新版按拟合后的分数采用独立门槛。
    public static readonly ImmutableArray<string> GradeNames = ["探索", "开拓", "无畏", "征服", "战绝", "英杰", "武炼", "极尊", "绝世", "斗皇"];
    public static readonly ImmutableArray<int> GradeThresholds = [0, 3500, 9000, 23000, 40000, 65000, 85000, 180000, 280000, 380000];
    // 装备自身分（百分点×100），按 PVF rarity：普通/高级/稀有/神器/史诗/勇者/传说。
    static readonly int[] RarityBp = [0, 50, 100, 150, 250, 150, 200];
    const int UpgradeBp = 10;        // 每级强化/增幅 +0.1%
    const int SetPieceBp = 100;      // 套装每激活件数 +1%
    const double BaseDivisor = 1.5;  // 将样本角色基础属性分校准到公开样例（8764）量级
    static readonly string[] Elements = ["fire", "water", "dark", "light"];

    public static readonly ImmutableArray<int> ReworkGradeThresholds = [0, 3100, 8100, 23000, 52000, 65000, 130000, 1000000, 1800000, 2700000];

    public static int GradeOf(long total, bool reworked = false)
    {
        int grade = 0;
        var thresholds = reworked ? ReworkGradeThresholds : GradeThresholds;
        for (int i = 0; i < thresholds.Length; i++) if (total >= thresholds[i]) grade = i;
        return grade;
    }

    public static CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot, CharacterStats? levelStats,
        Func<int, ItemTemplate> template, Func<int, ImmutableArray<CombatEffectRow>> effects,
        Func<int, byte, ImmutableArray<CombatEffectRow>> enchant, Func<int, int?> set,
        Func<int, ImmutableArray<CombatSetTier>> setTiers, CombatPowerSources? rework = null)
    {
        var notes = ImmutableArray.CreateBuilder<string>();
        bool partial = levelStats is null;
        bool reworked = rework is not null;
        if (levelStats is null) notes.Add("level_stats_unavailable");
        long observed = snapshot.Equipment.ObservedAt;
        var permanent = snapshot.Permanent;
        double strength = ((levelStats?.PhysicalAttack ?? 0) + permanent.Strength) / 10d;
        double intelligence = ((levelStats?.MagicalAttack ?? 0) + permanent.Intelligence) / 10d;
        double physical = 0, magical = 0, separate = 0, physicalCrit = 0, magicalCrit = 0, allElement = 0;
        var element = Elements.ToDictionary(e => e, _ => 0d, StringComparer.Ordinal);
        double equipmentBp = 0, yellowMax = 0, yellowAdd = 0, critMax = 0, critAdd = 0, allAttack = 0;
        double skillAttack = 1;
        int equipmentPoints = 0, talismanPoints = 0, runePoints = 0, avatarPoints = 0;
        double strengthRate = 0, intelligenceRate = 0, physicalRate = 0, magicalRate = 0, separateRate = 0;
        var whiteRows = new List<(string Element, double Value)>();
        var highestElementWhiteGroups = new List<List<(string Element, double Value)>>();
        var conditionalWhiteGroups = new List<List<(string Element, double Value)>>();

        void Apply(ImmutableArray<CombatEffectRow> rows, bool epicBead = false, int upgrade = 0)
        {
            Dictionary<int, List<(string Element, double Value)>>? highestElementWhites = null;
            Dictionary<int, List<(string Element, double Value)>>? conditionalWhites = null;
            // 普通声明逐条叠加；仅同一来源的条件阶梯按同名词条取最高档。
            if (epicBead) rows = rows.Where(row => row.Mode == "%" && row.Value > 0).ToImmutableArray();
            var staticRows = rows.Where(row => row.AppliesToStaticScore(upgrade)).ToArray();
            var effective = reworked
                ? staticRows.Where(row => !row.Conditional || row.Standing || row.HighestElementWhiteGroup is not null ||
                        row.Stat == "add absolute damage buff")
                    .Concat(staticRows.Where(row => row.Conditional && !row.Standing && row.HighestElementWhiteGroup is null &&
                        row.Stat != "add absolute damage buff").GroupBy(row => (row.Stat, row.Mode, row.Element))
                        .Select(group => group.MaxBy(row => row.Value)!))
                : rows.Where(r => !r.Conditional && !r.RevisedOnly).Concat(rows.Where(r => r.Conditional && !r.RevisedOnly)
                    .GroupBy(r => (r.Stat, r.Mode, r.Element)).Select(g => g.MaxBy(r => r.Value)!));
            foreach (var row in effective)
            {
                double value = row.Value;
                var (stat, mode, elem) = (row.Stat, row.Mode, row.Element);
                switch (stat)
                {
                    case "physical attack" when mode == "%" && (epicBead || reworked): strengthRate += value; break;
                    case "magical attack" when mode == "%" && (epicBead || reworked): intelligenceRate += value; break;
                    case "equipment physical attack" when mode == "%" && (epicBead || reworked): physicalRate += value; break;
                    case "equipment magical attack" when mode == "%" && (epicBead || reworked): magicalRate += value; break;
                    case "separate attack" when mode == "%" && (epicBead || reworked): separateRate += value; break;
                    case "physical attack" when mode == "+": strength += value; break;
                    case "magical attack" when mode == "+": intelligence += value; break;
                    case "equipment physical attack" when mode == "+": physical += value; break;
                    case "equipment magical attack" when mode == "+": magical += value; break;
                    case "separate attack" when mode == "+": separate += value; break;
                    case "physical critical hit" when mode == "+": physicalCrit += value; break;
                    case "magical critical hit" when mode == "+": magicalCrit += value; break;
                    case "all elemental attack" when mode == "+": allElement += value; break;
                    case "fire attack" or "water attack" or "dark attack" or "light attack" when mode == "+":
                        element[stat[..stat.IndexOf(' ')]] += value; break;
                    case "unique increase damage": yellowMax = Math.Max(yellowMax, value); break;
                    case "add increase damage": yellowAdd += value; break;
                    case "unique increase critical damage": critMax = Math.Max(critMax, value); break;
                    case "add increase critical damage": critAdd += value; break;
                    case "all attack bonus rate" when mode == "%": allAttack += value; break;
                    case "skill attack bonus rate" when mode == "%": skillAttack *= 1 + value / 100d; break;
                    case "add absolute damage buff":
                        if (reworked && row.HighestElementWhiteGroup is { } group)
                        {
                            highestElementWhites ??= [];
                            if (!highestElementWhites.TryGetValue(group, out var choices))
                                highestElementWhites.Add(group, choices = []);
                            choices.Add((elem, value));
                        }
                        else if (reworked && row.Conditional && !row.Standing)
                        {
                            conditionalWhites ??= [];
                            if (!conditionalWhites.TryGetValue(row.WhiteSelector, out var choices))
                                conditionalWhites.Add(row.WhiteSelector, choices = []);
                            choices.Add((elem, value));
                        }
                        else whiteRows.Add((elem, value));
                        break;
                }
            }
            if (highestElementWhites is not null)
                highestElementWhiteGroups.AddRange(highestElementWhites.Values);
            if (conditionalWhites is not null)
                conditionalWhiteGroups.AddRange(conditionalWhites.Values);
        }

        var setPieces = new Dictionary<int, int>();
        var beadSlots = new Dictionary<int, HashSet<byte>>();
        var talismans = new Dictionary<int, TalismanSocketColors>();
        var talismanSkills = new HashSet<int>();
        foreach (var item in snapshot.Worn.Where(i => i.Position.List == InventoryListType.Equipment).OrderBy(i => i.Position.Index))
        {
            var core = item.Core;
            if (item.IsExpired(observed)) continue;
            if (core.Kind is not (ItemKind.Equipment or ItemKind.Creature or ItemKind.CreatureEquipment) &&
                (!reworked || core.Kind is not (ItemKind.Avatar or ItemKind.GuildMedal or ItemKind.Talisman)))
                continue;
            // 33 是宠物幻化，真实属性来自 26 的宠物实例。
            if (reworked && core.Kind == ItemKind.Creature && item.Position.Index == 33) continue;
            string source = $"equipment:{item.Position.Index}/item:{core.ItemId}";
            try
            {
                var t = template(core.ItemId);
                if (rework is not null)
                {
                    if (!MatchesWornSlot(t, core.Kind, item.Position.Index))
                        throw new InvalidDataException("战斗力穿戴槽位不符");
                    if (core.Kind == ItemKind.Talisman)
                    {
                        var definition = rework.Talisman(core.ItemId);
                        if (definition?.AllowsUse(snapshot.Level, snapshot.Job, snapshot.GrowType) != true ||
                            definition.SkillIndex is not { } skill || !talismanSkills.Add(skill))
                            throw new InvalidDataException("战斗力护石装配不符");
                        var colors = TalismanSocketColors.Read(core);
                        colors.Validate();
                        talismans.Add(item.Position.Index, colors);
                        talismanPoints += EquipmentPoints(t);
                        continue;
                    }
                    if (core.Kind == ItemKind.Avatar)
                    {
                        int points = EquipmentPoints(t);
                        avatarPoints += points;
                        equipmentPoints += points;
                    }
                    else if (core.Kind is ItemKind.Equipment or ItemKind.GuildMedal)
                        equipmentPoints += EquipmentPoints(t);
                    if (core.Kind == ItemKind.Avatar && set(core.ItemId) is { } avatarSet)
                        setPieces[avatarSet] = setPieces.GetValueOrDefault(avatarSet) + 1;
                }
                if (core.Kind == ItemKind.Equipment)
                {
                    equipmentBp += (t.Rarity is >= 0 and < 7 ? RarityBp[t.Rarity] : 0) + UpgradeBp * core.Upgrade;
                    switch (reworked ? core.AmplifyType : core.AmplifyType & 0x0f)
                    {
                        case 3 when core.AmplifyValue > 0: strength += core.AmplifyValue; break;
                        case 4 when core.AmplifyValue > 0: intelligence += core.AmplifyValue; break;
                    }
                    if (set(core.ItemId) is { } s)
                        setPieces[s] = setPieces.GetValueOrDefault(s) + 1;
                }
                Apply(effects(core.ItemId), upgrade: core.Upgrade);
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            {
                partial = true;
                notes.Add(source + "/unavailable");
                if (reworked) continue;
            }
            bool isEpicBead = EpicBeadCombatSources.ByCard.TryGetValue(core.EnchantCardId, out var bead);
            ImmutableArray<CombatEffectRow> cardRows = [];
            if (core.EnchantCardId > 0)
            {
                try
                {
                    cardRows = enchant(core.EnchantCardId, core.EnchantUpgrade);
                    // 新版先归集原生附魔表实际进入常驻面板的属性；宝珠借用的相同词条不再补第二份。
                    if (!isEpicBead || reworked) Apply(cardRows, upgrade: core.Upgrade);
                }
                catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
                { partial = true; notes.Add(source + "/enchant_unavailable"); }
            }
            if (!isEpicBead || core.Kind != ItemKind.Equipment || item.Position.Index != bead.Slot)
                continue;
            try
            {
                var borrowed = effects(bead.EquipmentId);
                if (reworked)
                {
                    var cardStats = cardRows.Where(row => row.AppliesToStaticScore(core.Upgrade))
                        .Select(row => (row.Stat, row.Mode, row.Element, row.Value)).ToHashSet();
                    Apply([.. borrowed.Where(row => !cardStats.Contains((row.Stat, row.Mode, row.Element, row.Value)))],
                        epicBead: true, upgrade: core.Upgrade);
                }
                else
                {
                    var sourceStats = borrowed.Select(row => (row.Stat, row.Mode, row.Element, row.Value)).ToHashSet();
                    Apply([.. borrowed, .. cardRows.Where(row => !sourceStats.Contains((row.Stat, row.Mode, row.Element, row.Value)))],
                        epicBead: true, upgrade: core.Upgrade);
                }
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            { partial = true; notes.Add(source + "/epic_bead_unavailable"); }
            if (bead.SetId != 0)
            {
                if (!beadSlots.TryGetValue(bead.SetId, out var slots))
                    beadSlots.Add(bead.SetId, slots = []);
                slots.Add(bead.Slot);
            }
        }
        foreach (var (id, count) in setPieces.OrderBy(p => p.Key))
        {
            try
            {
                foreach (var tier in setTiers(id).Where(t => t.Threshold <= count))
                {
                    equipmentBp += (double)SetPieceBp * tier.Threshold;
                    Apply(tier.Rows);
                }
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            { partial = true; notes.Add($"set:{id}/unavailable"); }
        }

        foreach (var (id, slots) in beadSlots.OrderBy(pair => pair.Key))
        {
            int required = EpicBeadCombatSources.RequiredPieces[id];
            int equipped = setPieces.GetValueOrDefault(id);
            if (slots.Count != required || equipped >= required) continue;
            try
            {
                foreach (var tier in setTiers(id).Where(tier => tier.Threshold > equipped && tier.Threshold <= required))
                    // 完整套装沿用原生条件词条，包括触发后的面板与属强；不套用单件借用的百分比筛选。
                    Apply(tier.Rows, epicBead: !reworked);
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            { partial = true; notes.Add($"epic_bead_set:{id}/unavailable"); }
        }

        if (rework is not null)
        {
            foreach (var item in snapshot.Worn.Where(i => i.Position.List == InventoryListType.Talisman &&
                i.Position.Index is >= 210 and <= 215 && !i.IsExpired(observed)))
            {
                int index = item.Position.Index - 210;
                // 对应护石缺席或过期时，槽中的符文没有生效。
                if (!talismans.TryGetValue(34 + index / 3, out var colors)) continue;
                try
                {
                    var definition = rework.Rune(item.Core.ItemId);
                    if (item.Core.Kind != ItemKind.Rune || item.Core.Count != 1 ||
                        definition?.AllowsUse(snapshot.Level, snapshot.Job, snapshot.GrowType) != true ||
                        definition.SocketColor != colors[index % 3])
                        throw new InvalidDataException("战斗力符文装配不符");
                    runePoints += 300 + 100 * definition.Grade;
                }
                catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
                {
                    partial = true;
                    notes.Add($"rune:{item.Position.Index}/unavailable");
                }
            }
            try { Apply(rework.CollectBoxEffects()); }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException or OverflowException)
            {
                partial = true;
                notes.Add("collect_box/unavailable");
            }
        }

        double main = Math.Max(strength * (1 + strengthRate / 100), intelligence * (1 + intelligenceRate / 100));
        double attack = Math.Max(Math.Max(physical * (1 + physicalRate / 100), magical * (1 + magicalRate / 100)),
            separate * (1 + separateRate / 100));
        double crit = Math.Clamp(3 + Math.Max(physicalCrit, magicalCrit), 0, 100);
        double highestElement = Elements.Max(e => element[e]);
        double bestElement = allElement + highestElement;
        foreach (var choices in highestElementWhiteGroups)
        {
            // 同值保留PVF声明顺序，每个来源/选择器只贡献一个分支；其他普通白字独立累加。
            foreach (var candidate in choices)
                if (element.GetValueOrDefault(candidate.Element) == highestElement)
                {
                    whiteRows.Add(candidate);
                    break;
                }
        }
        double ElementFactor(double strengthValue) => 1.05 + 0.0045 * strengthValue;
        double WhiteFactor(string elem) => elem == "all" ? 1 : reworked
            ? Math.Max(0, 1 + (elem == "highest" ? bestElement : allElement + element.GetValueOrDefault(elem)) / 220)
            : ElementFactor(allElement + element.GetValueOrDefault(elem));
        foreach (var choices in conditionalWhiteGroups)
            whiteRows.Add(choices.MaxBy(row => row.Value * WhiteFactor(row.Element)));
        double white = 0, elementalWhite = 0;
        foreach (var (elem, value) in whiteRows)
        {
            if (elem == "all")
                white += value;
            else
                elementalWhite += value * WhiteFactor(elem);
        }
        white += elementalWhite;
        double yellow = yellowMax + yellowAdd;
        double critDamage = critMax + critAdd;
        double equipmentWithoutSkill = equipmentBp / 100d + allAttack;
        double equipment = ((1 + equipmentWithoutSkill / 100d) * skillAttack - 1) * 100;

        double baseScore = (attack + 1) * (1 + main / 250d) * ElementFactor(bestElement) * (1 + 0.5 * crit / 100d) / BaseDivisor;
        double total = baseScore * (1 + white / 100) * (1 + yellow / 100) * (1 + critDamage / 100) * (1 + equipment / 100);
        CombatPowerRework? details = null;
        if (reworked)
        {
            double effectiveStrength = Math.Max(0, strength * (1 + strengthRate / 100));
            double effectiveIntelligence = Math.Max(0, intelligence * (1 + intelligenceRate / 100));
            double effectivePhysical = physical * (1 + physicalRate / 100) * (1 + effectiveStrength / 250);
            double effectiveMagical = magical * (1 + magicalRate / 100) * (1 + effectiveIntelligence / 250);
            double effectiveIndependent = separate * (1 + separateRate / 100);
            double physicalCritRate = Math.Clamp(3 + physicalCrit, 0, 100);
            double magicalCritRate = Math.Clamp(3 + magicalCrit, 0, 100);
            double expectedAttack = ExpectedAttack(snapshot.Job, snapshot.GrowType, effectivePhysical,
                effectiveMagical, effectiveIndependent, effectiveStrength, effectiveIntelligence, physicalCritRate, magicalCritRate);
            baseScore = Math.Max(0, expectedAttack) * Math.Max(0, 1 + bestElement / 300) * 0.15386;
            double damageScore = (baseScore + equipmentPoints) * (1 + white / 100) * (1 + yellow / 100) *
                (1 + critDamage / 100) * Math.Max(0, 1 + allAttack / 100) * Math.Max(0, skillAttack);
            equipmentWithoutSkill = baseScore > 0 ? equipmentPoints / baseScore * 100 : 0;
            equipment = equipmentWithoutSkill;
            total = damageScore + talismanPoints + runePoints;
            details = new(equipmentPoints, talismanPoints, runePoints, Clamp(allAttack * 100), Clamp(elementalWhite * 100),
                Clamp(effectivePhysical), Clamp(effectiveMagical), Clamp(effectiveIndependent), Clamp(effectiveStrength),
                Clamp(effectiveIntelligence), Clamp(bestElement), Clamp(physicalCritRate * 100), Clamp(magicalCritRate * 100), avatarPoints,
                Clamp(physicalRate * 100), Clamp(magicalRate * 100), Clamp(separateRate * 100),
                Clamp(strengthRate * 100), Clamp(intelligenceRate * 100));
        }
        static int Clamp(double value) => double.IsNaN(value) ? 0 :
            (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, int.MaxValue);
        int totalValue = Clamp(total);
        return new(snapshot.Equipment.CharacterId, snapshot.Equipment.CharacterRevision, observed, partial, totalValue,
            Clamp(baseScore), Clamp(white * 100), Clamp(yellow * 100), Clamp(critDamage * 100), Clamp(equipment * 100),
            GradeOf(totalValue, reworked), Clamp(main), Clamp(attack), Clamp(crit), Clamp(bestElement), notes.ToImmutable(),
            new(Clamp(yellowMax * 100), Clamp(yellowAdd * 100), Clamp(critMax * 100), Clamp(critAdd * 100),
                Clamp(equipmentWithoutSkill * 100), Clamp((skillAttack - 1) * 10000))) { Rework = details };
    }

    internal static int EquipmentPoints(ItemTemplate template) => Math.Clamp((int)template.MinimumLevel, 0, 200) * 20 +
        Math.Clamp(template.Grade, 0, 200) * 5 + Math.Clamp(template.Rarity, 0, 10) * 100;

    static bool MatchesWornSlot(ItemTemplate template, ItemKind kind, short slot)
    {
        if (template.Kind != kind || template.IsInternalAvatarDisplayTemplate) return false;
        return kind switch
        {
            ItemKind.Avatar => slot is >= 0 and <= 11 && (slot == template.EquipmentSlot ||
                slot == 11 && template.EquipmentSlot == 9),
            ItemKind.Equipment => (EquipmentInvestmentScore.Slots.Contains(slot) || slot is 13 or 24 or 30) &&
                (slot == template.EquipmentSlot || slot == 24 && template.EquipmentSlot == 12),
            ItemKind.Creature => slot == 26 && template.EquipmentSlot == 26,
            ItemKind.CreatureEquipment => slot is >= 27 and <= 29 && slot == template.EquipmentSlot,
            ItemKind.GuildMedal => slot == 32 && template.EquipmentSlot == 32,
            ItemKind.Talisman => slot is 34 or 35 && template.EquipmentSlot == 34,
            _ => false
        };
    }

    // 当前95职业分支使用首转编码。转职未定与百分比职业选取物魔期望攻击的高值。
    internal static double ExpectedAttack(byte job, byte growType, double physical, double magical,
        double independent, double strength, double intelligence, double physicalCrit, double magicalCrit)
    {
        double Physical(double attack) => attack * (1 + physicalCrit / 200);
        double Magical(double attack) => attack * (1 + magicalCrit / 200);
        return (job, growType & 0xf) switch
        {
            // 狂战士、女柔道、龙骑士。
            (0, 3) or (1, 4) or (12, 4) => Physical(independent * (1 + strength / 250)),
            // 阿修罗、魔道、小魔女、男女圣骑、女弹药、次元、缔造、混沌魔灵。
            (0, 4) or (3, 4 or 5) or (4, 1) or (5, 4) or (8, 5) or (10, _) or (12, 2) or (14, 1) =>
                Magical(independent * (1 + intelligence / 250)),
            _ => Math.Max(Physical(physical), Magical(magical))
        };
    }
}
