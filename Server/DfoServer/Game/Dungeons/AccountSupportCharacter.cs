using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Settings;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

// 角色仍属于原账号；本局只消费不可变来源，不创建登录Session或把战斗结果保存回角色。
internal sealed record AccountSupportCharacter(Character Character, SupportCompanionKind AiKind,
    ImmutableArray<LearnedSkill> QuickSlots)
{
    public CharacterStats? Attributes { get; init; }
    public int AdventureLevel { get; init; }
    public string AdventureName { get; init; } = "";
    public DateTimeOffset CapturedAt { get; init; }
    public bool PremiumPcRoom { get; init; }
    public ushort ReturningAdventurerType { get; init; }
    public int TemplateId=>DfoServer.GameWorld.Dungeons.SupportCompanionResources.AccountTemplate(DungeonCompanion.BaseId(AiKind));
    public ImmutableArray<ushort> AutomaticSkills { get; init; }=[];
    public ImmutableArray<DfoServer.GameWorld.Items.CollectBoxEntry> CollectBoxes { get; init; }=[];
    public ImmutableArray<int> GrowthEquipment { get; init; }=[];
    public ImmutableArray<DfoServer.Game.Guild.GuildBenefit> GuildBenefits { get; init; }=[];

    public static ImmutableArray<int> GrowthEquipmentFor(Character character, PremiumContractCatalog? contracts, long now)
    {
        if (character.Inventory.AccountWallet.ContractExpiry(84) <= now) return [];
        if (contracts is null || contracts.GrowthEquipment.IsDefaultOrEmpty)
            throw new InvalidDataException("小号有效成长契约缺少已装配的原生附加装备目录");
        return contracts.GrowthEquipment;
    }
    public static SupportCompanionKind? AiFor(byte job, byte growType) => (job, growType & 15) switch
    {
        (4, 1) => SupportCompanionKind.WangFugui,
        (1, 1) => SupportCompanionKind.Guangbing,
        (14, 1) => SupportCompanionKind.FemaleCrusader,
        (3, 5) => SupportCompanionKind.Enchantress,
        (7, 1) => SupportCompanionKind.NenEmperor,
        _ => null
    };

    public static AccountSupportCharacter? Capture(Character source,
        Func<byte, ushort, SkillLearningDefinition> skillDefinition)
    {
        if (source.IsPvpPrivate || AiFor(source.Job, source.GrowType) is not { } kind) return null;
        var initialized = SkillLearning.Initialize(source, skillDefinition);
        if (!initialized.Success) return null;
        var learning = initialized.State!;
        learning.Validate();
        source.Inventory.Validate();
        source.SkillSwitchInventory.Validate();
        // 完整实例、UID和换装来源直接沿用角色快照；不转为APC模板，不做PVP归一。
        var character = source with
        {
            Learning = learning with { Trees = Array.AsReadOnly(learning.Trees.Select(tree => tree.Freeze()).ToArray()) },
            Skills = source.Skills.ToArray(),
            CompletedQuests = source.CompletedQuests.ToArray(),
            AccountCompletedQuests = source.AccountCompletedQuests.ToArray(),
            ActiveMainQuests = source.ActiveMainQuests.ToArray()
        };
        var active = character.Learning.Trees.Single(tree => tree.Context == character.Learning.ActiveContext);
        // 只认当前可见的十二格；198..203兼容存档和138..149特殊映射不能开放隐藏输出技能。
        return new(character, kind, [.. active.Skills.Where(skill => skill.Slot < 12).OrderBy(skill => skill.Slot)]);
    }

    public bool AllowsOutput(ushort skillId) => QuickSlots.Any(skill => skill.Id == skillId);
}
