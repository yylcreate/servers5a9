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

internal static class EpicRoad2019HiddenBossDropTests
{
    static ItemTemplate Equipment(int id) => new(id, ItemKind.Equipment, 0, 95, 37, 1, 1, 4, 101,
        "[free]", ushort.MaxValue, 0, "合成超界史诗") { CreationRate = 1 };

    public static void RunCore()
    {
        int before = Count;
        var superGear = Equipment(9510);
        var otherEpic = Equipment(9509);
        var rareGear = Equipment(9600) with { Rarity = 3 };
        var superPool = new DungeonItemDropPool([new DungeonWeightedDropItem(superGear, 4)]);
        var policy = new EpicRoad2019HiddenBossDropPolicy(superPool);
        var baseline = new DungeonDropGenerationPlan("pvf-existing", []);

        var hiddenMap = new DungeonMap("boss", new(2, 0), EpicRoad2019HiddenBossDropPolicy.HiddenBossMapId, "map/hidden-boss.map");
        var hiddenStart = hiddenMap with { Kind = "map", Id = 400000463, Position = new(0, 0) };
        var hiddenMaze = new DungeonMaze(0, 3, 1, "", [hiddenStart.Position], [hiddenMap.Position], [hiddenStart, hiddenMap], []);
        var hiddenEntry = new DungeonEntryPlan(1, 0, 400000098, 0, 0, 0, hiddenMaze, hiddenStart, hiddenMap);
        var hiddenSource = new DungeonRoomMonster(EpicRoad2019HiddenBossDropPolicy.HiddenBossMonsterId,
            [EpicRoad2019HiddenBossDropPolicy.HiddenBossMonsterId, 1], "[fixed]", "[boss]", "monster/alkedo.mob");
        var hiddenBoss = new DungeonPlannedMonster(0, 10, hiddenSource.MonsterId, 95, hiddenSource)
            { SpawnType = 3, SourceMap = hiddenMap };

        var normalMap = hiddenMap with { Id = 400000459 };
        var normalStart = hiddenStart with { Id = 400000457 };
        var normalMaze = new DungeonMaze(0, 3, 1, "", [normalStart.Position], [normalMap.Position], [normalStart, normalMap], []);
        var normalEntry = new DungeonEntryPlan(1, 0, 400000097, 0, 0, 0, normalMaze, normalStart, normalMap);
        var normalSource = new DungeonRoomMonster(407000595, [407000595, 1], "[fixed]", "[boss]", "monster/normal.mob");
        var normalBoss = new DungeonPlannedMonster(0, 10, normalSource.MonsterId, 95, normalSource)
            { SpawnType = 3, SourceMap = normalMap };
        That(ReferenceEquals(policy.Extend(baseline, normalEntry, normalBoss), baseline),
            "普通末房领主不再追加任何模拟史诗");

        var hiddenPlan = policy.Extend(baseline, hiddenEntry, hiddenBoss);
        That(hiddenPlan.ResourceSource == "pvf-existing;" + EpicRoad2019HiddenBossDropPolicy.HiddenRule &&
            hiddenPlan.Trials is [{ Threshold: 1, ProbabilityDenominator: 1, MinimumCount: 1, MaximumCount: 1 } hiddenTrial] &&
            hiddenTrial.Items!.Entries.Single().Template.Id == superGear.Id &&
            hiddenTrial.AllowedEpicEquipmentIds!.SetEquals([superGear.Id]),
            "活动装配后红腿爱克托固定追加1件超界");
        That(hiddenPlan.Generate(_ => 0, DateTimeOffset.UnixEpoch) is [{ Item.ItemId: 9510, Item.Count: 1 }] &&
            hiddenPlan.Generate(_ => 0, DateTimeOffset.UnixEpoch, epicRoad2019Available: false).IsEmpty,
            "隐藏领主抽样必出1件，活动关闭后不再追加");
        That(DungeonDropControlSnapshot.Apply(hiddenPlan, new(Equipment: 0)).Trials[^1].Threshold == 0 &&
            DungeonDropControlSnapshot.Apply(hiddenPlan, new(Equipment: 2)).Trials[^1].Threshold == 1,
            "隐藏领主同样沿入场Equipment倍率，零关闭，大于等于1封顶一件");

        var foreign = new DungeonDropGenerationPlan("foreign", [
            new(1, new DungeonItemDropPool([new DungeonWeightedDropItem(otherEpic, 1)]), 1, 1, ProbabilityDenominator: 1),
            new(1, new DungeonItemDropPool([new DungeonWeightedDropItem(rareGear, 1)]), 1, 1, ProbabilityDenominator: 1)]);
        var restricted = policy.Extend(foreign, hiddenEntry, hiddenBoss);
        That(restricted.Trials.All(trial => trial.AllowedEpicEquipmentIds!.SetEquals([superGear.Id])) &&
            restricted.Generate(_ => 0, DateTimeOffset.UnixEpoch).Select(row => row.Item!.ItemId).SequenceEqual([9600, 9510]),
            "隐藏领主丢掉其它史诗且不重抽，非史诗装备和超界保底同时保留");
        That(restricted.Generate(_ => 0, DateTimeOffset.UnixEpoch, epicRoad2019Available: false)
                .Select(row => row.Item!.ItemId).SequenceEqual([9509, 9600]),
            "活动关闭后隐藏领主恢复其它史诗，也不再追加超界");
        var otherTerminal = hiddenMap with { Id = 400000619 };
        var wrongMap = hiddenBoss with { SourceMap = otherTerminal };
        That(ReferenceEquals(policy.Extend(baseline, hiddenEntry with { BossMap = otherTerminal }, wrongMap), baseline),
            "红腿模板离开400000465不再套用超界保底");
        var otherBoss = hiddenBoss with { MonsterId = 407000600, Source = hiddenSource with { MonsterId = 407000600 } };
        That(ReferenceEquals(policy.Extend(baseline, hiddenEntry, otherBoss), baseline),
            "同一末图的其它领主不再获得模拟装备");

        var activityMaterial = Equipment(490013716) with { Kind = ItemKind.Material, StackLimit = 100, Rarity = 0 };
        var activities = new DungeonItemDropPool([new DungeonWeightedDropItem(activityMaterial, 1)]);
        var materialTrial = new DungeonDropTrial(2, activities, 1, 1, ProbabilityDenominator: 10,
            ItemCounts: System.Collections.Immutable.ImmutableDictionary<int, int>.Empty.Add(490013716, 2), IndividualObjects: true);
        var materialPlan = new DungeonDropGenerationPlan("materials", [materialTrial]);
        var extendedMaterial = policy.Extend(materialPlan, hiddenEntry, hiddenBoss).Trials[0];
        That(extendedMaterial.Threshold == 2 && extendedMaterial.ProbabilityDenominator == 10 &&
            extendedMaterial.ItemCounts![490013716] == 2 && extendedMaterial.IndividualObjects &&
            extendedMaterial.MinimumCount == 1 && extendedMaterial.MaximumCount == 1,
            "材料池不再乘五或乘三，保持原计划");
        var originalTrial = new DungeonDropTrial(1, superPool, 1, 1, ProbabilityDenominator: 1);
        var original = new DungeonDropGenerationPlan("original", [originalTrial])
            { ExcludeLowEquipment = true, ExcludeLowMaterials = true, OrdinaryLukeDailySource = 7 };
        var extended = policy.Extend(original, hiddenEntry, hiddenBoss);
        That(extended.Trials.Length == 2 &&
            extended.Trials[0].Threshold == originalTrial.Threshold &&
            ReferenceEquals(extended.Trials[0].Items, originalTrial.Items) &&
            extended.Trials[0].AllowedEpicEquipmentIds!.SetEquals([superGear.Id]) &&
            extended.ExcludeLowEquipment && extended.ExcludeLowMaterials && extended.OrdinaryLukeDailySource == 7,
            "追加奖励保留原通道、内容和计划附加标记");

        foreach (var invalidEntry in new[] { hiddenEntry with { DungeonId = 400000097 }, hiddenEntry with { IsPractice = true },
            hiddenEntry with { HellParty = new(1, new(0, 0)) }, hiddenEntry with { IsInfernoParty = true },
            hiddenEntry with { IsHellLegend = true }, hiddenEntry with { IsCosmo = true }, hiddenEntry with { IsTutorial = true },
            hiddenEntry with { RouteQuestId = 10 }, hiddenEntry with { DisableItemDrops = true } })
            That(ReferenceEquals(policy.Extend(baseline, invalidEntry, hiddenBoss), baseline), "非活动或特殊模式不能借用超界保底");
        foreach (var invalidMonster in new[] { hiddenBoss with { SourceMap = hiddenStart }, hiddenBoss with { SourceMap = null },
            hiddenBoss with { IsFriendly = true }, hiddenBoss with { IsBlocking = false }, hiddenBoss with { IsDummyMapBoss = true },
            hiddenBoss with { Source = hiddenSource with { RankKind = "[normal]" } },
            hiddenBoss with { Source = hiddenSource with { Modifiers = ["[dummy]"] } }, hiddenBoss with { SpawnType = 5 } })
            That(ReferenceEquals(policy.Extend(baseline, hiddenEntry, invalidMonster), baseline), "非末房、非领主、友方和脚本演员保持原计划");

        Reject<InvalidDataException>(() => new EpicRoad2019HiddenBossDropPolicy(
            new DungeonItemDropPool(Array.Empty<ItemTemplate>())), "空超界池拒绝");
        foreach (var bad in new[] { Equipment(1) with { MinimumLevel = 90 }, Equipment(1) with { Rarity = 3 },
            Equipment(1) with { Kind = ItemKind.Material }, Equipment(1) with { StackLimit = 2 } })
            Reject<InvalidDataException>(() => new EpicRoad2019HiddenBossDropPolicy(
                new DungeonItemDropPool([new DungeonWeightedDropItem(bad, 1)])), "超界池仅接受可创建的95级史诗装备");
        Console.WriteLine($"PASS {Count - before} 星河裂缝隐藏领主超界保底与模拟追加撤除断言");
    }

    public static void RunResources(PvfArchive pvf, ItemResources items)
    {
        int before = Count;
        var superPool = DungeonHellEpicCatalog.Load(pvf).Pool(54, 5, items.Items.Get);
        var superIds = superPool.Entries.Select(row => row.Template.Id).ToHashSet();
        var policy = new EpicRoad2019HiddenBossDropPolicy(superPool);
        var catalog = DungeonCatalog.Load(pvf, EpicRoadResourcePaths.Dungeons, EpicRoadResourcePaths.Maps);
        var rooms = DungeonRoomCatalog.Load(pvf);
        var previewPolicy = new DungeonResourceDropPolicy(DungeonDropRuleCatalog.Load(pvf), DungeonItemDropCatalog.Create([]),
            id => new(id, "monster/epic-preview.mob", null, null), items.Items.Get, epicRoadHiddenBoss: policy);
        var seen = new HashSet<int>();
        var character = new Character(1, 0, "EpicDrop", 1, new(1, 0, 1, 1, 0), null) { Level = 95 };
        var service = new InventoryDisjointService(items.Items, items.Disjoint, items.GoldLimits, items.EpicPieces);
        var position = new InventorySlot(InventoryListType.Main, 3);
        var request = new DisjointRequest(position, -1, 0);
        foreach (var maze in catalog.Get(400000098).Mazes)
        {
            var map = maze.MapSpecification!.Single(row => row.Kind == "boss");
            That(DungeonEntryPlan.TryCreate(catalog.Get(400000098) with { Mazes = [maze] }, character, 400000098, 0, 2,
                out var entry, out var reason), "真实入场冻结超星河每条路线：" + reason);
            var monsters = DungeonMonsterPlan.FromRoom(rooms.Get(map, requirePassiveDefinitions: false), 1, 10, 95).Monsters;
            foreach (var boss in monsters.Where(row => row.IsBoss))
            {
                var preview = previewPolicy.PrepareEpicRoadPreview(catalog.Get(400000098), boss, 2);
                bool hiddenBoss = boss.MonsterId == EpicRoad2019HiddenBossDropPolicy.HiddenBossMonsterId;
                if (!hiddenBoss)
                {
                    That(preview.Trials.All(trial => !trial.EpicRoad2019ActivityReward),
                        "普通末房预览不再包含模拟追加史诗");
                    continue;
                }
                var activity = preview.Trials.Single(trial => trial.EpicRoad2019ActivityReward);
                That(activity.Threshold == 1 && activity.ProbabilityDenominator == 1 &&
                    activity.Items!.Entries.All(row => superPool.Entries.Any(candidate => candidate.Template.Id == row.Template.Id)),
                    "隐藏领主预览为固定1件超界史诗");
                That(boss.SourceMap?.Id == EpicRoad2019HiddenBossDropPolicy.HiddenBossMapId &&
                    preview.Trials.All(trial => trial.AllowedEpicEquipmentIds?.SetEquals(superIds) == true) &&
                    preview.ResourceSource.Contains(EpicRoad2019HiddenBossDropPolicy.HiddenRule),
                    "红腿爱克托预览只允许区域54列表5，并标记隐藏领主规则");
                That(DungeonDropControlSnapshot.Apply(preview, new(Equipment: 0))
                        .Trials.Single(trial => trial.EpicRoad2019ActivityReward).Threshold == 0 &&
                    DungeonDropControlSnapshot.Apply(preview, new(Equipment: 2))
                        .Trials.Single(trial => trial.EpicRoad2019ActivityReward).Threshold == 1,
                    "真实活动预览零倍率禁用、两倍仍封顶一件");
                seen.Add(boss.MonsterId);
                var generated = policy.Extend(new("resource-test", []), entry!, boss)
                    .WithDisjointRestrictions(entry!.DisjointForbiddenDropRarities)
                    .Generate(_ => 0, DateTimeOffset.UtcNow);
                That(generated is [{ Item.Count: 1, Item.DisjointForbidden: true }] &&
                    superIds.Contains(generated[0].Item!.ItemId),
                    "隐藏领主生成一件超界并保留来源禁止分解");
                var actualCore = generated[0].Item!;
                var actual = character with { Inventory = new([new(1, position, actualCore)]) };
                var denied = service.Disjoint(actual, request, out var deniedReceipt);
                That(!denied.Accepted && denied.Error == 19 && denied.Plan is null && deniedReceipt is null &&
                    actual.Inventory.Find(position)!.Core == actualCore,
                    "真实生成的完整核心直接拒绝分解，源装备保持");
                var ordinarySource = actual with { Inventory = new([new(1, position, actualCore with { DisjointForbidden = false })]) };
                That(service.Disjoint(ordinarySource, request, out var normalReceipt).Accepted && normalReceipt is not null,
                    "同一完整核心只去掉来源限制后仍可分解，不误禁同模板普通装备");
            }
        }
        That(seen.SetEquals([407000601]), "超星河只有红腿爱克托获得固定超界");
        Console.WriteLine($"PASS {Count - before} 星河裂缝隐藏领主原资源生成及分解资格断言");
    }
}
