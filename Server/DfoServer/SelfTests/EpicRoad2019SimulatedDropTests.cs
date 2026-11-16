using DfoServer.Game.Dungeons;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class EpicRoad2019SimulatedDropTests
{
    static ItemTemplate Equipment(int id) => new(id, ItemKind.Equipment, 0, 95, 37, 1, 1, 4, 101,
        "[free]", ushort.MaxValue, 0, "合成模拟史诗") { CreationRate = 1 };

    public static void RunCore()
    {
        int before = Count;
        var map = new DungeonMap("boss", new(2, 0), 400000459, "map/simulated-boss.map");
        var start = map with { Kind = "map", Id = 400000457, Position = new(0, 0) };
        var maze = new DungeonMaze(0, 3, 1, "", [start.Position], [map.Position], [start, map], []);
        var entry = new DungeonEntryPlan(1, 0, 400000097, 0, 0, 0, maze, start, map);
        var source = new DungeonRoomMonster(407000595, [407000595, 1], "[fixed]", "[boss]", "monster/simulated.mob");
        var monster = new DungeonPlannedMonster(0, 10, source.MonsterId, 95, source) { SpawnType = 3, SourceMap = map };
        var pool = new DungeonItemDropPool([new DungeonWeightedDropItem(Equipment(9501), 2), new(Equipment(9502), 3)]);
        var policy = new EpicRoad2019SimulatedDropPolicy(pool, true);
        var baseline = new DungeonDropGenerationPlan("pvf-existing", []);
        That(ReferenceEquals(new EpicRoad2019SimulatedDropPolicy(pool, false).Extend(baseline, entry, monster), baseline),
            "模拟开关关闭时保持原计划");
        foreach (uint id in new uint[] { 400000097, 400000098 })
        {
            var plan = policy.Extend(baseline, entry with { DungeonId = id }, monster);
            That(plan.ResourceSource == "pvf-existing;epic-road-2019-simulated-v2" && plan.MaximumObjects == 1 &&
                plan.Trials is [{ Threshold: 1, MinimumCount: 1, MaximumCount: 1,
                    Attempts: 1, Category: DungeonDropCategory.Equipment } trial] &&
                trial.ProbabilityDenominator == (id == 400000097 ? 5 : 1), "普通末房模拟史诗20%，超星河仍固定一件");
            foreach (bool last in new[] { false, true })
            {
                int drawIndex = 0;
                That(plan.Generate(bound => drawIndex++ == 0 ? 0 : last ? bound - 1 : 0, DateTimeOffset.UnixEpoch) is [{ Item.Count: 1 } content] &&
                    content.Item!.ItemId == (last ? 9502 : 9501), "抽样两端实际创建一件完整装备");
            }
            if (id == 400000097)
                That(plan.Generate(_ => 1, DateTimeOffset.UnixEpoch).IsEmpty, "普通星河史诗骰1至4未命中，仅骰0命中");
        }
        foreach (decimal factor in new[] { 0.5m, 1.5m, 2.5m })
        foreach (uint id in new uint[] { 400000097, 400000098 })
        {
            var controlled = policy.Extend(DungeonDropControlSnapshot.Apply(baseline, new(Equipment: factor)),
                entry with { DungeonId = id }, monster).Trials.Single();
            decimal expected = Math.Min(1, (id == 400000097 ? 0.2m : 1m) * factor);
            That(controlled.Threshold / (decimal)controlled.ProbabilityDenominator == expected,
                "两活动小数GM倍率保留真实概率，不按五分之一或整数格截断");
        }
        var activityMaterial = Equipment(490013716) with { Kind = ItemKind.Material, StackLimit = 100, Rarity = 0 };
        var retainedEquipment = new DungeonItemDropPool([new DungeonWeightedDropItem(Equipment(9503), 1)]);
        var activityMaterials = new DungeonItemDropPool([new DungeonWeightedDropItem(activityMaterial, 1)]);
        var materialTrial = new DungeonDropTrial(2, activityMaterials, 1, 1, ProbabilityDenominator: 10,
            ItemCounts: System.Collections.Immutable.ImmutableDictionary<int,int>.Empty.Add(490013716, 2), IndividualObjects: true);
        var materialPlan = new DungeonDropGenerationPlan("materials", [materialTrial]);
        var easy = policy.Extend(materialPlan, entry with { DungeonId = 400000097 }, monster);
        That(easy.Trials[0] is { Threshold: 2, ProbabilityDenominator: 10, IndividualObjects: true } &&
            easy.Trials[0].ItemCounts![490013716] == 10 && easy.Trials[0].MinimumCount == 1 && easy.Trials[0].MaximumCount == 1,
            "普通星河两种兑换材料数量乘五，保留独立骰和物件模式");
        var hard = policy.Extend(materialPlan, entry with { DungeonId = 400000098 }, monster);
        That(hard.Trials[0] is { Threshold: 6, ProbabilityDenominator: 10 } && hard.Trials[0].ItemCounts![490013716] == 2,
            "超星河兑换材料概率乘三，数量保持");
        foreach (decimal factor in new[] { 0m, 1m, 2m, 100m })
        foreach (uint id in new uint[] { 400000097, 400000098 })
        {
            var rates = new DungeonDropMultipliers(Equipment: factor, Special: 2);
            var controlled = DungeonDropControlSnapshot.Apply(materialPlan, rates);
            var extendedPlan = policy.Extend(controlled, entry with { DungeonId = id }, monster);
            int denominator = id == 400000097 ? 5 : 1;
            That(extendedPlan.Trials[^1].Threshold == Math.Min(denominator, (int)factor) &&
                extendedPlan.Trials[^1].ProbabilityDenominator == denominator && extendedPlan.DropMultipliers == rates,
                "活动追加装备应用同一入场Equipment快照，零关闭，必掉仍最多一件");
            That(extendedPlan.Trials[0].Threshold == (id == 400000097 ? 4 : 10) &&
                extendedPlan.Trials[0].ItemCounts![490013716] == (id == 400000097 ? 10 : 2),
                "材料仍先按原分类倍率再执行活动数量或概率规则，不重复计算");
        }
        var capped = policy.Extend(new("cap", [materialTrial with { Threshold = 4 }, materialTrial with { Threshold = 0 }]),
            entry with { DungeonId = 400000098 }, monster);
        That(capped.Trials[0].Threshold == 10 && capped.Trials[1].Threshold == 0,
            "材料概率封顶且不从零新增来源");
        var mixed = new DungeonItemDropPool([new DungeonWeightedDropItem(activityMaterial, 1),
            new( activityMaterial with { Id = 490013727 }, 1)]);
        var mixedTrial = materialTrial with { Items = mixed, ItemCounts = null };
        That(ReferenceEquals(policy.Extend(new("mixed", [mixedTrial]), entry, monster).Trials[0], mixedTrial),
            "包含非目标材料的混池不改变整池概率和数量");
        var originalRewards = new DungeonDropGenerationPlan("original", [
            new(1, retainedEquipment, 1, 1, ProbabilityDenominator: 1),
            new(1, activityMaterials, 1, 1, ProbabilityDenominator: 1)]);
        var closed = policy.Extend(originalRewards, entry, monster).Generate(_ => 0, DateTimeOffset.UnixEpoch, epicRoad2019Available: false);
        That(closed is [{ Item.ItemId: 9503 }], "关闭后不新增活动材料和模拟装备，原普通掉落保留");
        foreach (var invalid in new[] { entry with { DungeonId = 3 }, entry with { IsPractice = true },
            entry with { HellParty = new(1, new(0, 0)) }, entry with { IsInfernoParty = true },
            entry with { IsHellLegend = true }, entry with { IsCosmo = true }, entry with { IsTutorial = true },
            entry with { RouteQuestId = 10 }, entry with { DisableItemDrops = true } })
            That(ReferenceEquals(policy.Extend(baseline, invalid, monster), baseline), "非活动或特殊模式不能借用模拟奖励");
        foreach (var invalid in new[] { monster with { SourceMap = start }, monster with { SourceMap = null },
            monster with { IsFriendly = true }, monster with { IsBlocking = false }, monster with { IsDummyMapBoss = true },
            monster with { Source = source with { RankKind = "[normal]" } },
            monster with { Source = source with { Modifiers = ["[dummy]"] } }, monster with { SpawnType = 5 } })
            That(ReferenceEquals(policy.Extend(baseline, entry, invalid), baseline), "非末房、非领主、友方和脚本演员保持原计划");
        var originalTrial = new DungeonDropTrial(1, pool, 1, 1, ProbabilityDenominator: 1);
        var original = new DungeonDropGenerationPlan("original", [originalTrial])
            { ExcludeLowEquipment = true, ExcludeLowMaterials = true, OrdinaryLukeDailySource = 7 };
        var extended = policy.Extend(original, entry, monster);
        That(extended.Trials.Length == 2 && ReferenceEquals(extended.Trials[0], originalTrial) &&
            extended.ExcludeLowEquipment && extended.ExcludeLowMaterials && extended.OrdinaryLukeDailySource == 7,
            "追加奖励保留原通道、引用和计划附加标记");
        Reject<InvalidDataException>(() => new EpicRoad2019SimulatedDropPolicy(new DungeonItemDropPool(Array.Empty<ItemTemplate>()), true), "空模拟池拒绝");
        foreach (var bad in new[] { Equipment(1) with { MinimumLevel = 90 }, Equipment(1) with { Rarity = 3 },
            Equipment(1) with { Kind = ItemKind.Material }, Equipment(1) with { StackLimit = 2 } })
        {
            Reject<InvalidDataException>(() => new EpicRoad2019SimulatedDropPolicy(new DungeonItemDropPool([new DungeonWeightedDropItem(bad, 1)]), true),
                "模拟池仅接受可创建的95级史诗装备");
            Reject<InvalidDataException>(() => new EpicRoad2019SimulatedDropPolicy(pool, true,
                new DungeonItemDropPool([new DungeonWeightedDropItem(bad, 1)])), "隐藏领主池同样只接受可创建的95级史诗装备");
        }
        var superGear = Equipment(9510);
        var otherEpic = Equipment(9509);
        var rareGear = Equipment(9600) with { Rarity = 3 };
        var superPool = new DungeonItemDropPool([new DungeonWeightedDropItem(superGear, 4)]);
        var hiddenOnly = new EpicRoad2019SimulatedDropPolicy(pool, false, superPool);
        var hiddenMap = new DungeonMap("boss", new(2, 0), EpicRoad2019SimulatedDropPolicy.HiddenBossMapId, "map/hidden-boss.map");
        var hiddenStart = hiddenMap with { Kind = "map", Id = 400000463, Position = new(0, 0) };
        var hiddenMaze = new DungeonMaze(0, 3, 1, "", [hiddenStart.Position], [hiddenMap.Position], [hiddenStart, hiddenMap], []);
        var hiddenEntry = new DungeonEntryPlan(1, 0, 400000098, 0, 0, 0, hiddenMaze, hiddenStart, hiddenMap);
        var hiddenSource = new DungeonRoomMonster(EpicRoad2019SimulatedDropPolicy.HiddenBossMonsterId,
            [EpicRoad2019SimulatedDropPolicy.HiddenBossMonsterId, 1], "[fixed]", "[boss]", "monster/alkedo.mob");
        var hiddenBoss = new DungeonPlannedMonster(0, 10, hiddenSource.MonsterId, 95, hiddenSource) { SpawnType = 3, SourceMap = hiddenMap };
        That(ReferenceEquals(hiddenOnly.Extend(baseline, entry, monster), baseline), "模拟关闭时普通末房领主不借用隐藏领主奖励");
        var hiddenPlan = hiddenOnly.Extend(baseline, hiddenEntry, hiddenBoss);
        That(hiddenPlan.ResourceSource == "pvf-existing;" + EpicRoad2019SimulatedDropPolicy.HiddenRule &&
            hiddenPlan.Trials is [{ Threshold: 1, ProbabilityDenominator: 1, MinimumCount: 1, MaximumCount: 1 } hiddenTrial] &&
            hiddenTrial.Items!.Entries.Single().Template.Id == superGear.Id &&
            hiddenTrial.AllowedEpicEquipmentIds!.SetEquals([superGear.Id]),
            "活动装配后红腿爱克托固定追加1件超界，不依赖模拟开关");
        That(hiddenPlan.Generate(_ => 0, DateTimeOffset.UnixEpoch) is [{ Item.ItemId: 9510, Item.Count: 1 }] &&
            hiddenPlan.Generate(_ => 0, DateTimeOffset.UnixEpoch, epicRoad2019Available: false).IsEmpty,
            "隐藏领主抽样必出1件，活动关闭后不再追加");
        var foreign = new DungeonDropGenerationPlan("foreign", [
            new(1, new DungeonItemDropPool([new DungeonWeightedDropItem(otherEpic, 1)]), 1, 1, ProbabilityDenominator: 1),
            new(1, new DungeonItemDropPool([new DungeonWeightedDropItem(rareGear, 1)]), 1, 1, ProbabilityDenominator: 1)]);
        var restricted = hiddenOnly.Extend(foreign, hiddenEntry, hiddenBoss);
        That(restricted.Trials.All(trial => trial.AllowedEpicEquipmentIds!.SetEquals([superGear.Id])) &&
            restricted.Generate(_ => 0, DateTimeOffset.UnixEpoch).Select(row => row.Item!.ItemId).SequenceEqual([9600, 9510]),
            "隐藏领主丢掉其它史诗且不重抽，非史诗装备和超界保底同时保留");
        That(restricted.Generate(_ => 0, DateTimeOffset.UnixEpoch, epicRoad2019Available: false)
                .Select(row => row.Item!.ItemId).SequenceEqual([9509, 9600]),
            "活动关闭后隐藏领主恢复其它史诗，也不再追加超界");
        var otherTerminal = hiddenMap with { Id = 400000619 };
        var wrongMap = hiddenBoss with { SourceMap = otherTerminal };
        That(ReferenceEquals(hiddenOnly.Extend(baseline, hiddenEntry with { BossMap = otherTerminal }, wrongMap), baseline),
            "红腿模板离开400000465不再套用超界保底");
        var both = new EpicRoad2019SimulatedDropPolicy(pool, true, superPool);
        var legacyHidden = new EpicRoad2019SimulatedDropPolicy(pool, true).Extend(baseline, hiddenEntry, hiddenBoss);
        That(legacyHidden.ResourceSource.EndsWith(EpicRoad2019SimulatedDropPolicy.Rule) &&
            legacyHidden.Trials.Single().Items!.Entries.All(row => row.Template.Id is 9501 or 9502),
            "未装配超界池时隐藏领主仍沿旧模拟表，避免静默无奖");
        var replaced = both.Extend(baseline, hiddenEntry, hiddenBoss);
        That(replaced.ResourceSource.EndsWith(EpicRoad2019SimulatedDropPolicy.HiddenRule) &&
            replaced.Trials.Single().Items!.Entries.Single().Template.Id == superGear.Id,
            "模拟开关开启后隐藏领主只追加超界，不再追加哈林史诗");
        var normalHard = monster with { Source = source with { MonsterId = 407000596 }, MonsterId = 407000596, SourceMap = hiddenMap };
        That(both.Extend(baseline, hiddenEntry, normalHard).Trials.Single().Items!.Entries
                .All(row => row.Template.Id is 9501 or 9502),
            "同一末图的其它领主在模拟开启时仍用哈林池");
        var hiddenMaterials = both.Extend(materialPlan, hiddenEntry, hiddenBoss);
        That(hiddenMaterials.Trials[0] is { Threshold: 6, ProbabilityDenominator: 10 } &&
            hiddenMaterials.Trials[^1].Items!.Entries.Single().Template.Id == superGear.Id,
            "模拟开启时隐藏领主仍先把纯材料概率乘三，装备改为超界");
        Console.WriteLine($"PASS {Count - before} 星河裂缝模拟掉落领域断言");
    }

    internal static void RunCache(DungeonDropRuleCatalog rules, DungeonEntryPlan basis)
    {
        var gear = Equipment(9501);
        var pool = new DungeonItemDropPool([new DungeonWeightedDropItem(gear, 1)]);
        var policy = new EpicRoad2019SimulatedDropPolicy(pool, true);
        var resource = new DungeonResourceDropPolicy(rules, DungeonItemDropCatalog.Create([]),
            id => new(id, "monster/simulated.mob", null, null), _ => gear, epicRoadSimulated: policy);
        var map = basis.BossMap;
        var entry = basis with { DungeonId = 400000097 };
        var source = new DungeonRoomMonster(407000595, [407000595, 1], "[fixed]", "[boss]", "monster/simulated.mob");
        var monster = new DungeonPlannedMonster(0, 10, source.MonsterId, 1, source) { SpawnType = 3, SourceMap = map };
        foreach (bool eligibleFirst in new[] { true, false })
        {
            var prepare = resource.PrepareEntry(entry);
            var outside = monster with { SourceMap = map with { Id = 42 } };
            _ = prepare(eligibleFirst ? monster : outside);
            That(prepare(monster).ResourceSource.Contains(EpicRoad2019SimulatedDropPolicy.Rule) &&
                !prepare(outside).ResourceSource.Contains(EpicRoad2019SimulatedDropPolicy.Rule), "末房资格参与缓存身份，两种顺序均不串奖");
        }
        var control = new DungeonDropControlSettings();
        control.Replace([new(DungeonDropScope.All, [], new(Equipment: 0))], true);
        var controlled = new DungeonResourceDropPolicy(rules, DungeonItemDropCatalog.Create([]),
            id => new(id, "monster/simulated.mob", null, null), _ => gear, dropControl: control, epicRoadSimulated: policy);
        var frozen = controlled.PrepareEntry(entry);
        control.Replace([new(DungeonDropScope.All, [], new(Equipment: 2))], true);
        That(frozen(monster).Trials[^1] is { Threshold: 0, ProbabilityDenominator: 5 } &&
            controlled.PrepareEntry(entry)(monster).Trials[^1] is { Threshold: 2, ProbabilityDenominator: 5 },
            "普通模拟20%接入Equipment，热改只影响下一次入场，旧缓存尚未生成也使用原快照");
        control.Replace([new(DungeonDropScope.All, [400000098], new(Equipment: 0))], true);
        That(controlled.PrepareEntry(entry)(monster).Trials[^1] is { Threshold: 1, ProbabilityDenominator: 5 } &&
            controlled.PrepareEntry(entry with { DungeonId = 400000098 })(monster).Trials[^1].Threshold == 0,
            "活动沿用明确副本集合，集合外不借其它图的零倍率");
        control.Replace([new(DungeonDropScope.All, [], new(Equipment: 100))], true);
        That(controlled.PrepareEntry(entry with { DropControlCaptured = true, DropMultipliers = null })(monster).Trials[^1].Threshold == 1 &&
            controlled.PrepareEntry(entry with { DropControlCaptured = true, DropMultipliers = new(Equipment: 0) })(monster).Trials[^1].Threshold == 0,
            "正式入场已经冻结关闭或零倍率时，活动准备不能偷读后来百倍设置");
    }

    public static void RunResources(PvfArchive pvf, ItemResources items)
    {
        int before = Count;
        var epicTables = DungeonHellEpicCatalog.Load(pvf);
        var pool = epicTables.Pool(54, 2, items.Items.Get);
        var superPool = epicTables.Pool(54, 5, items.Items.Get);
        var superIds = superPool.Entries.Select(row => row.Template.Id).ToHashSet();
        var policy = new EpicRoad2019SimulatedDropPolicy(pool, true, superPool);
        var catalog = DungeonCatalog.Load(pvf, EpicRoadResourcePaths.Dungeons, EpicRoadResourcePaths.Maps);
        var rooms = DungeonRoomCatalog.Load(pvf);
        var previewPolicy = new DungeonResourceDropPolicy(DungeonDropRuleCatalog.Load(pvf), DungeonItemDropCatalog.Create([]),
            id => new(id, "monster/epic-preview.mob", null, null), items.Items.Get, epicRoadSimulated: policy);
        var seen = new HashSet<int>();
        var character = new Character(1, 0, "EpicDrop", 1, new(1, 0, 1, 1, 0), null) { Level = 95 };
        var service = new InventoryDisjointService(items.Items, items.Disjoint, items.GoldLimits, items.EpicPieces);
        var position = new InventorySlot(InventoryListType.Main, 3);
        var request = new DisjointRequest(position, -1, 0);
        foreach (int id in new[] { 400000097, 400000098 })
        foreach (var maze in catalog.Get(id).Mazes)
        {
            var map = maze.MapSpecification!.Single(row => row.Kind == "boss");
            That(DungeonEntryPlan.TryCreate(catalog.Get(id) with { Mazes = [maze] }, character, (uint)id, 0, 2,
                out var entry, out var reason), "真实入场冻结两图每条路线：" + reason);
            var monsters = DungeonMonsterPlan.FromRoom(rooms.Get(map, requirePassiveDefinitions: false), 1, 10, 95).Monsters;
            var boss = monsters.Single(row => row.IsBoss);
            var preview = previewPolicy.PrepareEpicRoadPreview(catalog.Get(id), boss, 2);
            var simulated = preview.Trials.Single(trial => trial.EpicRoad2019Simulated);
            bool hiddenBoss = boss.MonsterId == EpicRoad2019SimulatedDropPolicy.HiddenBossMonsterId;
            var rewardPool = hiddenBoss ? superPool : pool;
            That(simulated.Threshold == 1 && simulated.ProbabilityDenominator == (hiddenBoss || id == 400000098 ? 1 : 5) &&
                simulated.Items!.Entries.All(row => rewardPool.Entries.Any(candidate => candidate.Template.Id == row.Template.Id)),
                "活动预览包含正式末房史诗池及真实基础概率，隐藏领主改用超界池");
            if (hiddenBoss)
                That(boss.SourceMap?.Id == EpicRoad2019SimulatedDropPolicy.HiddenBossMapId &&
                    preview.Trials.All(trial => trial.AllowedEpicEquipmentIds?.SetEquals(superIds) == true) &&
                    preview.ResourceSource.Contains(EpicRoad2019SimulatedDropPolicy.HiddenRule),
                    "红腿爱克托预览只允许区域54列表5，并标记隐藏领主规则");
            That(DungeonDropControlSnapshot.Apply(preview, new(Equipment: 0)).Trials.Single(trial => trial.EpicRoad2019Simulated).Threshold == 0 &&
                DungeonDropControlSnapshot.Apply(preview, new(Equipment: 2)).Trials.Single(trial => trial.EpicRoad2019Simulated).Threshold == (id == 400000097 ? 2 : 1),
                "真实活动预览零倍率禁用、两倍只应用一次，百分百基础仍封顶");
            seen.Add(boss.MonsterId);
            var generated = policy.Extend(new("resource-test", []), entry!, boss).WithDisjointRestrictions(entry!.DisjointForbiddenDropRarities)
                .Generate(_ => 0, DateTimeOffset.UtcNow);
            That(generated is [{ Item.Count: 1, Item.DisjointForbidden: true }] &&
                rewardPool.Entries.Any(row => row.Template.Id == generated[0].Item!.ItemId) &&
                (!hiddenBoss || superIds.Contains(generated[0].Item!.ItemId)),
                "每条末房路线生成一件95史诗并保留来源禁止分解，隐藏领主只出超界");
            var actualCore = generated[0].Item!;
            var actual = character with { Inventory = new([new(1, position, actualCore)]) };
            var denied = service.Disjoint(actual, request, out var deniedReceipt);
            That(!denied.Accepted && denied.Error == 19 && denied.Plan is null && deniedReceipt is null &&
                actual.Inventory.Find(position)!.Core == actualCore,
                "每条真实路线刚生成的完整核心直接拒绝分解，源装备保持");
            var ordinarySource = actual with { Inventory = new([new(1, position, actualCore with { DisjointForbidden = false })]) };
            That(service.Disjoint(ordinarySource, request, out var normalReceipt).Accepted && normalReceipt is not null,
                "同一完整核心只去掉来源限制后仍可分解，不误禁同模板普通装备");
        }
        That(seen.SetEquals([407000590, 407000595, 407000596, 407000601]), "真实四个末房领主均覆盖");
        foreach (var candidate in pool.Entries)
        {
            var core = DungeonDropCreation.Create(candidate.Template, 1, _ => 0, DateTimeOffset.UtcNow);
            var current = character with { Inventory = new([new(1, position, core)]) };
            That(!candidate.Template.DisjointForbidden && service.Disjoint(current, request, out var receipt).Accepted &&
                receipt is not null, "模拟池每种普通来源史诗均能沿现有分解服务规划产物：" + candidate.Template.Id);
            var restricted = current with { Inventory = new([new(1, position, core with { DisjointForbidden = true })]) };
            That(!service.Disjoint(restricted, request, out _).Accepted,
                "同模板的其它禁分来源仍拒绝：" + candidate.Template.Id);
        }
        Console.WriteLine($"PASS {Count - before} 星河裂缝原资源模拟装备生成及分解资格断言");
    }
}
