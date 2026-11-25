using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using System.Collections.Immutable;

namespace DfoServer.Game.Dungeons;

// 活动说明只写明隐藏领主固定1件超界；哈林模拟追加已撤除，不再产生额外模拟史诗。
internal sealed class EpicRoad2019HiddenBossDropPolicy
{
    public const string HiddenRule = "epic-road-2019-hidden-super-v1";
    public const int HiddenBossMonsterId = 407000601;
    public const int HiddenBossMapId = 400000465;
    readonly DungeonItemDropPool hiddenSuper;
    readonly ImmutableHashSet<int> hiddenEpicIds;

    public EpicRoad2019HiddenBossDropPolicy(DungeonItemDropPool hiddenSuper)
    {
        if (hiddenSuper.TotalWeight <= 0 || hiddenSuper.Entries.Any(row => row.Template is not
            { Kind: ItemKind.Equipment, MinimumLevel: 95, Rarity: 4, StackLimit: 1, Expiration.SupportsCreation: true }))
            throw new InvalidDataException("超星河隐藏领主奖励需要完整可新建的95级超界史诗池");
        this.hiddenSuper = hiddenSuper;
        hiddenEpicIds = hiddenSuper.Entries.Select(row => row.Template.Id).ToImmutableHashSet();
    }

    public bool Matches(DungeonEntryPlan entry, DungeonPlannedMonster monster) =>
        Eligible(entry, monster) && IsHiddenBoss(entry, monster);

    // 02_hard 仅1条迷宫指向400000465，该图唯一领主是红腿爱克托。怪物脚本没有装备件数。
    static bool IsHiddenBoss(DungeonEntryPlan entry, DungeonPlannedMonster monster) =>
        entry.DungeonId == 400000098 && monster.MonsterId == HiddenBossMonsterId &&
        monster.SourceMap?.Id == HiddenBossMapId;

    static bool Eligible(DungeonEntryPlan entry, DungeonPlannedMonster monster) =>
        entry.DungeonId is 400000097 or 400000098 && entry.IsOrdinary && !entry.IsPractice &&
        !entry.DisableItemDrops && entry.HellParty is null && !entry.IsInfernoParty && !entry.IsHellLegend && !entry.IsCosmo &&
        monster.CanReportDeath && monster.IsBoss && !monster.IsFriendly && !monster.IsScriptedBoss &&
        !monster.IsDummyMapBoss && monster.SpawnType <= 3 && monster.HellWave is null &&
        monster.SourceMap is { } map && entry.IsTerminalMap(map);

    public DungeonDropGenerationPlan Extend(DungeonDropGenerationPlan plan, DungeonEntryPlan entry, DungeonPlannedMonster monster)
    {
        if (!Matches(entry, monster)) return plan;
        var trials = plan.Trials.Select(trial => trial with { AllowedEpicEquipmentIds = hiddenEpicIds })
            .Append(DungeonDropControlSnapshot.ApplyTrial(new(1, hiddenSuper, 1, 1,
                ProbabilityDenominator: 1, Category: DungeonDropCategory.Equipment, EpicRoad2019ActivityReward: true)
            { AllowedEpicEquipmentIds = hiddenEpicIds }, plan.DropMultipliers));
        return new(plan.ResourceSource + ";" + HiddenRule, trials, plan.ReferenceQuality, plan.Amplification)
        {
            OrdinaryLukeDailySource = plan.OrdinaryLukeDailySource,
            ExcludeLowEquipment = plan.ExcludeLowEquipment,
            ExcludeLowMaterials = plan.ExcludeLowMaterials,
            DropMultipliers = plan.DropMultipliers
        };
    }
}
