using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Quests;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Quests;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using PvfLib;
using System.Buffers.Binary;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 实验性（#256，深渊派对入场）：依据参考项目 dungeon_hell_party_entry.go / dungeon_hell_room.go / dungeon_info.go，未在95客户端实证。
// 这里只锁定本服的假设行为：请求体解析、PVF 深渊房间/区域声明解析、入场资格、DUNGEON_INFO/START_MAP 的深渊字段、拒绝包形状。
internal static partial class HellPartyEntryTests
{
    internal static void RunCore()
    {
        HellApcFactionTests.RunCore();
        OrdinaryPassCore();
        LegendPassCore();
        Bytes(DungeonPackets.SelectionNotice(), new byte[42], "空深渊资格名单保持原42字节选图通知");
        byte[] expected = new byte[46];
        expected[8] = 2; expected[11] = 3;
        expected[13] = 0x78; expected[14] = 0x56; expected[15] = 0x34; expected[16] = 0x12;
        expected[24] = 39; expected[43] = 72;
        Bytes(DungeonPackets.SelectionNotice(0x12345678, 72, 39, [0, 3]), expected,
            "countA逐项写u16队伍槽位，传奇目标与双塔楼层随列表平移");
        byte[] full = DungeonPackets.SelectionNotice(incompleteHellQuestMemberSlots: [0, 1, 2, 3, 4, 5, 6, 7]);
        That(full.Length == 58 && full[8] == 8 && BinaryPrimitives.ReadUInt16LittleEndian(full.AsSpan(23)) == 7,
            "未完成任务名单不超过本版客户端8项局部缓冲容量");
        foreach (ushort[] invalid in new ushort[][] { [8], [1, 1], [0, 1, 2, 3, 4, 5, 6, 7, 0] })
            Reject<ArgumentOutOfRangeException>(() => DungeonPackets.SelectionNotice(incompleteHellQuestMemberSlots: invalid),
                "拒绝越界、重复或过长的队伍槽位名单");
        Bytes(DungeonPackets.HellPartyRejected(DungeonSelectionError.Silent), [0, 9, 0, 0], "缺任务拒绝保持原生失败恢复，不发送次数上限0xAD");
        Bytes(DungeonPackets.HellPartyRejected(DungeonSelectionError.GroupMaterials), [0, 27, 0, 0], "缺门票走0x1B提示并复位选图深渊按钮");
        That(InfernoQuestUnlock.Satisfied(10110, new HashSet<int> { 2900 }) &&
            InfernoQuestUnlock.Satisfied(10110, new HashSet<int> { 10110 }) &&
            !InfernoQuestUnlock.Satisfied(10110, new HashSet<int>()) &&
            !InfernoQuestUnlock.Satisfied(10110, new HashSet<int> { 6080 }) &&
            InfernoQuestUnlock.Pairs.All(pair => InfernoQuestUnlock.Satisfied(pair.InfernoQuest, new HashSet<int> { pair.HellQuest })),
            "区域深渊任务视为满足对应时空裂缝外传选图与入场");
    }

    static void OrdinaryPassCore()
    {
        System.Collections.Immutable.ImmutableArray<OrdinaryHellPassCost> Parse(int[] values, int[]? exceptions = null)
        {
            var tokens = new List<PvfToken> { new(3, 1) };
            tokens.AddRange(values.Select(value => new PvfToken(0, value))); tokens.Add(new(3, 2));
            if (exceptions is not null)
            {
                tokens.Add(new(3, 3)); tokens.AddRange(exceptions.Select(value => new PvfToken(0, value))); tokens.Add(new(3, 4));
            }
            return OrdinaryHellPassCost.Parse(tokens, id => id switch
            {
                1 => "[hell freepass item]", 2 => "[/hell freepass item]",
                3 => "[hell freepass exception item]", 4 => "[/hell freepass exception item]", _ => throw new InvalidDataException()
            });
        }
        var parsed = Parse([1001, 1, 1002, 2], [49, 1001]);
        That(parsed.Length == 3 && parsed[0].ExceptionScopes.SequenceEqual([49]) && !parsed[0].AllowsWorldMap(39) &&
            parsed[1] == new OrdinaryHellPassCost(1002, 2) && parsed[2] == new OrdinaryHellPassCost(490009324, 1),
            "保留例外原始二元组，未知物品仍保守拒绝，历史票独立支持一张");
        var scoped = Parse([10161613, 1], [49, 10161613])[0];
        foreach (int world in new[] { 1, 6, 10, 15, 17, 19, 21, 22, 23, 24, 25, 32, 39 })
            That(scoped.AllowsWorldMap(world), "斗鬼仅在已证正范围参与费用选择");
        foreach (int world in new[] { -1, 0, 33, 40, 49, 50, 128 })
            That(!scoped.AllowsWorldMap(world), "未知、哈林及未来world不因编号大小或非49而放行斗鬼");
        That(!Parse([10161613, 1], [50, 10161613])[0].AllowsWorldMap(39), "未知例外声明不套用已证49合同");
        That(!Parse([10161613, 1])[0].AllowsWorldMap(39), "斗鬼缺少已证例外对时不猜测资源适配");
        foreach (int[] unknown in new int[][] { [0, 10161613], [-1, 10161613], [49, 10161613, 50, 10161613] })
            That(!Parse([10161613, 1], unknown)[0].AllowsWorldMap(39),
                "未知零值、负值及混合例外仍可解析但不启用受限券，不升级为全表错误");
        foreach (int[] invalid in new int[][] { [1001], [1001, 0], [1001, 1, 1001, 1] })
            Reject<InvalidDataException>(() => Parse(invalid), "普通通行证拒绝截断、零费用和重复编号，不能免费放行");
        Reject<InvalidDataException>(() => Parse([1001, 1], [49]), "例外二元组不完整时不得忽略其限制");

        var now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
        var pieces = new EpicPieceCatalog("[piece list]\n700001 700002\n[/piece list]");
        const int legacy = OrdinaryHellPassCost.LegacyInvitationPass;
        InventoryItem expired = new(1, new(InventoryListType.Main, 121), new(legacy, ItemKind.Material, 9) { ExpireTime = 1_999_999_999 });
        InventoryItem locked = new(2, new(InventoryListType.Main, 122), new(legacy, ItemKind.Material, 9) { EquipmentLockId = 1 });
        InventoryItem cargo = new(3, new(InventoryListType.PersonalCargo, 0), new(legacy, ItemKind.Material, 9));
        var before = InventorySnapshot.Empty with { Items = [expired, locked, cargo,
            new(4, new(InventoryListType.Main, 123), new(1002, ItemKind.Material, 2)),
            new(5, new(InventoryListType.Main, 124), new(legacy, ItemKind.Material, 3)),
            new(6, new(InventoryListType.Main, 125), new(3330, ItemKind.Material, 30))] };
        OrdinaryHellPassCost[] candidates = [new(legacy, 1), new(1002, 2)];
        var first = HellPartyEntryCost.OrdinaryPass(before, candidates, 39, pieces, now);
        That(first.Ticket == new HellPartyTicket(1002, 2) && first.Plan is { } payment &&
            !payment.After.Items.Any(item => item.Core.ItemId == 1002) &&
            payment.After.Items.Contains(expired) && payment.After.Items.Contains(locked) && payment.After.Items.Contains(cargo) &&
            payment.After.Items.Single(item => item.Core.ItemId == 3330).Core.Count == 30 && before.Items.Length == 6,
            "按实际有效背包槽选择完整通行证费用，不消费过期、锁定、仓库票或邀请函，规划不改原快照");
        var second = HellPartyEntryCost.OrdinaryPass(first.Plan!.After, candidates, 39, pieces, now);
        That(second.Ticket == new HellPartyTicket(legacy, 1) && second.Plan!.After.Items.Single(item => item.Position.Index == 124).Core.Count == 2,
            "前一费用组合耗尽后正常使用下一有效通行证，历史票仅扣一张");
        That(HellPartyEntryCost.OrdinaryPass(before with { Items = [expired, locked, cargo] }, candidates, 39, pieces, now).Plan is null,
            "只有无效或仓库通行证时不能规划免邀请函入场");
    }

    internal static void RunOrdinaryPass(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters, ItemResources items,
        QuestCatalog quests, SkillLearningCatalog skills)
    {
        int checks = Count;
        var growth = global::DfoServer.Testing.SelfTestCatalogs.Growth(pvf, skills);
        var dungeons = global::DfoServer.Testing.SelfTestCatalogs.Dungeons(pvf);
        var rooms = global::DfoServer.Testing.SelfTestCatalogs.Rooms(pvf);
        var area = towns.Areas.Values.First(row => row.Level <= 95 && row.DungeonWorldMap is { } world &&
            towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 291100308));
        var done = baseDone95(area);
        var walk = area.Map(done).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new Location(area.Town, area.Area, checked((ushort)(walk.X + walk.Width / 2)), checked((ushort)(walk.Y + walk.Height / 2)));
        done.Add(6080);
        RunSealRetry(towns, pvf, characters, items, quests, skills, growth, dungeons, rooms, done, position);
        RunLegendPass(towns, pvf, characters, items, quests, skills, growth, dungeons, rooms, done, position);
        foreach (int invitationCount in new[] { 0, 30 })
        {
            var passFixture = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
                done.Order().ToArray(), position: position, items: invitationCount == 0 ? [(490009324, 2)] : [(490009324, 2), (3330, 30)]);
            try
            {
                FormalDungeonReceipt? EnterWithPass() => passFixture.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms,
                    drops: global::DfoServer.Testing.SelfTestCatalogs.MonsterDrops(pvf), items: items.Items, pieces: items.EpicPieces, hellParty: true);
                if (invitationCount != 0)
                {
                    var saved = passFixture.Read();
                    passFixture.Sql("CREATE TRIGGER fail_ordinary_pass AFTER UPDATE ON character_dungeon_state BEGIN SELECT RAISE(ABORT,'ordinary pass rollback'); END");
                    Reject<Microsoft.Data.Sqlite.SqliteException>(() => EnterWithPass(), "通行证费用提交后尝试号写入故障应回滚");
                    That(QuestCompletionRepositoryTests.Same(saved, passFixture.Read()) && passFixture.Session.DungeonSnapshot is null,
                        "普通券、邀请函、疲劳和尝试号一起回滚，不安装半个副本");
                    passFixture.Sql("DROP TRIGGER fail_ordinary_pass");
                }
                var passReceipt = EnterWithPass();
                That(passReceipt is { HellTicket.ItemId: 490009324, HellTicket.Count: 1, LegendTicket: null } &&
                    passFixture.Read().Inventory.Items.Where(item => item.Core.ItemId == 490009324).Sum(item => item.Core.Count) == 1 &&
                    passFixture.Read().Inventory.Items.Where(item => item.Core.ItemId == 3330).Sum(item => item.Core.Count) == invitationCount,
                    "普通深渊无邀请函也可消费一张有效券，同时有邀请函时优先扣券，故障后可正常重试");
            }
            finally
            {
                passFixture.Session.End(); passFixture.Owner.Dispose();
            }
        }
        RunScopedPass(towns, pvf, characters, items, quests, skills);
        Console.WriteLine($"PASS {Count-checks} 普通通行证入场与同事务回滚断言");
    }

    internal static void RunOrdinaryQuestPass(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters, ItemResources items,
        QuestCatalog quests, SkillLearningCatalog skills)
    {
        int checks = Count;
        const int questPass = 8247;
        var template = items.Items.Get(questPass);
        That(template.Kind == ItemKind.Quest, "普通表内8247保持任务物品模板，正常发放不能改造为材料");
        var declared = items.Items.OrdinaryHellPasses();
        int[] expectedQuestIds = [8247, 2682582, 2749403, 2749501, 2749535, 2749911, 10002090, 10002197, 10002586, 490000338];
        That(declared.Length == 65 && declared.All(row => row.Count == 1) && declared.Single(row => row.ItemId == 10161613).ExceptionScopes.SequenceEqual([49]) &&
            declared.Where(row => items.Items.Get(row.ItemId).Kind == ItemKind.Quest).Select(row => row.ItemId).Order().SequenceEqual(expectedQuestIds.Order()),
            "普通目录保留十项任务票、原材料和历史票，斗鬼保留49范围声明");
        var growth = global::DfoServer.Testing.SelfTestCatalogs.Growth(pvf, skills);
        var dungeons = global::DfoServer.Testing.SelfTestCatalogs.Dungeons(pvf);
        var rooms = global::DfoServer.Testing.SelfTestCatalogs.Rooms(pvf);
        var drops = global::DfoServer.Testing.SelfTestCatalogs.MonsterDrops(pvf);
        var area = towns.Areas.Values.First(row => row.Level <= 95 && row.DungeonWorldMap is { } world &&
            towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 291100308));
        var done = baseDone95(area);
        var walk = area.Map(done).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new Location(area.Town, area.Area, checked((ushort)(walk.X + walk.Width / 2)), checked((ushort)(walk.Y + walk.Height / 2)));
        done.Add(6080);
        foreach (int invitationCount in new[] { 0, 30 })
        {
            var fixture = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
                done.Order().ToArray(), position: position, contracts: items.Contracts, fatigueRemaining: 100);
            try
            {
                var now = DateTimeOffset.UtcNow;
                InventoryReward[] rewards = invitationCount == 0 ? [new(questPass, 2)] : [new(questPass, 2), new(3330, invitationCount)];
                var granted = fixture.Session.PlanAndCommitInventory(character => InventoryRewardGrantService.TryGrantBatch(character,
                    rewards, items.Items, items.GoldLimits, items.EpicPieces, now, contracts: items.Contracts), requireTown: true);
                That(granted.Accepted, "任务分类深渊票沿正常模板、发放和库存事务到账");
                var before = fixture.Read();
                var range = ItemSlotBoundService.Range(template.Kind, before.Inventory);
                var actual = before.Inventory.Items.Where(item => item.Core.ItemId == questPass).ToArray();
                That(actual.Length != 0 && actual.Sum(item => item.Core.Count) == 2 &&
                    actual.All(item => item.Core.Kind == ItemKind.Quest && item.Position.List == InventoryListType.Main &&
                        item.Position.Index >= range.Start && item.Position.Index <= range.End && !item.IsExpired(now.ToUnixTimeSeconds())),
                    "正常发放保持真实任务分类槽位和有效数量，不使用夹具材料种票");
                FormalDungeonReceipt? Enter() => fixture.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms,
                    drops: drops, items: items.Items, pieces: items.EpicPieces, hellParty: true);
                if (invitationCount != 0)
                {
                    fixture.Sql("CREATE TRIGGER fail_ordinary_quest_pass AFTER UPDATE ON character_dungeon_state BEGIN SELECT RAISE(ABORT,'ordinary quest pass rollback'); END");
                    Reject<Microsoft.Data.Sqlite.SqliteException>(() => Enter(), "任务票扣费后尝试号写入失败必须回滚");
                    That(QuestCompletionRepositoryTests.Same(before, fixture.Read()) && fixture.Session.DungeonSnapshot is null,
                        "任务票、邀请函、疲劳及角色状态一起回滚，不安装半个副本");
                    fixture.Sql("DROP TRIGGER fail_ordinary_quest_pass");
                }
                var receipt = Enter();
                var after = fixture.Read();
                That(receipt is { HellTicket.ItemId: questPass, HellTicket.Count: 1, LegendTicket: null } &&
                    after.Inventory.Items.Where(item => item.Core.ItemId == questPass).Sum(item => item.Core.Count) == 1 &&
                    after.Inventory.Items.Where(item => item.Core.ItemId == 3330).Sum(item => item.Core.Count) == invitationCount,
                    "正常任务票可独立入场且优先邀请函，失败后公共入场重规划可重试");
            }
            finally
            {
                fixture.Session.End(); fixture.Owner.Dispose();
            }
        }
        Console.WriteLine($"PASS {Count-checks} 表内任务分类普通深渊票正常发放与入场断言");
    }

    internal static void Run(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters, ItemResources items,
        QuestCatalog quests, SkillLearningCatalog skills)
    {
        int checks = Count;
        RunOrdinaryQuestPass(towns, pvf, characters, items, quests, skills);
        LegacyHellDropTests.RunResources(pvf, towns, items);
        var growth = global::DfoServer.Testing.SelfTestCatalogs.Growth(pvf, skills);
        foreach(var pair in InfernoQuestUnlock.Pairs)
            That(quests.Get(pair.InfernoQuest).Prerequisites.SequenceEqual([pair.IntroductionQuest]) &&
                quests.Get(pair.IntroductionQuest).Prerequisites.SequenceEqual([pair.HellQuest]),
                "时空裂缝显示兼容的前半步来自真实任务链，不按编号相邻推算 " + pair.InfernoQuest);
        var dungeons = global::DfoServer.Testing.SelfTestCatalogs.Dungeons(pvf);
        var rooms = global::DfoServer.Testing.SelfTestCatalogs.Rooms(pvf);

        // 实机样本（server.jsonl 里被拒绝的深渊入场请求）：副本 291100308，[4]=4，[7]=1，[16:20]=6114。
        byte[] sample = Convert.FromHexString("94D6591104000001" + "00FFFF" + "0000000000" + "E2170000" + "00" + "00000000");
        That(sample.Length == 25 && DungeonRequests.TryParseSelection(sample, out var request) &&
            request == new DungeonSelectionRequest(291100308, 4, 0, 1, 0, ushort.MaxValue, 0, 0, 6114, 0, 0),
            "深渊派对实机请求样本：25 字节，[7]=1，[4]=4，[16:20]=6114");
        That(DungeonPackets.HellPartyRejected(DungeonSelectionError.NoAvailableDifficulty).SequenceEqual(new byte[] { 0, 0x01, 0, 0 }) &&
            DungeonPackets.SelectionRejected().SequenceEqual(new byte[] { 0, 9, 0, 0 }),
            "深渊派对拒绝包保持 4 字节形状，普通拒绝包不变");

        // 黑暗都市(291100308)：只有无任务连接的普通 maze 带 [hell dungeon]，seal door 地图 313163、房间坐标 (2,2)；任务 maze 不属于深渊派对。
        var definition = dungeons.Get(291100308);
        var hellMazes = definition.Mazes.Where(maze => maze.HellParty is not null).ToArray();
        That(hellMazes.Length == 1 && hellMazes[0].QuestConnectionTokens.Count == 0 &&
            hellMazes[0].HellParty is { MapId: 313163, Room: { X: 2, Y: 2 }, RequiredItemCount: 30 } &&
            definition.Mazes.Where(maze => maze.QuestConnectionTokens.Count != 0).All(maze => maze.HellParty is null),
            "291100308 的深渊房间来自普通 maze 的 [seal door map index]/[seal door pos]，任务 maze 不带深渊房间");
        That(DungeonEntryPlan.TryCreate(dungeons, Character(towns, characters, skills, growth, quests, [], out var probe1), 291100308, 0, 0, out var ordinary, out _,
                quests: quests) && ordinary!.HellParty is null && ordinary.HellPartyMode == 0,
            "普通入场不受影响：HellParty 为空");
        probe1.Dispose();

        // 哈林选图区域：[hell dungeon] 1，[hell quest] 6080。
        var area = towns.Areas.Values.First(row => row.Level <= 95 && row.DungeonWorldMap is { } world &&
            towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 291100308));
        var map = towns.DungeonMaps[area.DungeonWorldMap!.Value];
        That(map.HellDungeon && map.HellQuests.SequenceEqual([6080]),
            "哈林选图区域声明 [hell dungeon] 1 与 [hell quest] 6080");
        That(towns.DungeonMaps.Values.Any(other => !other.HellDungeon) && !towns.DungeonMaps.Values.All(other => other.HellDungeon),
            "并非所有区域都声明深渊派对");

        var done = new HashSet<int>(area.Quests);
        if (area.AnyQuests.Length != 0) done.Add(area.AnyQuests[0]);
        var walk = area.Map(done).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new Location(area.Town, area.Area, checked((ushort)(walk.X + walk.Width / 2)), checked((ushort)(walk.Y + walk.Height / 2)));

        // 未完成 [hell quest] 6080：拒绝，原因带 hell-party-quest-required，不改变会话。
        using (var blocked = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95, done.Order().ToArray(), position: position))
        {
            var before = blocked.Read();
            That(blocked.Session.IncompleteHellQuestMemberSlots().SequenceEqual(new ushort[] { 0 }) &&
                blocked.Read().Revision == before.Revision,
                "未完成区域深渊任务只投影单人槽位0，不补任务或修改角色资产");
            That(blocked.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, hellParty: true) is null &&
                blocked.Session.LastFormalDungeonRejection == "hell-party-quest-required:6080" && blocked.Read().Revision == before.Revision,
                "未完成区域 [hell quest] 时拒绝深渊派对入场（原因 hell-party-quest-required:6080）");
            foreach (var flags in new[] { (Hell: true,Legend: false,Door: false), (Hell: true,Legend: true,Door: false),
                (Hell: true,Legend: false,Door: true), (Hell: false,Legend: false,Door: true) })
                That(blocked.Session.EnterFormalDungeon(291100308,0,4,dungeons,rooms,practice: true,
                    hellParty: flags.Hell,hellLegend: flags.Legend,sealDoor: flags.Door) is null &&
                    blocked.Session.LastFormalDungeonRejection == "practice-mode-conflict" && blocked.Read().Revision == before.Revision,
                    "会话拒绝练习混合普通/传奇深渊或密门，不规划扣票、费用或次数");
        }

        // 已完成 6080：放行。
        done.Add(6080);
        using var fixture = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95, done.Order().ToArray(), position: position, items: [(3330, 30), (3331, 5)]);
        var character = fixture.Read();
        That(fixture.Session.IncompleteHellQuestMemberSlots().Length == 0,
            "已完成普通深渊任务时不列入countA，缺传奇任务不误禁普通深渊按钮");
        That(DungeonEntryPlan.TryCreate(dungeons, character, 291100308, 0, 4, out var plan, out var reason, quests: quests, hellParty: true) &&
            plan!.HellParty is { MapId: 313163, Room: { X: 2, Y: 2 }, RequiredItemCount: 30 } && plan.HellPartyMode == 1 && plan.QuestId == 0 && plan.RouteQuestId == 0 &&
            plan.Maze.HellParty == plan.HellParty && plan.Difficulty == 4,
            "已完成 6080 的角色可规划深渊派对入场：走带深渊房间的普通 maze，questId=0，难度 4 原样保留：" + reason);
        var activeBefore=character.ActiveMainQuests.ToArray();
        That(DungeonEntryPlan.TryCreate(dungeons, character, 291100308, 6114, 4, out var withQuest, out _, quests: quests, hellParty: true) &&
            withQuest is {QuestId:0,RouteQuestId:0,Difficulty:4,HellPartyMode:1} &&
            withQuest.Maze.HellParty==plan!.HellParty && withQuest.Maze.QuestConnectionTokens.Count==0 &&
            character.ActiveMainQuests.SequenceEqual(activeBefore) && fixture.Read().Revision==character.Revision,
            "携带任务参数仍优先深渊普通迷宫，保持请求难度、不伪造接取或改变任务状态");
        That(!DungeonEntryPlan.TryCreate(dungeons, character, 7142, 0, 0, out _, out _, quests: quests, hellParty: true),
            "没有深渊房间声明的副本无法按深渊派对规划（已知映射才放行，未知拒绝）");

        byte[] information = DungeonPackets.Information(plan!);
        That(information.Length == 36 && BinaryPrimitives.ReadUInt32LittleEndian(information) == 291100308 && information[4] == 4 &&
            information[10] == 2 && information[11] == 2 && BinaryPrimitives.ReadUInt16LittleEndian(information.AsSpan(14)) == 1 &&
            information[18] == 0x0B && BinaryPrimitives.ReadUInt32LittleEndian(information.AsSpan(20)) == uint.MaxValue,
            "深渊派对 DUNGEON_INFO：[10,11]=深渊房间坐标，[14..15]=1，[18]=0x0B，seed=FFFFFFFF");
        byte[] normalInfo = DungeonPackets.Information(ordinary!);
        That(normalInfo[10] == byte.MaxValue && normalInfo[11] == byte.MaxValue && normalInfo[14] == 0 && normalInfo[18] == 0,
            "普通入场 DUNGEON_INFO 的深渊字段保持原值");
        byte[] start = DungeonPackets.StartMap(plan!, 123u);
        byte[] normalStart = DungeonPackets.StartMap(ordinary!, 123u);
        That(start[7] == 1 && start[20] == 1 && start[22] == byte.MaxValue && normalStart[7] == 0 && normalStart[20] == 0 && normalStart[22] == byte.MaxValue &&
            start.Length == normalStart.Length,
            "深渊派对 START_MAP：[7]=模式1、fog=1；普通入场保持 0 / FF");

        // 会话级：放行后真正进入副本，收据里保留深渊房间。
        var receipt = fixture.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true);
        That(receipt is not null && receipt.Entry.HellParty is { MapId: 313163, Room: { X: 2, Y: 2 }, RequiredItemCount: 30 } && receipt.Entry.IsOrdinary &&
            fixture.Session.LastFormalDungeonRejection is null,
            "已完成 [hell quest] 时会话放行深渊派对入场，收据带深渊房间");
        // ===== 实验性（#256）深渊房间本体 =====
        // 深渊房间 = [seal door pos] 处的普通房间改用 [seal door map index] 深渊图（柱子 + 固定小怪），不是新增房间。
        // ===== 实验性：入场票（3330 深渊派对邀请函 ×30，来自区域 [item condition] + dgn [hell party required item count]）=====
        That(map.HellItemConditions.SequenceEqual([3330]) && plan!.HellParty!.RequiredItemCount == 30 &&
            HellPartyEntryCost.RequiredCount(plan.HellParty!, 91) == 30 && HellPartyEntryCost.RequiredCount(new DungeonHellPartyRoom(1, new(0, 0)), 91) == 28 &&
            HellPartyEntryCost.RequiredCount(new DungeonHellPartyRoom(1, new(0, 0)), null) == 0,
            "票数：区域 [item condition]=3330；dgn 声明 30 优先，缺声明时按 (40*等级-1800)/100+10（91 级=28），无依据为 0");
        That(receipt!.HellTicket == new HellPartyTicket(3330, 30) && !receipt.HellConsumedSlots.IsDefaultOrEmpty &&
            fixture.Read().Inventory.Items.Where(row => row.Core.ItemId == 3330).Sum(row => row.Core.Count) == 0 &&
            fixture.Read().Inventory.Items.Where(row => row.Core.ItemId == 3331).Sum(row => row.Core.Count) == 5,
            "入场提交时扣掉 30 张 3330 邀请函（背包落库），不碰 3331 材料");
        foreach (int owned in new[] { 0, 29 })
        {
            using var poor = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95, done.Order().ToArray(), position: position,
                items: owned == 0 ? [] : [(3330, owned)]);
            var poorBefore = poor.Read();
            That(poor.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true) is null &&
                poor.Session.LastFormalDungeonRejection == "hell-party-item-required" && poor.Read().Revision == poorBefore.Revision &&
                poor.Read().Inventory.Items.Where(row => row.Core.ItemId == 3330).Sum(row => row.Core.Count) == owned,
                "票不够（" + owned + " 张）：以 hell-party-item-required 拒绝，背包与 revision 不变");
        }
        using (var rich = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95, done.Order().ToArray(), position: position, items: [(3330, 17), (3330, 20)]))
        {
            var richReceipt = rich.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true);
            That(richReceipt is not null && rich.Read().Inventory.Items.Where(row => row.Core.ItemId == 3330).Sum(row => row.Core.Count) == 7,
                "票分散在多格（17+20=37）时跨格扣 30，剩 7");
        }
        RunOrdinaryPass(towns, pvf, characters, items, quests, skills);
        // ===== 时空裂缝（[inferno dungeon]）：整条路线就是深渊场地，没有密门房间可换 =====
        // 地轨中心选图区域声明 [hell dungeon] 1 / [hell quest] 2900 / [item condition] 3330；7539 副本头另带 [inferno quest] 10110。
        var riftArea = towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 7539));
        var riftMap = towns.DungeonMaps[riftArea.DungeonWorldMap!.Value];
        var riftGate = new HashSet<int>(riftArea.Quests);
        var riftDone = new HashSet<int>(riftGate) { 2900, 10110 };
        var riftWalk = riftArea.Map(riftDone).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(riftDone.Contains)).Bounds;
        var riftPosition = new Location(riftArea.Town, riftArea.Area,
            checked((ushort)(riftWalk.X + riftWalk.Width / 2)), checked((ushort)(riftWalk.Y + riftWalk.Height / 2)));
        That(riftMap.HellDungeon && riftMap.HellQuests.SequenceEqual([2900]) && riftMap.HellItemConditions.SequenceEqual([3330]),
            "地轨中心选图区域：[hell dungeon] 1、[hell quest] 2900、[item condition]=3330");
        using (var rift = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
            riftDone.Order().ToArray(), position: riftPosition, items: [(3330, 30), (3331, 1)]))
        {
            var riftReceipt = rift.Session.EnterFormalDungeon(7539, 0, 2, dungeons, rooms, pieces: items.EpicPieces, hellParty: true);
            That(riftReceipt is not null && rift.Session.LastFormalDungeonRejection is null && riftReceipt.Entry.IsInfernoParty &&
                riftReceipt.Entry.HellParty is null && riftReceipt.Entry.Maze.HellParty is null && riftReceipt.Entry.HellPartyMode == 1 &&
                riftReceipt.HellTicket == new HellPartyTicket(3330, 30) && riftReceipt.Entry.StartFatigue == 6 &&
                rift.Read().Inventory.Items.All(row => row.Core.ItemId != 3330) &&
                rift.Read().Inventory.Items.Where(row => row.Core.ItemId == 3331).Sum(row => row.Core.Count) == 1,
                "时空裂缝 7539 入场：扣 30 张 3330、入场一次扣 6 点疲劳、不换密门房间：" + rift.Session.LastFormalDungeonRejection);
            byte[] riftInfo = DungeonPackets.Information(riftReceipt!.Entry);
            byte[] riftStart = DungeonPackets.StartMap(riftReceipt.Entry, 7u);
            That(riftInfo[10] == byte.MaxValue && riftInfo[11] == byte.MaxValue &&
                BinaryPrimitives.ReadUInt16LittleEndian(riftInfo.AsSpan(14)) == 1 && riftInfo[18] == 0x0B &&
                riftStart[7] == 1 && riftStart[20] == 1 && riftStart[22] == byte.MaxValue,
                "时空裂缝 DUNGEON_INFO/START_MAP 带深渊标志，但没有密门坐标（保持 FF）");
        }
        // ===== 时空裂缝「再次挑战」=====
        // 修复前 RetryFormalDungeon 固定按非深渊重开，时空裂缝被自己的准入否掉返回 null，结算页收不到 ACK 就停住，
        // 后续的「选择其他地图」和「回城」也发不出去。这里验证同一条 Run 清完并结算后能按深渊模式重开新尝试。
        var (riftMissions, riftClock) = DungeonBattlePassRegression.Schedule(pvf);
        using (var riftRetry = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
            riftDone.Order().ToArray(), position: riftPosition, items: [(3330, 60)], timeProvider: riftClock))
        {
            DungeonBattlePassRegression.Enable(riftRetry, riftMissions, riftClock);
            var first = riftRetry.Session.EnterFormalDungeon(7539, 0, 2, dungeons, rooms, pieces: items.EpicPieces, hellParty: true)!;
            int riftId = riftRetry.Read().Id;
            That(first.Entry.IsInfernoParty && riftRetry.Read().Inventory.Items.Where(row => row.Core.ItemId == 3330).Sum(row => row.Core.Count) == 30,
                "时空裂缝首次入场扣 30 张邀请函，再次挑战前还留 30 张");
            var riftKills = global::DfoServer.Testing.SelfTestCatalogs.KillExperience(pvf);
            var riftClear = global::DfoServer.Testing.SelfTestCatalogs.ClearExperience(pvf);
            var riftDrops = global::DfoServer.Testing.SelfTestCatalogs.MonsterDrops(pvf);
            // 沿真实拓扑一路清到终点；终点只按 plan.BossMap 认，不按"最后一个房间"猜。
            var riftPath = RiftPath(first.Entry.Maze, first.Entry.StartMap.Position, first.Entry.BossMap.Position);
            That(riftPath.Count > 0 && riftPath[^1] == first.Entry.BossMap.Position, "时空裂缝起点可沿真实连接抵达终点房");
            var riftLoaded = riftRetry.Session.CompleteFormalDungeonLoading()!;
            for (int step = 0; ; step++)
            {
                foreach (var monster in riftLoaded.Monsters.Monsters.Where(row => row.IsBlocking))
                {
                    var death = riftRetry.Session.ObserveFormalDungeonDeath(new(monster.ObjectKey, (ushort)riftId, 0x0111,
                        (ushort)riftId, 600, 3, 0, (uint)monster.CandidateLevel, 504, 620, 3, true, new string('D', 64)),
                        riftKills, growth);
                    That(death.Outcome == DungeonRunOutcome.Accepted && death.Receipt is not null,
                        "时空裂缝逐房静态怪物经正式死亡通道提交");
                    riftLoaded = death.Receipt!;
                }
                if (riftLoaded.Snapshot.CurrentMap.Position == first.Entry.BossMap.Position) break;
                That(step < riftPath.Count, "时空裂缝过房次数不超过真实连接数");
                var target = riftPath[step];
                That(riftRetry.Session.MoveFormalDungeon((byte)target.X, (byte)target.Y) is not null && riftRetry.Read().DungeonState is not null,
                    "清房后沿真实连接过房");
                riftLoaded = riftRetry.Session.CompleteFormalDungeonLoading()!;
            }
            That(riftLoaded.Snapshot.Phase == SinglePlayerDungeonPhase.Settlement, "时空裂缝终点死亡后进入结算阶段");
            var settled = riftRetry.Session.SettleFormalDungeon((ushort)riftId, 99, 99, [1, 2, 3], dungeons, riftClear, growth);
            That(settled.Outcome == DungeonRunOutcome.Accepted && settled.Receipt is not null, "时空裂缝结算提交");
            DungeonBattlePassRegression.FormalClearOnce(riftRetry);
            var afterClear = riftRetry.Read();
            That(riftRetry.Session.SettleFormalDungeon((ushort)riftId, 99, 99, [1, 2, 3], dungeons, riftClear, growth).Outcome == DungeonRunOutcome.Duplicate &&
                QuestCompletionRepositoryTests.Same(afterClear, riftRetry.Read()), "时空裂缝重复报告不重复经验或奖励");
            DungeonBattlePassRegression.FormalClearOnce(riftRetry);
            var settledReceipt = settled.Receipt!;
            var retried = riftRetry.Session.RetryFormalDungeon(settledReceipt, dungeons, rooms, riftDrops, items.Items, items.EpicPieces);
            That(retried is not null && retried.Entry.IsInfernoParty && retried.Entry.HellParty is null &&
                retried.Entry.StartFatigue == 6 && retried.HellTicket == new HellPartyTicket(3330, 30) &&
                retried.Snapshot.Identity.TaskAttempt == settledReceipt.Snapshot.Identity.TaskAttempt + 1 &&
                retried.Snapshot.Identity.InstanceId != settledReceipt.Snapshot.Identity.InstanceId &&
                riftRetry.Read().Inventory.Items.All(row => row.Core.ItemId != 3330),
                "时空裂缝「再次挑战」按深渊模式重开：新尝试号、再扣 30 张邀请函与 6 点疲劳：" + riftRetry.Session.LastFormalDungeonRejection);
        }
        using (var riftByHellQuest = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
            new HashSet<int>(riftGate) { 2900 }.Order().ToArray(), position: riftPosition, items: [(3330, 30)]))
        {
            var riftReceipt = riftByHellQuest.Session.EnterFormalDungeon(7539, 0, 2, dungeons, rooms, pieces: items.EpicPieces, hellParty: true);
            That(riftReceipt is not null && riftByHellQuest.Session.LastFormalDungeonRejection is null &&
                riftReceipt.Entry.IsInfernoParty && riftReceipt.HellTicket == new HellPartyTicket(3330, 30) &&
                riftByHellQuest.Read().CompletedQuests.Contains(2900) && !riftByHellQuest.Read().CompletedQuests.Contains(10110),
                "完成区域 [hell quest] 2900 即满足 7539 选图与 [inferno quest]，不要求已持久化 10110：" +
                riftByHellQuest.Session.LastFormalDungeonRejection);
        }
        using (var riftNoHellQuest = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
            riftGate.Order().ToArray(), position: riftPosition, items: [(3330, 30)]))
        {
            var saved = riftNoHellQuest.Read();
            That(riftNoHellQuest.Session.EnterFormalDungeon(7539, 0, 2, dungeons, rooms, pieces: items.EpicPieces, hellParty: true) is null &&
                riftNoHellQuest.Session.LastFormalDungeonRejection == "selection-quest-required:10110" &&
                QuestCompletionRepositoryTests.Same(saved, riftNoHellQuest.Read()),
                "未完成区域深渊任务时时空裂缝仍按缺少的选图任务拒绝，不扣票也不改角色：" + riftNoHellQuest.Session.LastFormalDungeonRejection);
        }
        using (var riftPoor = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
            riftDone.Order().ToArray(), position: riftPosition, items: [(3330, 29)]))
        {
            var saved = riftPoor.Read();
            That(riftPoor.Session.EnterFormalDungeon(7539, 0, 2, dungeons, rooms, pieces: items.EpicPieces, hellParty: true) is null &&
                riftPoor.Session.LastFormalDungeonRejection == "hell-party-item-required" &&
                riftPoor.Read().Inventory.Items.Where(row => row.Core.ItemId == 3330).Sum(row => row.Core.Count) == 29 &&
                QuestCompletionRepositoryTests.Same(saved, riftPoor.Read()),
                "时空裂缝票不足（29/30）时以 hell-party-item-required 拒绝，背包与 revision 不变");
        }

        // ===== 实验性：密门（[seal door appear rate]）与传奇深渊（[hell dungeon legend]/6081）=====
        That(plan!.HellParty!.AppearRate == 10 && plan.HellParty.LegendMapId == 313169 && plan.HellParty.LegendRequiredCount == 2 &&
            map.HellLegendDungeon && map.HellLegendQuests.SequenceEqual([6081]),
            "黑暗都市：[seal door appear rate]=10、[seal door legend map index]=313169、传奇所需数量 2；区域 [hell legend quest]=6081");
        var legendDone = new HashSet<int>(done) { 6081 };
        using (var legendFixture = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95, legendDone.Order().ToArray(), position: position,
            items: [(3330, 30), (HellPartyEntryCost.LegendStone, 2)]))
        using (var legendBlocked = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95, done.Order().ToArray(), position: position))
        {
            That(legendBlocked.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true, hellLegend: true) is null &&
                legendBlocked.Session.LastFormalDungeonRejection == "hell-party-quest-required:6081",
                "传奇深渊：未完成 [hell legend quest] 6081 时拒绝（hell-party-quest-required:6081）");
            That(legendFixture.Session.BeginDungeonSelection() is not null &&
                legendFixture.Session.PrepareLegendDungeonSelection(dungeons, count => { That(count == 6, "哈林只有六个有传奇深渊资源的候选"); return 2; }) == 291100308 &&
                legendFixture.Session.PrepareLegendDungeonSelection(dungeons, count => throw new InvalidOperationException("重复选图不应重抽")) == 291100308,
                "星空目标从六张普通图抽取，本次选择重复读取保持同一目标");
            var savedLegend = legendFixture.Read();
            That(legendFixture.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true) is null &&
                legendFixture.Session.LastFormalDungeonRejection == "hell-party-legend-selection-mismatch" &&
                QuestCompletionRepositoryTests.Same(savedLegend, legendFixture.Read()), "今日星空目标不能删除匹配标志后按普通深渊少扣灵石");
            var legendReceipt = legendFixture.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true, hellLegend: true);
            That(legendReceipt is not null && legendReceipt.Entry.IsHellLegend && legendReceipt.Entry.HellParty!.MapId == 313169 &&
                legendReceipt.Entry.Maze.MapSpecification!.Single(row => row.Position == new DungeonPoint(2, 2)).Id == 313169 &&
                legendReceipt.HellTicket == new HellPartyTicket(3330, 30) && legendReceipt.LegendTicket == new HellPartyTicket(HellPartyEntryCost.LegendStone, 2) &&
                legendFixture.Read().Inventory.Items.All(row => row.Core.ItemId is not (3330 or HellPartyEntryCost.LegendStone)),
                "星空裂缝按冻结目标进入313169，邀请函与两枚灵石随尝试号一次提交");
        }
        foreach (int stones in new[] { 0, 1, 2 })
        {
            using var shortfall = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
                legendDone.Order().ToArray(), position: position, items: stones == 0 ? [(3330, 30)] :
                    [(3330, stones == 2 ? 29 : 30), (HellPartyEntryCost.LegendStone, stones)]);
            shortfall.Session.BeginDungeonSelection(); shortfall.Session.PrepareLegendDungeonSelection(dungeons, _ => 2);
            var saved = shortfall.Read();
            That(shortfall.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true, hellLegend: true) is null &&
                shortfall.Session.LastFormalDungeonRejection == "hell-party-item-required" && QuestCompletionRepositoryTests.Same(saved, shortfall.Read()),
                "灵石0/1枚或邀请函不足时拒绝，任何费用及尝试号均不改变");
        }
        using (var rollback = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
            legendDone.Order().ToArray(), position: position, items: [(3330, 30), (HellPartyEntryCost.LegendStone, 2)]))
        {
            rollback.Session.BeginDungeonSelection(); rollback.Session.PrepareLegendDungeonSelection(dungeons, _ => 2);
            var saved = rollback.Read();
            rollback.Sql("CREATE TRIGGER fail_hell_entry BEFORE UPDATE ON character_dungeon_state BEGIN SELECT RAISE(ABORT,'test entry rollback'); END");
            Reject<Microsoft.Data.Sqlite.SqliteException>(() => Enter(), "尝试号写入失败应回滚两种入场材料");
            That(QuestCompletionRepositoryTests.Same(saved, rollback.Read()) && rollback.Session.DungeonSnapshot is null &&
                rollback.Session.Phase == SessionPhase.MapSelect, "事务失败不扣邀请函或灵石，也不安装半个实例");
            rollback.Sql("DROP TRIGGER fail_hell_entry");
            That(Enter() is not null, "失败重试沿同一目标正常入场");
            FormalDungeonReceipt? Enter() => rollback.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms,
                pieces: items.EpicPieces, hellParty: true, hellLegend: true);
        }
        using (var sealFixture = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95, baseDone95(area).Order().ToArray(), position: position))
        {
            var sealReceipt = sealFixture.Session.EnterFormalDungeon(291100308, 0, 4, dungeons, rooms, pieces: items.EpicPieces, hellParty: true, sealDoor: true);
            That(sealReceipt is not null && !sealReceipt.Entry.IsHellLegend && sealReceipt.Entry.HellParty is { MapId: 313163 } && sealReceipt.HellTicket is null,
                "密门入场：没有 6080 也没有票，也能进入 313163 深渊房间（最小方案，不扣票）");
        }
        That(rooms.HellParty.Rules.Count >= 4 && rooms.HellParty.RewardRollCount(1) == 8 && rooms.HellParty.RewardRollCount(2) == 6 &&
            rooms.HellParty.RewardRollCount(3) == 4 && rooms.HellParty.RewardRollCount(4) == 0 && DungeonHellPartyCatalog.TierLetter(3) == 'C' &&
            rooms.HellParty.ResolveManualMode(total => total - 1) == 1,
            "etc/hellparty.etc [difficulty]：A/B/C/D 奖励骰 8/6/4/0；95 PVF 只有 A 有手动权重，所以没点名难度时总是 A 档");
        var swapped = plan!.Maze.MapSpecification!.Single(row => row.Position == new DungeonPoint(2, 2));
        var hellMapPath = definition.Mazes.Single(maze => maze.HellParty is not null).HellPartyPath;
        That(hellMapPath is not null && hellMapPath.EndsWith("313163_a_hell.map", StringComparison.Ordinal) &&
            swapped is { Id: 313163, Kind: "map" } && swapped.Path == hellMapPath &&
            ordinary!.Maze.MapSpecification!.Single(row => row.Position == new DungeonPoint(2, 2)).Id != 313163 &&
            plan!.Maze.MapSpecification!.Count == ordinary!.Maze.MapSpecification!.Count,
            "深渊入场计划把 (2,2) 的普通房间换成 313163 深渊图，普通入场不换，房间数不变");
        var hellRoom = rooms.Get(swapped, requirePassiveDefinitions: false);
        That(hellRoom.Monsters.Count == 10 && hellRoom.Monsters.All(row => row.MonsterId == 107002740) &&
            hellRoom.SpecialObjects.Single() is { ObjectId: 30528 } pillar && pillar.Children.Single(child => child.Kind == "[hellparty]").RawValues.Count == 33,
            "313163 深渊图：10 只固定小怪 107002740 + 柱子 30528（[hellparty] 11 组三元组）");
        var waves = rooms.ResolveHellWaves(hellRoom, 1, plan!.BasisLevel, _ => 0);
        That(waves.Count == 4 && waves.Where(row => row.Order == 1).Select(row => (row.GroupId, row.MonsterId)).SequenceEqual([(125, 1050)]) &&
            waves.Where(row => row.Order == 2).Select(row => (row.GroupId, row.MonsterId)).SequenceEqual([(216, 107010514), (216, 107010515), (216, 107010516)]) &&
            waves.All(row => row.Type == 0 && row.Level == plan!.BasisLevel),
            "313163 波次（抽签 0）：第 1 波组 125=怪 1050，第 2 波组 216=三只，普通怪等级=副本基准等级");
        var lastWaves = rooms.ResolveHellWaves(hellRoom, 1, plan!.BasisLevel, total => total - 1);
        That(lastWaves.Where(row => row.Order == 1).All(row => row.GroupId == 128) && lastWaves.Where(row => row.Order == 2).All(row => row.GroupId == 218),
            "波次权重抽签：最大抽签落在每波最后一个候选（组 128 / 218）");
        That(rooms.ResolveHellWaves(rooms.Get(plan.Maze.MapSpecification![0], requirePassiveDefinitions: false), 1, plan!.BasisLevel, _ => 0).Count == 0 &&
            rooms.ResolveHellWaves(hellRoom, 1, null, _ => 0).Count == 0,
            "没有柱子的房间或没有基准等级时不产生波次");
        var hellPlan = DungeonMonsterPlan.FromRoom(hellRoom, character.Id, 1, plan!.BasisLevel).WithHellWaves(waves, character.Id);
        That(!hellPlan.SpecialObjects.Any(actor => actor.Source.ObjectId == 30528 || actor.Source.Children.Any(child => child.Kind == "[hellparty]")),
            "313163 的地图柱子 30528 不进 START_MAP，避免和客户端本地柱子叠成两根");
        That(hellPlan.HellWaves.Count == 4 && hellPlan.HellWaves.Select(row => (int)row.ObjectKey).Distinct().Count() == 4 &&
            hellPlan.HellWaves.All(row => row.ObjectKey > hellPlan.Monsters.Where(monster => monster.HellWave is null).Max(monster => monster.ObjectKey) && row.ObjectKey != character.Id) &&
            hellPlan.HellWaves.Select(row => row.PacketIndex).SequenceEqual([10, 11, 12, 13]) && hellPlan.NextObjectKey == hellPlan.HellWaves.Max(row => row.ObjectKey) + 1,
            "波次怪 object key 接在既有 actor 之后且不撞角色 key，行序号接着普通序号往后排");
        var hellStart = DungeonPackets.StartMap(plan! with { StartMap = swapped }, hellPlan, 5u);
        var noWaveStart = DungeonPackets.StartMap(plan! with { StartMap = swapped }, hellPlan with { HellWaves = [] }, 5u);
        int rowSize = 22, firstWaveRow = 19 + (hellPlan.Monsters.Count(monster => monster.HellWave is null) + hellPlan.SpecialObjects.Count) * rowSize;
        That(hellStart[18] == noWaveStart[18] + 4 && hellStart.Length == noWaveStart.Length + 4 * rowSize &&
            BinaryPrimitives.ReadUInt16LittleEndian(hellStart.AsSpan(firstWaveRow)) == 1 && BinaryPrimitives.ReadUInt32LittleEndian(hellStart.AsSpan(firstWaveRow + 2)) == 10 &&
            BinaryPrimitives.ReadUInt16LittleEndian(hellStart.AsSpan(firstWaveRow + 6)) == hellPlan.HellWaves[0].ObjectKey &&
            BinaryPrimitives.ReadUInt32LittleEndian(hellStart.AsSpan(firstWaveRow + 8)) == 1050 && hellStart[firstWaveRow + 14] == 1 &&
            hellStart[firstWaveRow + 15] == 0xFF && hellStart[firstWaveRow + 16] == 0xFF && hellStart[firstWaveRow + 21] == 0,
            "深渊房间 START_MAP 追加 4 条隐藏模板行（波次号/序号/key/code，flag0=1 flag1=FF）");
        var hellInfo = DungeonPackets.HellPartyMonsterInfo(hellPlan);
        That(hellInfo is not null && hellInfo.Length == 4 + 4 * 8 && BinaryPrimitives.ReadInt32LittleEndian(hellInfo) == 4 &&
            BinaryPrimitives.ReadInt32LittleEndian(hellInfo.AsSpan(4)) == 1050 && BinaryPrimitives.ReadInt32LittleEndian(hellInfo.AsSpan(8)) == plan!.BasisLevel &&
            DungeonPackets.HellPartyMonsterInfo(hellPlan with { HellWaves = [] }) is null,
            "NOTI 679：count + (code, level)，无波次不发");
        var catalogText = DungeonHellPartyCatalog.FromText("[hellparty monster group]\n[group index]\n7\n[group]\n`A` 100 0 101 1 \n[/group]\n[group]\n`B` 200 0 \n[/group]\n[/hellparty monster group]");
        That(catalogText.Entries(7, 'A').SequenceEqual([(100, 0), (101, 1)]) && catalogText.Entries(7, 'B').SequenceEqual([(200, 0)]) && catalogText.Entries(7, 'C').Count == 0 &&
            DungeonHellPartyCatalog.DifficultyKey(1) == 'A' && DungeonHellPartyCatalog.DifficultyKey(2) == 'B' &&
            catalogText.PickWaves([[7, 10, 1, 9, 10, 1, 7, 10, 2]], 1, total => total - 1).SequenceEqual([(1, 7), (2, 7)]) &&
            catalogText.PickWaves([[7, 10, 1]], 3, _ => 0).Count == 1 && catalogText.PickWaves([[7, 10, 1]], 2, _ => 0).Count == 1,
            "hellparty.etc 解析：组号/难度档/entityType；波次只保留有该难度条目的候选");

        // ===== 覆盖枚举：所有选图区域 [hell dungeon] 1 的副本，逐个检查是否有深渊房间且波次可展开 =====
        int hellAreas = 0, optionTotal = 0, covered = 0, uncovered = 0, dungeonsWithHellMaze = 0;
        var coveredMaps = new SortedSet<string>();
        foreach (var hellWorld in towns.DungeonMaps.Values.Where(row => row.HellDungeon && row.Error is null))
        {
            hellAreas++;
            foreach (var option in hellWorld.Options)
            {
                optionTotal++;
                DungeonDefinition? dungeon;
                try { dungeon = dungeons.Get(option.DungeonId); } catch (Exception error) when (error is InvalidDataException or NotSupportedException or KeyNotFoundException) { dungeon = null; }
                var eligible = dungeon?.Mazes.Where(maze => maze.QuestConnectionTokens.Count == 0 && maze.HellParty is not null).ToArray() ?? [];
                if (eligible.Length == 0)
                {
                    uncovered++;
                    string skip = dungeon is null ? "dungeon-unavailable" :
                        InfernoNoSeal(dungeon) ? "inferno-no-seal" : "no-eligible-maze";
                    Console.WriteLine($"HELLENUM uncovered area-map={hellWorld.Id} dungeon={option.DungeonId} reason={skip}");
                    continue;
                }
                dungeonsWithHellMaze++;
                foreach (var maze in eligible)
                {
                    var hell = maze.HellParty!;
                    var spec = maze.MapSpecification!.Single(row => row.Position == hell.Room);
                    var swappedMap = spec with { Id = hell.MapId, Path = maze.HellPartyPath! };
                    var hellMapRoom = rooms.Get(swappedMap, requirePassiveDefinitions: false);
                    var mazeWaves = rooms.ResolveHellWaves(hellMapRoom, 1, dungeon!.BasisLevel, _ => 0);
                    bool conflict = maze.Starts[0] == hell.Room || maze.Bosses.Any(boss => boss == hell.Room);
                    if (!conflict && mazeWaves.Count > 0) { covered++; coveredMaps.Add($"{option.DungeonId}:{hell.MapId}@{hell.Room.X},{hell.Room.Y}"); }
                    else { uncovered++; Console.WriteLine($"HELLENUM uncovered dungeon={option.DungeonId} map={hell.MapId} conflict={conflict} waves={mazeWaves.Count}"); }
                }
            }
        }
        Console.WriteLine($"HELLENUM areas={hellAreas} options={optionTotal} dungeons-with-hell-maze={dungeonsWithHellMaze} covered-mazes={covered} uncovered={uncovered}");
        Console.WriteLine("HELLENUM covered: " + string.Join(" ", coveredMaps));
        That(covered > 0 && coveredMaps.Contains("291100308:313163@2,2"), "枚举：至少覆盖黑暗都市 291100308 的深渊房间");
        That(coveredMaps.Contains("77:60064@3,1") && coveredMaps.Contains("92:60056@1,2") && coveredMaps.Contains("104:60070@2,1"),
            "枚举：迷之觉悟 77 / 雾都 92 / 格兰迪 104 的密门深渊房间可展开");
        foreach (int inferno in new[] { 7191, 7527, 7528, 7529, 7530, 7531, 7532, 7533, 7534, 7535, 7539, 7540, 7541, 7542 })
        {
            var infernoDungeon = dungeons.Get(inferno);
            byte infernoDifficulty = infernoDungeon.TryGetDesignatedDifficulty(out byte designated) ? designated : (byte)0;
            bool infernoPlan = DungeonEntryPlan.TryCreate(dungeons, character, (uint)inferno, 0, infernoDifficulty,
                out var infernoEntry, out var infernoReason, quests: quests, hellParty: true, draw: _ => 0);
            if (inferno == 7191)
            {
                That(InfernoNoSeal(infernoDungeon) && infernoDungeon.Mazes.All(maze => maze.HellParty is null) &&
                    infernoPlan && infernoReason == "resource-plan-ready",
                    "超星空不伪造seal door房间，使用独立加权路线：" + inferno + "/" + infernoReason);
                continue;
            }
            That(InfernoNoSeal(infernoDungeon) && infernoDungeon.IsInfernoDungeon && !infernoDungeon.IsCosmoDungeon &&
                infernoDungeon.Mazes.All(maze => maze.HellParty is null) && infernoDungeon.HellPartyItemCount > 0 && infernoPlan &&
                infernoEntry!.IsInfernoParty && infernoEntry.HellParty is null && infernoEntry.HellPartyMode == 1 &&
                infernoEntry.StartFatigue == 6 && infernoEntry.Maze.HellParty is null && infernoEntry.QuestId == 0,
                "时空裂缝按深渊派对模式进入自己的无密门路线（不伪造seal door房间）：" + inferno + "/" + infernoReason);
            That(!DungeonEntryPlan.TryCreate(dungeons, character, (uint)inferno, 0, infernoDifficulty,
                out _, out var plainReason, quests: quests),
                "时空裂缝不接受普通入场（[select dungeon normal disable] 1）：" + inferno + "/" + plainReason);
        }
        That(dungeons.Get(7539) is { IsInfernoDungeon: true, HellPartyItemCount: 30, InfernoQuestId: 10110 } &&
            !dungeons.Get(7191).IsInfernoDungeon && !dungeons.Get(291100308).IsInfernoDungeon,
            "7539 时空裂缝：邀请函 30 张、前置任务 [inferno quest]=10110；超星空与普通深渊副本不按时空裂缝处理");

        // 同一副本有多个深渊 maze（291100319：313166 / 313173，同在 (3,0)）：按抽签选其一，不再按“有歧义”拒绝。
        var multi = dungeons.Get(291100319).Mazes.Where(maze => maze.QuestConnectionTokens.Count == 0 && maze.HellParty is not null).ToArray();
        That(multi.Length >= 2 && multi.Select(maze => maze.HellParty!.MapId).Distinct().Order().SequenceEqual([313166, 313173]), "291100319 有多个带深渊房间的普通 maze，深渊图为 313166 / 313173（" + multi.Length + " 个）");
        var multiMaps = new List<int>();
        foreach (int pick in new[] { 0, 1 })
        {
            bool made = DungeonEntryPlan.TryCreate(dungeons, character, 291100319, 0, 0, out var multiPlan, out var multiReason, quests: quests, draw: _ => pick, hellParty: true);
            That(made, "291100319 深渊入场计划（抽签 " + pick + "）：" + multiReason);
            multiMaps.Add(multiPlan!.HellParty!.MapId);
            That(multiPlan.Maze.MapSpecification!.Single(row => row.Position == multiPlan.HellParty.Room).Id == multiPlan.HellParty.MapId, "291100319 深渊房间已替换");
        }
        That(multiMaps.Distinct().Count() == 2 || multi.Length > 2, "291100319 抽签 0/1 选中不同的深渊 maze（" + string.Join(",", multiMaps) + "）");

        var consciousness = dungeons.Get(77);
        That(consciousness.Mazes[0] is { ResourceError: null, Starts.Count: 2, Bosses.Count: 2, HellParty: { MapId: 60064, Room: { X: 3, Y: 1 } } } maze77 &&
            maze77.StaticTopology.Supported && maze77.MapSpecification!.Count(row => row.Position == new DungeonPoint(4, 0) || row.Position == new DungeonPoint(0, 3)) == 2,
            "迷之觉悟 maze0：同格 map+boss last-wins 后仍解析密门 60064@(3,1)，拓扑可走");
        var haze = dungeons.Get(92);
        That(haze.Mazes.Count(maze => maze.QuestConnectionTokens.Count == 0 && maze.HellParty is { MapId: 60056, Room: { X: 1, Y: 2 } }) >= 1 &&
            haze.Mazes[0].Starts.Count == 2 && haze.Mazes[0].Bosses.Count == 1 && haze.Mazes[0].StaticTopology.Supported,
            "雾都 maze0：两个起点一个 Boss，密门 60056@(1,2)");
        var grandine = dungeons.Get(104);
        That(grandine.Mazes[0] is { ResourceError: null, Starts.Count: 1, Bosses.Count: 1, HellParty: { MapId: 60070, Room: { X: 2, Y: 1 } } } &&
            grandine.Mazes[0].StaticTopology.Supported,
            "格兰迪发电站 maze0：密门 60070@(2,1)");
        foreach (var (dungeonId, mapId, objectId) in new (uint, int, int)[] { (77, 60064, 16012), (92, 60056, 30519), (104, 60070, 30528), (291100319, 313166, 30528) })
        {
            byte difficulty = OrdinaryDifficulty(dungeons.Get(checked((int)dungeonId)));
            That(DungeonEntryPlan.TryCreate(dungeons, character, dungeonId, 0, difficulty, out var namedPlan, out var namedReason, quests: quests,
                draw: dungeonId == 291100319 ? _ => 0 : null, hellParty: true) &&
                namedPlan!.HellParty is { } namedHell && namedHell.MapId == mapId,
                dungeonId + " 深渊入场计划：" + namedReason);
            var namedRoom = rooms.Get(namedPlan!.Maze.MapSpecification!.Single(row => row.Position == namedPlan.HellParty!.Room), requirePassiveDefinitions: false);
            var namedWaves = rooms.ResolveHellWaves(namedRoom, 1, namedPlan.BasisLevel, _ => 0);
            var namedMonsters = DungeonMonsterPlan.FromRoom(namedRoom, character.Id, 1, namedPlan.BasisLevel).WithHellWaves(namedWaves, character.Id);
            That(namedRoom.SpecialObjects.Any(parent => parent.ObjectId == objectId && parent.Children.Any(child => child.Kind == "[hellparty]")) &&
                namedWaves.Count > 0 &&
                !namedMonsters.SpecialObjects.Any(actor => actor.Source.Children.Any(child => child.Kind == "[hellparty]")) &&
                namedMonsters.HellWaves.Count == namedWaves.Count &&
                DungeonPackets.HellPartyMonsterInfo(namedMonsters) is { Length: > 4 } namedInfo &&
                BinaryPrimitives.ReadInt32LittleEndian(namedInfo) == namedWaves.Select(wave => wave.MonsterId).Distinct().Count(),
                dungeonId + " 深渊图 " + mapId + "：地图柱子 " + objectId + " 不进 START_MAP，波次/679 仍在（waves=" + namedWaves.Count + "）");
        }

        // ===== 波次怪死亡只登记：不进 Monsters，不影响清房/存活列表 =====
        var runMap = new DungeonMap("boss", new(0, 0), 99, "map/hell-wave.map");
        var runMaze = new DungeonMaze(0, 1, 1, "fixture", [runMap.Position], [runMap.Position], [runMap], []);
        var runRoom = new DungeonRoomDefinition(runMap, [new(1, [1, 0, 20, 100, 100, 0, 1, 1], "[fixed]", "[normal]", "monster/fixture.mob")], [], []);
        var wavePlan = DungeonMonsterPlan.FromRoom(runRoom, 99, 10).WithHellWaves([new(1, 125, 1050, 20, 0, 0, 0), new(2, 216, 107010514, 20, 0, 0, 0)], 99);
        var waveEntry = new DungeonEntryPlan(99, 0, 3, 3145, 0, 0, runMaze, runMap, runMap);
        That(SinglePlayerDungeonRun.TryCreate(waveEntry, 1, 100, new([wavePlan], []), new HellWaveAuthority(), out var waveRun, out var waveReason),
            "带波次的房间计划可建 Run（入场重校验只比较 Monsters）：" + waveReason);
        waveRun!.CompleteLoading(waveRun.Snapshot.Identity, Guid.NewGuid());
        // 实验性：波次怪是真实敌对怪——进入 Monsters、阻挡清房、各自有 object key，掉落/经验走普通怪流水线。
        var waveMonsters = wavePlan.Monsters.Where(monster => monster.HellWave is not null).ToArray();
        That(waveMonsters.Length == 2 && waveMonsters.All(monster => monster.IsBlocking && monster.CanReportDeath && monster.Source is not null && monster.SpawnType == 0) &&
            waveMonsters.Select(monster => monster.ObjectKey).SequenceEqual(wavePlan.HellWaves.Select(wave => wave.ObjectKey)) &&
            waveRun.Snapshot.LivingMonsters.OrderBy(key => key).SequenceEqual(new ushort[] { 10 }.Concat(wavePlan.HellWaves.Select(wave => wave.ObjectKey)).Order()) &&
            waveRun.Phase == SinglePlayerDungeonPhase.Dungeon,
            "波次怪成为阻挡型真实怪，进入 Run 的存活列表（不再只是登记）");
        var rewardPlan = DungeonMonsterPlan.FromRoom(runRoom, 99, 10).WithHellWaves(
            [new(1, 125, 1050, 20, 0, 0, 0), new(2, 216, 107010514, 20, 0, 0, 0), new(2, 216, 107010515, 20, 0, 0, 0)], 99, rewardRolls: 8);
        That(rewardPlan.Monsters.Where(monster => monster.HellRewardRolls == 8).Select(monster => monster.MonsterId).SequenceEqual([107010514, 107010515]) &&
            !waveRun.IsLastLivingHellWaveMember(wavePlan.HellWaves[0].ObjectKey) &&
            waveRun.IsLastLivingHellWaveMember(wavePlan.HellWaves[1].ObjectKey) && !waveRun.IsLastLivingHellWaveMember(10) &&
            DungeonHellRewardPolicy.EpicFragmentRolls(1, 0) == 6 && DungeonHellRewardPolicy.EpicFragmentRolls(2, 4) == 10 && DungeonHellRewardPolicy.EpicFragmentRolls(1, 9) == 11 &&
            DungeonMonsterPlan.FromRoom(runRoom, 99, 10).WithHellWaves([new(1, 125, 1050, 20, 0, 0, 0)], 99, rewardRolls: 8).Monsters.Single(monster => monster.HellWave is not null).HellRewardRolls == 8 &&
            DungeonMonsterPlan.FromRoom(runRoom, 99, 10).WithHellWaves([new(1, 125, 1050, 20, 0, 0, 0)], 99).Monsters.All(monster => monster.HellRewardRolls == 0),
            "只有最后一波带 hellparty 奖励骰；单独一波就是最后一波，rewardRolls=0（D 档）时没有");
        var hellRules = DungeonHellDropRules.TryLoad(pvf);
        var plaza = global::DfoServer.Testing.SelfTestCatalogs.Dungeons(pvf).Get(310);
        var plazaRange = hellRules!.GradeRange(plaza.BasisLevel!.Value)!.Value;
        var plazaPool = items.DungeonDropItems.EquipmentLevelPool(plazaRange.Minimum, plazaRange.Maximum, 4);
        That(plaza.BasisLevel == 90 && plazaRange == (84, 92) &&
            items.Items.Get(100340441) is { MinimumLevel: 80, Grade: 86 } &&
            plazaPool.Entries.All(row => row.Template.Id != 100340441) &&
            plazaPool.Entries.Select(row => row.Template.MinimumLevel).Distinct().Order().SequenceEqual(new byte[] { 85, 90 }),
            "时间广场真实PVF深渊史诗候选为85/90级，排除截图80级grade86辅助装备");

        // 稀有度阈值按当前PVF原文独立切分后核对：截到百万分母、前缀单调，末档必为分母；不写死某一版资源的具体档位。
        int[] RawRarityRow(int row)
        {
            string text = pvf.ReadText(DungeonHellDropRules.Path);
            int start = text.IndexOf("[basis of rarity dicision]", StringComparison.OrdinalIgnoreCase);
            int end = start < 0 ? -1 : text.IndexOf('[', start + 1);
            if (start < 0 || end < 0) return [];
            int[] tokens = text[(start + "[basis of rarity dicision]".Length)..end]
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            if (tokens.Length < 1 + (row + 1) * 7) return [];
            int[] expected = tokens[(1 + row * 7)..(1 + (row + 1) * 7)];
            for (int i = 0; i < expected.Length; i++)
                expected[i] = Math.Max(Math.Min(expected[i], DungeonRarityThresholds.Denominator), i == 0 ? 0 : expected[i - 1]);
            return expected;
        }
        That(hellRules is not null && hellRules.Rate(91, 1) == 875 && hellRules.Rate(50, 4) == 1000 && hellRules.Rate(10, 1) == 0 &&
            hellRules.Rarity(1) is { Length: 7 } rarityA && rarityA.SequenceEqual(RawRarityRow(0)) && rarityA[6] == DungeonRarityThresholds.Denominator &&
            hellRules.Rarity(2) is { Length: 7 } rarityB && rarityB.SequenceEqual(RawRarityRow(1)) &&
            rarityB.Zip(rarityB.Skip(1)).All(pair => pair.Second >= pair.First) && rarityB[6] == DungeonRarityThresholds.Denominator &&
            hellRules.GradeRange(90) == (84, 92),
            "etc/itemdropinfo_monster_hell.etc：概率875/1000/0、稀有度归一到百万抽样且保持有效分布、90级装备区间[84,92]");        Console.WriteLine("HellPartyEntryTests: " + (Count - checks) + " checks");
    }

    // 从起点沿真实连接走到终点的房间序列（不含起点，末项是终点房）。
    internal static IReadOnlyList<DungeonPoint> RiftPath(DungeonMaze maze, DungeonPoint start, DungeonPoint boss)
    {
        var previous = new Dictionary<DungeonPoint, DungeonPoint?> { [start] = null };
        var queue = new Queue<DungeonPoint>();
        queue.Enqueue(start);
        while (queue.Count > 0 && !previous.ContainsKey(boss))
        {
            var point = queue.Dequeue();
            foreach (var link in maze.StaticTopology.Links ?? [])
            {
                DungeonPoint? adjacent = link.First == point ? link.Second : link.Second == point ? link.First : null;
                if (adjacent is not { } next || previous.ContainsKey(next)) continue;
                previous.Add(next, point);
                queue.Enqueue(next);
            }
        }
        var reversed = new List<DungeonPoint>();
        for (DungeonPoint? cursor = boss; cursor is { } current && current != start;)
        {
            reversed.Add(current);
            cursor = previous.TryGetValue(current, out var parent) ? parent : null;
        }
        reversed.Reverse();
        return reversed;
    }

    static bool InfernoNoSeal(DungeonDefinition dungeon) =>
        dungeon.RawSections.TakeWhile(section => section.Tag != "maze info")
            .Any(section => section.Tag == "hell dungeon" && section.Tokens is [{ Type: 0, Value: 1 }]) &&
        dungeon.Mazes.Where(maze => maze.QuestConnectionTokens.Count == 0).All(maze => maze.HellParty is null);

    static byte OrdinaryDifficulty(DungeonDefinition dungeon) =>
        Enumerable.Range(0, 5).Select(value => (byte)value).First(value => dungeon.AllowsDifficulty(value, false));

    static HashSet<int> baseDone95(DfoServer.GameWorld.Towns.TownArea area)
    {
        var result = new HashSet<int>(area.Quests);
        if (area.AnyQuests.Length != 0) result.Add(area.AnyQuests[0]);
        return result;
    }

    sealed class HellWaveAuthority : DungeonCombatAuthority { }

    static Character Character(TownCatalog towns, CharacterCatalog characters, SkillLearningCatalog skills,
        CharacterGrowthCatalog growth, QuestCatalog quests, int[] completed, out QuestSceneTests.Fixture fixture)
    {
        fixture = new(towns, characters, skills, growth, quests, false, 95, completed);
        return fixture.Read();
    }
}
