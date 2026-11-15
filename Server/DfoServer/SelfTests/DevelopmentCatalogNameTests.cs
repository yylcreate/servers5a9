using DfoServer.Development;
using DfoServer.GameWorld.Quests;
using DfoServer.Testing;

namespace DfoServer;

internal static class DevelopmentCatalogNameTests
{
    public static void RunCore()
    {
        StoryQuest Quest(int id, string? name, int[]? prerequisite = null) =>
            new(id, "missing/" + id, "", 0, [], 0, 0, 1, 95, prerequisite ?? [], null, null, null, [], null, null, [])
            {
                Definition = name is null ? new([]) : new([new("name", [new(5, 0, name)], [])])
            };
        var definitions = new Dictionary<int, StoryQuest>
        {
            [1] = Quest(1, "转职 - 剑魂"), [2] = Quest(2, "觉醒 - 剑圣", [1]),
            [3] = Quest(3, "觉醒 - 剑神", [2]), [4] = Quest(4, null), [5] = Quest(5, "转职 - 鬼泣")
        };
        var catalog = new DevelopmentCatalog(null!, null!, new QuestCatalog(definitions));
        var names = catalog.QuestNames;
        TestCheck.That(names.Count == 4 && names[1] == "转职 - 剑魂" && !names.ContainsKey(4) &&
            catalog.QuestName(4) == "任务 4" && catalog.QuestName(999) == "任务 999",
            "任务名称直接使用游戏声明，缺名和未知ID保留回退，不读取不存在的脚本");
        TestCheck.That(DevelopmentGm.GrowthQuestIds(catalog.Quests.All, names, 0, 0x11, "剑魂", ["剑圣", "剑神"])
            .SequenceEqual([1, 2]), "转职补任务不等待展示索引，保留本分支当前觉醒和前置范围");
        TestCheck.That(!typeof(DevelopmentCatalog).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Any(field => typeof(Task).IsAssignableFrom(field.FieldType)), "管理资源引用不持有后台索引任务");
        Console.WriteLine("PASS DevelopmentCatalogNameTests");
    }
}
