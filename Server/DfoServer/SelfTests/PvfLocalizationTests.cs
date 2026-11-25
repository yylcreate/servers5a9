using DfoServer.GameWorld.Characters;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Creatures;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Quests;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class PvfLocalizationTests
{
    public static void RunCore()
    {
        int before = Count;
        string[] symbols = ["[name]", "<11::quest_name>", "[level]", "[type]", "[meet npc]", "[int data]", "[npc index]"];
        string Resolve(int value) => symbols[value];
        string ResolveText(PvfToken token) => token.Type == 8 ? "任务名称" : Resolve(token.Value);
        PvfToken[] tokens = [new(3, 0), new(8, 1), new(3, 2), new(0, 1), new(0, 95),
            new(3, 3), new(6, 4), new(3, 5), new(0, 1), new(3, 6), new(0, 1)];
        var quest = QuestDefinitionReader.Read(1, "fixture.qst", tokens, Resolve, ResolveText);
        That(quest.Definition!.Values("name") is [{ Type: 8, Value: 1, Text: "任务名称" }] && quest.Condition == "[meet npc]" &&
            quest.Definition.Diagnostics.IsEmpty, "任务目录解析显示文本但保留类型8及符号，不改变条件字符串与规则");
        var literal = tokens.ToArray(); literal[1] = new(6, 1);
        That(QuestDefinitionReader.Read(1, "fixture.qst", literal, Resolve, ResolveText).Definition!.Values("name") is
            [{ Type: 6, Value: 1, Text: "<11::quest_name>" }], "任务普通字面引用不展开");
        That(QuestDefinitionReader.Read(1, "fixture.qst", tokens, Resolve).Definition!.Values("name")[0].Text == "<11::quest_name>",
            "离线未装配STR的任务解析器保留引用，不静默丢弃");
        That(CreatureFile.Parse(tokens[..2], Resolve, ResolveText).Name == "任务名称" &&
            CreatureFile.Parse(literal[..2], Resolve, ResolveText).Name == "<11::quest_name>", "宠物原始名称入口按token类型读取");
        foreach (byte type in new byte[] { 6, 8 })
        {
            QuestRewardToken Text(string value) => new(type, 1, value);
            var definition = quest.Definition with { Fields = [
                new("mail time", [new(0, 1, null)], []), new("mail title", [Text("任务奖励")], []), new("mail contents", [Text("正文")], [])] };
            That(QuestMailPlan.Read(quest with { Definition = definition }).Title == "任务奖励", "任务邮件允许普通及STR标题正文");
            definition = quest.Definition with { Fields = [new("question info", [Text("问题"), Text("说明"), Text("回答")], [])] };
            That(QuestQuestionProgress.TryCount(quest with { Condition = "[question]", SubType = -1, IntData = [1], Definition = definition }, out int count) && count == 1,
                "问答按实际字符串计数，不因STR引用拒绝");
            var notice = new QuestField("quest clear noti", [], [new("image info", [new(6, 0, "image.img"), new(0, 0, null)], []),
                new("noti message", [Text("完成提示")], [])]);
            That(QuestCoverage.IsClearNotification(notice), "完成提示支持STR文本，图像路径仍为字面字符串");
            definition = quest.Definition with { Fields = [new("go guide", [new(0, 1, null), new(0, 2, null), new(0, 3, null),
                new(0, -1, null), Text("前往NPC")], [])] };
            That(QuestClientSceneProgress.Cinematic(quest with { Condition = "[look cinematic]", SubType = -1, IntData = [1],
                CinematicPath = "fixture.cin", Definition = definition }, out byte town, out byte area) && town == 1 && area == 2,
                "剧情文字本地化不改变城镇引导入口");
        }
        Console.WriteLine($"PASS {Count - before} PVF localized catalog core assertions");
    }

    public static void RunResources(PvfArchive archive)
    {
        int before = Count, literalNames = 0, referenceNames = 0;
        var equipment = PvfScript.List(archive.ReadText("equipment/equipment.lst"));
        var stackable = PvfScript.List(archive.ReadText("stackable/stackable.lst"));
        var items = new ItemCatalog(archive, equipment, stackable, 100);
        foreach (int id in new[] { 101550507, 10400, 63000 })
        {
            string path = "equipment/" + equipment[id];
            CheckName(path, items.Get(id).Name, id == 101550507 ? "羽林将军的黑色头饰" : null);
        }
        foreach (int id in new[] { 1, 2600018 })
            CheckName("stackable/" + stackable[id], items.Get(id).Name, id == 1 ? "复活币" : null);
        var npcs = PvfScript.List(archive.ReadText("npc/npc.lst"));
        foreach (var (id, name) in new[] { (1, "林纳斯"), (2, "赛丽亚·克鲁敏") })
        {
            string path = "npc/" + npcs[id];
            CheckName(path, DisplayName(path), name);
        }
        var creatures = new CreatureCatalog(archive, equipment, stackable);
        CheckName("creature/faras/faras.cre", creatures.Get(63000)!.Name, "佛拉斯");
        var quests = QuestCatalog.Load(archive);
        foreach (var (id, name) in new[] { (62, "亡者峡谷"), (63, "希莫娜的预言"), (5650, "不祥的建筑物") })
        {
            var quest = quests.Get(id);
            CheckName(quest.Path, quest.Definition!.Values("name").Single().Text!, name);
            That(quest.MinimumLevel >= 0 && quest.Condition.Length > 0, "读取任务名称不破坏资格/推进规则");
        }
        var learning = SkillLearningCatalog.Load(archive, 0);
        var windmill = learning.Get(2, 3);
        That(windmill.Type == SkillType.Active && windmill.SkillId == 3, "技能目录规则仍按原始token解析");
        CheckName(windmill.Path, DisplayName(windmill.Path), "回旋踢");
        That(literalNames + referenceNames == 12, "所有代表名称都实际检查，未跳过旧字面量或新引用");
        Console.WriteLine($"PASS {Count - before} PVF localized catalog resource assertions; literal_names={literalNames}; reference_names={referenceNames}; " +
            $"quest_count={quests.All.Count}; str_cache_bytes={archive.CachedStringTableBytes}; diagnostic_samples={archive.LocalizationDiagnostics.Count}");

        string DisplayName(string path) => new PvfDocument(archive.ReadText(path)).Section("name").Trim('`', ' ', '\r', '\n');

        void CheckName(string path, string actual, string? golden)
        {
            byte[] raw = archive.ReadRaw(path);
            var tokens = archive.ReadTokens(path);
            var name = new PvfTokenDocument(tokens, archive.ResolveString).Sections.First(field => field.Name == "name").Values;
            That(name is [{ Type: 6 or 8 }], "资源名称是已支持的单一文字类型：" + path);
            var token = name[0];
            string expected;
            if (token.Type == 6) { literalNames++; expected = archive.ResolveString(token.Value); }
            else
            {
                referenceNames++;
                var lookup = archive.ResolveLocalizedString(token.Value);
                That(lookup.Resolved, "类型8名称确实命中装配表而非引用兜底：" + path);
                expected = lookup.Value!;
            }
            That(actual == expected && (golden is null || actual == golden) && DisplayName(path) == actual,
                "实际Catalog、ReadText与资源名称一致：" + path);
            That(archive.ReadRaw(path).SequenceEqual(raw) && archive.ReadTokens(path).SequenceEqual(tokens),
                "Catalog查询后原始资源和token不变：" + path);
        }
    }
}
