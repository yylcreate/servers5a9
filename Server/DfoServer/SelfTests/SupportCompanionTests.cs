using DfoServer.Development;
using DfoServer.Game.Accounts;
using DfoServer.Game.Settings;
using DfoServer.GameWorld.Dungeons;
using PvfLib;
using System.Text.Json;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class SupportCompanionTests
{
    public static void Run(PvfArchive archive)
    {
        int before = Count;
        var catalog = SupportCompanionCatalog.Load(archive);
        var settings = new GameDebugSettings { SupportProfiles = catalog };
        string Answer(string command) => DevelopmentGm.Answer(command, "support-test", null!, new AccountOwners(), _ => null,
            debugSettings: settings);
        string reply = Answer("support-profile wangfugui,guangbing,nen-emperor huge entry graduate");
        That(reply.StartsWith("OK ", StringComparison.Ordinal) && settings.SupportCompanions == 19,
            "真实GM请求原子选择一奶、光兵及念皇，继续兼容三键档次");
        using var state = JsonDocument.Parse(reply[3..]);
        var root = state.RootElement;
        That(root.GetProperty("supportSynergies").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["guangbing", "nen-emperor"]) &&
            root.GetProperty("supportCompanions").GetArrayLength() == 3 && root.GetProperty("summonNenEmperor").GetBoolean(),
            "回读真实三人选择及两名战斗支援，旧字段继续可用");
        var choice = root.GetProperty("choices").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "nen-emperor");
        That(choice.GetProperty("displayName").GetString() == "高调的木木" && choice.GetProperty("group").GetString() == "synergy" &&
            choice.GetProperty("available").GetBoolean() && choice.GetProperty("tiers").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["entry"]),
            "新增界面能力由实际PVF决定，念皇只有固定输出档");
        var selected = settings.SupportConfiguration;
        foreach (string invalid in new[] { "nen-emperor,nen-emperor", "wangfugui,enchantress,nen-emperor", "unknown" })
            That(Answer("support-profile " + invalid + " huge entry graduate").StartsWith("ERR ", StringComparison.Ordinal) &&
                settings.SupportConfiguration == selected, "非法名单不发布半套配置：" + invalid);
        var missing = new GameDebugSettings();
        That(DevelopmentGm.Answer("support-profile nen-emperor entry entry entry", "support-test", null!, new AccountOwners(), _ => null,
            debugSettings: missing).StartsWith("ERR ", StringComparison.Ordinal) && missing.SupportCompanions == 0,
            "缺少真实资源的念皇请求拒绝并保持关闭");
        var profiles = catalog.Profiles.Where(x => x.BaseId == 36900).ToArray();
        That(profiles.Length == 25 && profiles.All(x => x.Tier == "entry" && x.Level == 95) &&
            profiles.Select(x => x.TemplateId).Order().SequenceEqual(Enumerable.Range(36901, 25)),
            "念皇随机池由25个真实95级男职业变体组成，无占位或跨档模板");
        var equipmentIndex = PvfItemIndex.Equipment(archive.ReadTokens("equipment/equipment.lst"), archive.ResolveString,
            path => archive.FindFile(path)?.DataType == 1);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            var tokens = archive.ReadTokens(profile.Path);
            var info = PvfAiCharacterScript.MinimumInfo(tokens, archive.ResolveString);
            That(info[1].Value == 7 && info[2].Value == 1 && info[3].Value == 2 && info[5].Value == 95,
                "念皇保留真实男气功二觉身份及95级");
            var document = new PvfTokenDocument(tokens, archive.ResolveString);
            That(document.Diagnostics.IsEmpty, "新念皇AIC由正式Parser完整解析");
            var learned = document.Sections.Single(x => x.Name == "skill").Values;
            var skillIds = Enumerable.Range(0, learned.Length / 2).Select(i => learned[2 * i].Value).ToHashSet();
            That(new[] { 36,40,79,241,242,114,243,67,239,240,120,117,90,16,15,112,111 }.All(skillIds.Contains),
                "自身增益、能量被动、中大技能及一二觉全部学习");
            var equipment = document.Sections.Single(x => x.Name == "equipment").Values;
            That(equipment.Length == 60 && equipment.All(x => x.Type == 0), "完整十二件战斗装备和八件装扮使用真实装备三元组");
            var avatar = new List<int>();
            var slots = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < equipment.Length; i += 3)
            {
                string path = equipmentIndex[equipment[i].Value];
                if (!path.Contains("/at_avatar/", StringComparison.Ordinal)) continue;
                var item = new PvfTokenDocument(archive.ReadTokens(path), archive.ResolveString);
                That(item.Diagnostics.IsEmpty && item.Sections.Single(x => x.Name == "grade").Values.Single().Value == 3 &&
                    item.Sections.Single(x => x.Name == "usable job").Values.Any(x => archive.ResolveString(x.Value) == "[at fighter]"),
                    "随机装扮每件均是实际男格斗稀有装备");
                That(slots.Add(path.Split('/')[4]), "每套随机装扮的八个部位互不重复");
                avatar.Add(equipment[i].Value);
            }
            That(avatar.Count == 8 && seen.Add(string.Join(',', avatar)), "每次随机是唯一完整八件套，禁止混搭或重复占池");
        }
        Console.WriteLine($"PASS {Count - before} 念皇真实资源与GM选择断言");
    }
}
