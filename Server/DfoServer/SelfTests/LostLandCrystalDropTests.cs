using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class LostLandCrystalDropTests
{
    public static void RunCore(DungeonDropRuleCatalog rules)
    {
        int before = Count;
        ItemTemplate Item(int id) => new(id, ItemKind.Material, 0, 1, 0, 9999, 1, 0, 1,
            "[free]", ushort.MaxValue, 0, "合成转移晶石" + id);

        var portMap = new DungeonMap("start", new(9, 6), 11200, "map/forgotten_land/11200.map");
        var hiddenPortMap = new DungeonMap("normal", new(0, 0), 11219, "map/forgotten_land_Hiden/forgotten_land_Hiden5.map");
        var forestMap = new DungeonMap("normal", new(0, 0), 11251, "map/lost_land/distraction_forest/11251.map");
        var snowMap = new DungeonMap("normal", new(0, 0), 38006, "map/lost_land/snowflower_mountain/38006.map");
        var villageBossMap = new DungeonMap("boss", new(1, 2), 38062, "map/lost_land/disappeared_town/38062(0,0)hidden.map");
        var jungleMap = new DungeonMap("normal", new(0, 0), 11220, "map/forgotten_land_jungle/forgotten_land_jungle1.map");
        var jungleHiddenMap = new DungeonMap("normal", new(0, 0), 11230, "map/forgotten_land_jungle_h/h1.map");
        var templeBossMap = new DungeonMap("boss", new(0, 0), 38090, "map/lost_land/lasttemple/38090.map");
        var maze = new DungeonMaze(0, 1, 1, "lost-land", [portMap.Position], [villageBossMap.Position],
            [portMap, hiddenPortMap, forestMap, snowMap, villageBossMap, jungleMap, jungleHiddenMap, templeBossMap], []);
        var entry = new DungeonEntryPlan(1, 0, 4000, 0, byte.MaxValue, 0, maze, portMap, villageBossMap)
        {
            BasisLevel = 95,
            DisableFatigueConsumption = true,
            DisableGiveupPenalty = true,
            LostLand = new(1200)
        };
        var normalMob = new DungeonRoomMonster(69637, [], "[fixed]", "[normal]", "monster/合成普通.mob");
        var namedMob = new DungeonRoomMonster(69638, [], "[fixed]", "[named]", "monster/合成绿名.mob");
        var bossMob = new DungeonRoomMonster(69660, [], "[fixed]", "[boss]", "monster/合成领主.mob");
        var policy = new LostLandCrystalDropPolicy(new(), Item);
        var original = new DungeonDropGenerationPlan("原规则", []);

        var expectedByMap = new (DungeonMap Map, int ExpectedItemId)[]
        {
            (portMap, LostLandCrystalDropRules.BlueCrystalId),
            (hiddenPortMap, LostLandCrystalDropRules.BlueCrystalId),
            (forestMap, LostLandCrystalDropRules.RedCrystalId),
            (snowMap, LostLandCrystalDropRules.WhiteCrystalId),
            (villageBossMap, LostLandCrystalDropRules.BlackCrystalId),
            (jungleMap, LostLandCrystalDropRules.GoldCrystalId),
            (jungleHiddenMap, LostLandCrystalDropRules.GoldCrystalId),
            (templeBossMap, LostLandCrystalDropRules.RainbowCrystalId)
        };
        foreach (var (map, expectedId) in expectedByMap)
        {
            var monster = new DungeonPlannedMonster(0, 10, 69637, 30, normalMob) { SpawnType = 0, SourceMap = map };
            var plan = policy.Extend(original, entry, monster);
            var trial = plan.Trials.Single();
            That(trial.Threshold == 350 && trial.ProbabilityDenominator == 1000 &&
                trial.MinimumCount == 1 && trial.MaximumCount == 2 &&
                trial.Items!.Entries.Single().Template.Id == expectedId,
                $"遗忘之地目录 {map.Path} 匹配晶石 {expectedId}");
        }

        // 前缀不能互相吞并：map/forgotten_land/ 不会误吞 map/forgotten_land_jungle/
        var named = new DungeonPlannedMonster(1, 11, 69638, 35, namedMob) { SpawnType = 2, SourceMap = jungleMap };
        var namedPlan = policy.Extend(original, entry, named);
        That(namedPlan.Trials.Single() is { Threshold: 650, MinimumCount: 2, MaximumCount: 4 } &&
            namedPlan.Trials.Single().Items!.Entries.Single().Template.Id == LostLandCrystalDropRules.GoldCrystalId,
            "绿名怪按绿名概率与数量掉落金色晶石");

        var boss = new DungeonPlannedMonster(2, 12, 69660, 79, bossMob) { SpawnType = 3, SourceMap = villageBossMap };
        var bossPlan = policy.Extend(original, entry, boss);
        That(bossPlan.Trials.Length == 2 &&
            bossPlan.Trials[0] is { Threshold: 1000, MinimumCount: 5, MaximumCount: 8 } &&
            bossPlan.Trials[0].Items!.Entries.Single().Template.Id == LostLandCrystalDropRules.BlackCrystalId &&
            bossPlan.Trials[1] is { Threshold: 300, MinimumCount: 1, MaximumCount: 2 } &&
            bossPlan.Trials[1].Items!.Entries.Single().Template.Id == LostLandCrystalDropRules.RainbowCrystalId,
            "消失的村庄领主必掉5至8颗黑色晶石并追加七彩晶石概率");

        var templeBoss = new DungeonPlannedMonster(2, 13, 69661, 85, bossMob) { SpawnType = 3, SourceMap = templeBossMap };
        That(policy.Extend(original, entry, templeBoss).Trials.Length == 1,
            "最后神殿领主不重复生成两条七彩晶石试骰");

        var feverPlan = policy.Extend(original, entry, new(0, 14, 69637, 30, normalMob) { SourceMap = portMap }, feverActive: true);
        That(feverPlan.Trials.Single() is { Threshold: 700, MinimumCount: 2, MaximumCount: 4 } &&
            feverPlan.ResourceSource.Contains(";fever"),
            "Fever开启时普通怪掉率与数量均按配置倍率翻倍并封顶");

        var parsed = LostLandCrystalDropRules.Parse("""
            {"enabled":true,"normalPermille":400,"normalMinCount":2,"normalMaxCount":3,"feverMultiplier":3,"regionCrystals":{"map/lost_land/snowflower_mountain":10092849}}
            """);
        var customPolicy = new LostLandCrystalDropPolicy(parsed, Item);
        var customSnow = customPolicy.Extend(original, entry, new(0, 15, 69637, 30, normalMob) { SourceMap = snowMap });
        That(customSnow.Trials.Single() is { Threshold: 400, MinimumCount: 2, MaximumCount: 3 } &&
            customSnow.Trials.Single().Items!.Entries.Single().Template.Id == LostLandCrystalDropRules.RainbowCrystalId,
            "JSON配置正确覆盖默认掉率与区域映射");

        foreach (string badJson in new[]
        {
            """{"unknownField":1}""",
            """{"normalPermille":1001}""",
            """{"normalMinCount":3,"normalMaxCount":2}""",
            """{"feverMultiplier":0}""",
            """{"regionCrystals":{}}""",
            """{"regionCrystals":{"map/lost_land/snowflower_mountain":10092844,"map/lost_land/snowflower_mountain/":10092845}}"""
        })
            Reject<InvalidDataException>(() => LostLandCrystalDropRules.Parse(badJson), "非法遗忘之地晶石JSON配置拒绝");

        var disabledPolicy = new LostLandCrystalDropPolicy(new() { Enabled = false }, Item);
        That(ReferenceEquals(disabledPolicy.Extend(original, entry, boss), original), "禁用规则保持原计划不变");
        foreach (var badEntry in new[]
        {
            entry with { LostLand = null },
            entry with { IsPractice = true },
            entry with { IsQuestReplay = true },
            entry with { DisableItemDrops = true }
        })
            That(ReferenceEquals(policy.Extend(original, badEntry, boss), original), "非正式遗忘之地不追加地区晶石");

        // 同模板怪物跨区域房间缓存隔离：不同 SourceMap.Path 不能复用错误晶石。
        var resourcePolicy = new DungeonResourceDropPolicy(rules, DungeonItemDropCatalog.Create([]),
            id => new(id, normalMob.Path, null, null), Item, lostLandCrystals: policy);
        var prepare = resourcePolicy.PrepareEntry(entry);
        var portDrop = prepare(new(0, 20, 69637, 1, normalMob) { SourceMap = portMap });
        var forestDrop = prepare(new(0, 21, 69637, 1, normalMob) { SourceMap = forestMap });
        That(portDrop.Trials[^1].Items!.Entries.Single().Template.Id == LostLandCrystalDropRules.BlueCrystalId &&
            forestDrop.Trials[^1].Items!.Entries.Single().Template.Id == LostLandCrystalDropRules.RedCrystalId,
            "同MonsterId跨遗忘之地区域房间不能共用同一区域晶石缓存");

        Console.WriteLine($"PASS {Count - before} 遗忘之地地区晶石可配置掉落与隔离断言");
    }

    public static void RunResources(ItemCatalog items)
    {
        _ = new LostLandCrystalDropPolicy(new(), items.Get);
        foreach (var (id, name) in new (int Id, string Name)[]
        {
            (LostLandCrystalDropRules.BlueCrystalId, "蓝色转移晶石"),
            (LostLandCrystalDropRules.RedCrystalId, "红色转移晶石"),
            (LostLandCrystalDropRules.WhiteCrystalId, "白色转移晶石"),
            (LostLandCrystalDropRules.BlackCrystalId, "黑色转移晶石"),
            (LostLandCrystalDropRules.GoldCrystalId, "金色转移晶石"),
            (LostLandCrystalDropRules.RainbowCrystalId, "七彩转移晶石")
        })
        {
            var item = items.Get(id);
            That(item.Kind == ItemKind.Material && item.Name == name && item.CreationRate == 0,
                $"匹配PVF的{name}({id})保持creationRate=0并可用于本服可配置掉落");
        }
    }
}
