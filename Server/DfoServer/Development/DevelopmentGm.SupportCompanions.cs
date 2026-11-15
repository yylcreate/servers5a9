using DfoServer.Game.Settings;
using DfoServer.Game.Dungeons;

namespace DfoServer.Development;

internal static partial class DevelopmentGm
{
    static object SupportCompanionState(GameDebugSettings settings)
    {
        // 名单与兼容档次字段从同一原子快照派生，避免并发保存时混用配置。
        var snapshot = settings.SupportConfiguration;
        int mask = snapshot.SelectionMask;
        var choices = new[]
        {
            (SupportCompanionKind.WangFugui, "王富贵", "auxiliary"),
            (SupportCompanionKind.FemaleCrusader, "女圣骑士", "auxiliary"),
            (SupportCompanionKind.Enchantress, "小魔女", "auxiliary"),
            (SupportCompanionKind.Guangbing, "光兵", "synergy"),
            (SupportCompanionKind.NenEmperor, "高调的木木", "synergy")
        }.Select(choice =>
        {
            var tiers = new[] { "entry", "graduate", "huge" }.Where(tier =>
                settings.SupportProfiles.HasProfile(DungeonCompanion.BaseId(choice.Item1), tier)).ToArray();
            return new { name = GameDebugSettings.SupportCompanionName(choice.Item1), displayName = choice.Item2,
                group = choice.Item3, tiers, available = tiers.Length != 0 };
        }).ToArray();
        return new
        {
            supportCompanion = GameDebugSettings.SupportCompanionName(GameDebugSettings.LegacySupportCompanion(mask)),
            supportCompanions = GameDebugSettings.SupportCompanionNames(mask),
            supportedCompanions = choices.Select(choice => choice.name).ToArray(),
            unavailableCompanions = choices.Where(choice => !choice.available).Select(choice => choice.name).ToArray(),
            choices,
            supportCompanionTiers = new Dictionary<string, string>
            {
                ["wangfugui"] = snapshot.WangFuguiTier,
                ["female-crusader"] = snapshot.FemaleCrusaderTier,
                ["enchantress"] = snapshot.EnchantressTier
            },
            supportAuxiliary = GameDebugSettings.SupportCompanionName(GameDebugSettings.LegacySupportCompanion(mask & 13)),
            supportSynergies = GameDebugSettings.SupportCompanionNames(mask & 18),
            supportAuxiliaryLimit = 1,
            supportSynergyLimit = 2,
            summonWangFugui = GameDebugSettings.HasCompanion(mask, SupportCompanionKind.WangFugui),
            summonGuangbing = GameDebugSettings.HasCompanion(mask, SupportCompanionKind.Guangbing),
            summonFemaleCrusader = GameDebugSettings.HasCompanion(mask, SupportCompanionKind.FemaleCrusader),
            summonEnchantress = GameDebugSettings.HasCompanion(mask, SupportCompanionKind.Enchantress),
            summonNenEmperor = GameDebugSettings.HasCompanion(mask, SupportCompanionKind.NenEmperor),
            profiles = settings.SupportProfiles.Profiles.Select(profile => new
            {
                companion = DungeonCompanion.NameForBaseId(profile.BaseId), tier = profile.Tier,
                templateId = profile.TemplateId, setName = profile.SetName, path = profile.Path, level = profile.Level
            }).ToArray()
        };
    }
}
