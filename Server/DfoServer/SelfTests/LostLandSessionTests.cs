using static DfoServer.Testing.TestCheck;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Quests;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using PvfLib;

namespace DfoServer;

internal static class LostLandSessionTests
{
    public static void Run(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters, ItemCatalog items)
    {
        int checks = Count;
        var time = new LostLandTestClock();
        var dungeons = SelfTestCatalogs.Dungeons(pvf);
        var rooms = SelfTestCatalogs.Rooms(pvf);
        VerifyWhirlwindSources(pvf,rooms);
        VerifyRescueSources(pvf,rooms);
        VerifyCrevasseSources(pvf,rooms);
        VerifyLabGateSources(pvf,rooms);
        foreach (var (point, mapId, path, monster) in new (DungeonPoint, int, string, int)[]
        {
            (new(7, 8), 11219, "forgotten_land_hiden/forgotten_land_hiden6.map", 69700),
            (new(2, 9), 38045, "lost_land/distraction_forest/38045(0,3)hidden.map", 69701),
            (new(6, 1), 38000, "lost_land/snowflower_mountain/38000(0,0)boss.map", 69702),
            (new(1, 2), 38062, "lost_land/disappeared_town/38062(0,0)hidden.map", 69703),
            (new(1, 1), 11232, "forgotten_land_jungle_h/forgotten_land_jungle_h4.map", 69704),
            (new(6, 9), 38047, "lost_land/distraction_forest/38047(4,3)hidden.map", 69708)
        })
        {
            var room = rooms.Get(new("map", point, mapId, "map/" + path));
            var warp = rooms.WithLostLandWarps(room).LostLandWarps.SingleOrDefault(row => row.ObjectId == 18185);
            That(warp is { Destination: { X: 7, Y: 0 }, PlayerX: 446, PlayerY: 237 } &&
                warp.RequiredDeadMonsterId == monster, "镇塔护卫死亡ACT生成通往最终房的传送门：" + mapId);
        }
        foreach (var (id, path, objectId, destination) in new[]
        {
            (38030, "38030(0,0)normal.map", 37052, new DungeonPoint(3, 9)),
            (38040, "38040(0,2)normal.map", 37053, new DungeonPoint(5, 9))
        })
        {
            var map = new DungeonMap("normal", new(0, 0), id, "map/lost_land/distraction_forest/" + path);
            var warp = rooms.WithLostLandWarps(rooms.Get(map)).LostLandWarps.Single(row => row.ObjectId == objectId);
            That(warp.Destination == destination, "纠纷之森只接纳两扇真实守卫门的35格传送规则");
        }
        var incounts = DungeonIncountCatalog.Load(pvf);
        using var f = new QuestSceneTests.Fixture(towns, characters, SelfTestCatalogs.SkillLearning(pvf),
            SelfTestCatalogs.Growth(pvf), SelfTestCatalogs.Quests(pvf), false, level: 95, job: 4,
            completed: [3156], position: new(40, 0, 845, 155), timeProvider: time, incounts: incounts);
        var session = f.Session;
        That(Enter() is null && session.LastFormalDungeonRejection == "lost-land-selection-mismatch", "直接16不能绕过乔安选择身份");
        That(session.BeginDungeonSelection() is not null, "乔安建立本角色本次选图身份");
        string before = State();
        f.Sql("CREATE TRIGGER lost_land_entry_failure BEFORE UPDATE ON character_dungeon_state BEGIN SELECT RAISE(ABORT,'lost land entry rollback'); END");
        bool failed = false;
        try { Enter(); } catch (SqliteException) { failed = true; }
        That(failed && State() == before && session.DungeonSnapshot is null && session.Phase == SessionPhase.MapSelect,
            $"入场SQL失败回滚角色、次数、尝试号和对象key，不安装半个正式实例：failed={failed},before={before},after={State()},phase={session.Phase},reason={session.LastFormalDungeonRejection}");
        f.Sql("DROP TRIGGER lost_land_entry_failure");
        var entered = Enter();
        That(entered is { Entry.LostLand: not null, Entry.Maze.StaticTopology.Rooms.Count: 87, Entry.Maze.StaticTopology.Links.Count: 81 },
            "匹配PVF整条87房正式资源准备成功，保留81条普通连接");
        string installed = State();
        That(Enter() is null && State() == installed && Convert.ToInt64(f.Query("SELECT daily_used FROM character_dungeon_incount WHERE dungeon=4000")) == 1,
            "重复16不再次扣次或递增尝试，沿既有角色次数事务扣一次");
        time.Advance(TimeSpan.FromHours(1));
        var loaded = session.CompleteFormalDungeonLoading()!;
        var revision = session.PlanAndCommitInventory(character => new(true, 0,
            new InventoryPlan(character.Inventory, character.Inventory with { Gold = character.Inventory.Gold + 1 }, "test_lost_land_revision")),
            requireTown: false, requiredPhase: SessionPhase.Dungeon);
        That(revision.Accepted && !session.CanPublishFormalDungeon(loaded), "正常资产提交使旧加载快照失效");
        var timer = session.StartedLostLandTimer(loaded) ?? throw new InvalidOperationException("资产revision变化后计时任务身份丢失");
        That(loaded.LostLandStarted && timer.Remaining.TotalSeconds == LostLandAdmission.InitialSeconds && timer.OpaqueValue == 1200 &&
            session.CompleteFormalDungeonLoading() is null, "首次37才启动1800秒，重复37不成功或重置");
        That(session.TickLostLandTimer(timer) is { Expired: false } && session.Phase == SessionPhase.Dungeon,
            "提前计时唤醒不结束实例");
        var originalKeys = loaded.Snapshot.LivingMonsters.ToArray();
        string beforeMove = State();
        That(loaded.Snapshot.CurrentMap.Id == 11200 &&
            loaded.Monsters.Monsters.Any(monster => monster.IsBlocking && originalKeys.Contains(monster.ObjectKey)),
            "真实起点保留尚未击杀的阻塞怪，换房不用空房夹具替代");
        var sea = session.MoveFormalDungeon(7,9);
        That(sea is { Snapshot.CurrentMap.Id: 11214, Snapshot.MapPayload: DungeonMapPayload.Build } && State() == beforeMove,
            "真实港口的水旋风可到达海域，沿原入场账本只扣一次");
        That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false }, "水旋风转场不重新启动时钟");
        var seaKeys = sea!.Snapshot.LivingMonsters.ToArray();
        That(session.MoveFormalDungeon(8,6) is null && session.MoveFormalDungeon(0,6) is null,
            "海域不能借其他源房的传送声明或无关目标换房");
        var fromSea = session.MoveFormalDungeon(9,6);
        That(fromSea is { Snapshot.CurrentMap.Id: 11200, Snapshot.MapPayload: DungeonMapPayload.Cached } &&
            fromSea.Snapshot.LivingMonsters.SequenceEqual(originalKeys) && State() == beforeMove,
            "海域水旋风返回港口仍沿原缓存保留怪物key和次数");
        session.CompleteFormalDungeonLoading();
        That(session.MoveFormalDungeon(7,9) is { Snapshot.MapPayload: DungeonMapPayload.Cached } cachedSea &&
            cachedSea.Snapshot.LivingMonsters.SequenceEqual(seaKeys), "再次使用水旋风保留海域原演员");
        session.CompleteFormalDungeonLoading();
        session.MoveFormalDungeon(9,6); session.CompleteFormalDungeonLoading();
        time.Advance(TimeSpan.FromSeconds(100));
        var moved = session.MoveFormalDungeon(8, 6);
        That(moved is { Snapshot.CurrentMap.Id: 11251, Snapshot.MapPayload: DungeonMapPayload.Build } && State() == beforeMove,
            "真实首房有活怪时可向左进入11251，不重复提交次数、尝试号和对象key");
        That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false }, "邻房加载不重复启动计时");
        var secondKeys = moved!.Snapshot.LivingMonsters.ToArray();
        That(moved.Monsters.Room.LostLandWarps.Select(warp => warp.Destination).OrderBy(point => point.X).ThenBy(point => point.Y)
            .SequenceEqual(new DungeonPoint[] { new(0,6),new(1,6),new(1,7) }), "真实第二房只从三个无条件ACT取得传送目标");
        foreach (var (target,id) in new (DungeonPoint,int)[] { (new(1,7),11206),(new(1,6),11205),(new(0,6),11252),(new(8,7),11202) })
        {
            var destination = session.MoveFormalDungeon((byte)target.X,(byte)target.Y);
            That(destination is not null && destination.Snapshot.CurrentMap.Id == id && State() == beforeMove,
                "第二房无条件传送及向下普通门均只推进原实例，不改变入场账本");
            That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false }, "传送目标加载不重启时钟");
            var back = session.MoveFormalDungeon(8,6);
            That(back is { Snapshot.CurrentMap.Id: 11251, Snapshot.MapPayload: DungeonMapPayload.Cached } &&
                back.Snapshot.LivingMonsters.SequenceEqual(secondKeys), "传送回访保持第二房全部原怪物key");
            session.CompleteFormalDungeonLoading();
        }
        var returned = session.MoveFormalDungeon(9, 6);
        That(returned is { Snapshot.CurrentMap.Id: 11200, Snapshot.MapPayload: DungeonMapPayload.Cached } &&
            returned.Snapshot.LivingMonsters.SequenceEqual(originalKeys), "真实往返沿原缓存保留起点全部存活怪物key");
        That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false } &&
            session.TickLostLandTimer(timer) is { Expired: false, Remaining.TotalSeconds: LostLandAdmission.InitialSeconds - 100 }, "往返加载不重发启动事实或重置1800秒总时限");
        // 按实收路线抵达铁笼房；返程仍是本地救援ACT发起的导航，不代替机关或战斗确认。
        foreach (var (target,id) in new (DungeonPoint,int)[]
            { (new(8,6),11251),(new(8,7),11202),(new(0,9),11209),(new(0,8),11212),(new(1,8),11213),(new(1,9),11211) })
        {
            That(session.MoveFormalDungeon((byte)target.X,(byte)target.Y) is { } step && step.Snapshot.CurrentMap.Id == id,
                "实际救援路线的普通门和已有传送均沿原实例抵达公主房");
            session.CompleteFormalDungeonLoading();
        }
        var rescued = session.MoveFormalDungeon(9,6);
        That(rescued is { Snapshot.CurrentMap.Id: 11200, Snapshot.MapPayload: DungeonMapPayload.Cached } &&
            rescued.Snapshot.LivingMonsters.SequenceEqual(originalKeys) && State() == beforeMove,
            "公主返程沿精确救援链回到起始缓存，不重扣次数或清除原怪物");
        That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false } &&
            session.TickLostLandTimer(timer) is { Expired: false, Remaining.TotalSeconds: LostLandAdmission.InitialSeconds - 100 },
            "救援返程不重启1800秒时钟");
        That(session.MoveFormalDungeon(7,5) is null, "起点不能直接进入雪山隐藏格");
        foreach (var (x,y) in new (byte,byte)[]
        {
            (8,6),(8,7),(7,7),(6,7),(6,6),(5,6),(5,5),(6,5),(6,4),(7,4),(8,4),(8,3),(8,2),(7,2),(6,2)
        })
        {
            That(session.MoveFormalDungeon(x,y) is not null, "雪山来路沿已证双向普通门推进原实例");
            That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false }, "雪山来路加载不重启1800秒");
        }
        var snow = session.DungeonSnapshot!;
        var snowWarp = snow.CurrentMap.Id == 38006
            ? rooms.WithLostLandWarps(rooms.Get(snow.CurrentMap)).LostLandWarps.SingleOrDefault(warp => warp.ObjectId == 52915)
            : null;
        That(snow.CurrentMap.Id == 38006 && snowWarp is { Destination: { X: 7, Y: 5 }, PlayerX: 927, PlayerY: 442, MoveParameter: 0 },
            "来路终点是源房MAP38006，并冻结52915到(7,5)的裂缝资格");
        That(session.MoveFormalDungeon(6,2) is null && session.MoveFormalDungeon(0,0) is null && State() == beforeMove,
            "源房同格和未声明目标拒绝，且不改入场账本");
        var crevasse = session.MoveFormalDungeon(7,5);
        That(crevasse is { Snapshot.CurrentMap.Id: 38020, Snapshot.MapPayload: DungeonMapPayload.Build } && State() == beforeMove,
            "裂缝进入MAP38020，不重扣次数或改写资产");
        That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false } &&
            session.TickLostLandTimer(timer) is { Expired: false, Remaining.TotalSeconds: LostLandAdmission.InitialSeconds - 100 },
            "裂缝加载不重启1800秒");
        var crevasseKeys = crevasse!.Snapshot.LivingMonsters.ToArray();
        foreach (var (x,y) in new (byte,byte)[] { (8,5),(9,1),(8,1),(8,2),(7,2) })
        {
            That(session.MoveFormalDungeon(x,y) is not null, "裂缝回源沿已证普通门和既有无条件ACT");
            session.CompleteFormalDungeonLoading();
        }
        var snowHome = session.MoveFormalDungeon(6,2);
        That(snowHome is { Snapshot.CurrentMap.Id: 38006, Snapshot.MapPayload: DungeonMapPayload.Cached } && State() == beforeMove,
            "回源复用MAP38006缓存，不重扣次数");
        session.CompleteFormalDungeonLoading();
        var crevasseAgain = session.MoveFormalDungeon(7,5);
        That(crevasseAgain is { Snapshot.CurrentMap.Id: 38020, Snapshot.MapPayload: DungeonMapPayload.Cached } &&
            crevasseAgain.Snapshot.LivingMonsters.SequenceEqual(crevasseKeys) && State() == beforeMove,
            "再次进入隐藏房沿原缓存保留怪物key");
        That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false }, "隐藏房回访不重启时钟");
        time.Advance(TimeSpan.FromSeconds(LostLandAdmission.InitialSeconds - 100));
        var expired = session.TickLostLandTimer(timer)!;
        That(expired.Expired && session.DungeonSnapshot!.Phase == SinglePlayerDungeonPhase.TimedOut &&
            !session.CanPublishLostLandTimer(timer) && session.CanPublishLostLandTimer(expired), "到期冻结原Run并使开始通知失效");
        That(session.ReturnFromExpiredLostLand(expired) is { Character.Position.Town: 40, Character.Position.Area: 0 } &&
            session.Phase == SessionPhase.Town && session.DungeonSnapshot is null &&
            session.ReturnFromExpiredLostLand(expired) is null && session.ReturnFromFormalDungeon() is null,
            "自然到期沿原回城一次退出，重复到期和42不重复保存");
        That(Convert.ToInt64(f.Query("SELECT count(*) FROM character_dungeon_settlement_receipts")) == 0,
            "限时退出不借普通结算产生奖励回执");
        session.BeginDungeonSelection();
        That(Enter() is null && session.LastFormalDungeonRejection == "dungeon-incount-exhausted",
            "资源每日一次用尽后仍拒绝再入场，计时退出不恢复次数");
        time.Now = time.Now.AddDays(1);
        That(session.BeginDungeonSelection() is not null && Enter() is not null, "次日新选择可创建独立新实例");
        var second = session.CompleteFormalDungeonLoading()!;
        var secondTimer = session.StartedLostLandTimer(second)!;
        That(session.TickLostLandTimer(timer) is null && session.ReturnFromExpiredLostLand(expired) is null &&
            session.CanPublishLostLandTimer(secondTimer), "旧实例回调不得结束新实例");
        That(session.ReturnFromFormalDungeon() is not null && session.TickLostLandTimer(secondTimer) is null,
            "主动退出使原计时回调失效");
        time.Now = time.Now.AddDays(1);
        session.BeginDungeonSelection(); Enter();
        var thirdTimer = session.StartedLostLandTimer(session.CompleteFormalDungeonLoading()!)!;
        session.ReturnToRoster();
        That(session.TickLostLandTimer(thirdTimer) is null && !session.CanPublishLostLandTimer(thirdTimer), "换角使旧计时失效");
        VerifyAcceptedQuestEntry(towns, pvf, characters, incounts, dungeons, rooms);
        VerifyLabGateAndCapsuleSession(towns, pvf, characters, incounts, dungeons, rooms, items);
        Console.WriteLine($"PASS {Count - checks} 遗忘之地正式Session次数事务、1800秒和退出生命周期断言（非客户端验收）");

        FormalDungeonReceipt? Enter() => session.EnterFormalDungeon(4000, 0, 0, dungeons, rooms);
        string State() => $"{f.Query("SELECT printf('%d|%d|%d',c.revision,s.last_attempt,s.next_object_key) FROM characters c JOIN character_dungeon_state s ON s.character_id=c.id")};" +
            $"{f.Query("SELECT coalesce(sum(daily_used),0) FROM character_dungeon_incount WHERE dungeon=4000")};" +
            $"{f.Query("SELECT coalesce(sum(used),0) FROM account_dungeon_incount WHERE dungeon=4000")}";
    }

    static void VerifyAcceptedQuestEntry(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters,
        DungeonIncountCatalog incounts, DungeonCatalog dungeons, DungeonRoomCatalog rooms)
    {
        var quests = SelfTestCatalogs.Quests(pvf);
        var acceptance = Guid.NewGuid();
        var seeking = quests.Get(13613);
        var active = new ActiveMainQuest(0, 13613, 1) { AcceptanceId = acceptance };
        var seeker = new Character(7, 0, "LostLandQuest", 0, new(40, 0, 845, 155), null)
            { Level = 95, Job = 4, CompletedQuests = [13601, 3156], ActiveMainQuests = [active] };
        That(DungeonEntryPlan.TryCreate(dungeons, seeker, 4000, 13613, 0, out var planned, out var reason, quest: seeking, quests: quests) &&
            planned is { LostLand: not null, IsOrdinaryHunt: true, QuestId: 13613, RouteQuestId: 0, Difficulty: 0 } &&
            planned.QuestAcceptanceId == acceptance,
            "已接取13613沿普通迷宫进入遗忘之地：" + reason);
        var hunt = quests.Get(13602);
        var huntActive = new ActiveMainQuest(0, 13602, QuestHuntProgress.Initial(hunt)) { AcceptanceId = Guid.NewGuid() };
        That(DungeonEntryPlan.TryCreate(dungeons, seeker with { ActiveMainQuests = [huntActive] }, 4000, 13602, 0, out var hunted, out var huntReason,
                quest: hunt, quests: quests) &&
            hunted is { LostLand: not null, IsOrdinaryHunt: true, QuestId: 13602 },
            "已接取13602猎杀沿同一入口进入：" + huntReason);
        var meet = quests.Get(13609);
        var meetActive = new ActiveMainQuest(0, 13609, 1) { AcceptanceId = Guid.NewGuid() };
        That(DungeonEntryPlan.TryCreate(dungeons, seeker with { ActiveMainQuests = [meetActive] }, 4000, 13609, 0, out var met, out var meetReason,
                quest: meet, quests: quests) &&
            met is { LostLand: not null, IsOrdinaryHunt: true, QuestId: 13609 },
            "已接取13609会面沿同一入口进入：" + meetReason);
        var other = quests.Get(6084);
        var otherActive = new ActiveMainQuest(0, 6084, QuestHuntProgress.Initial(other)) { AcceptanceId = Guid.NewGuid() };
        That(!DungeonEntryPlan.TryCreate(dungeons, seeker with { ActiveMainQuests = [otherActive] }, 4000, 6084, 0, out _, out var otherReason,
                quest: other, quests: quests) && otherReason == "lost-land-mode-unsupported",
            "未声明4000的任务不能进入遗忘之地：" + otherReason);

        using var fixture = new QuestSceneTests.Fixture(towns, characters, SelfTestCatalogs.SkillLearning(pvf),
            SelfTestCatalogs.Growth(pvf), quests, false, level: 95, job: 4,
            completed: [3156], position: new(40, 0, 845, 155), incounts: incounts);
        fixture.Sql("INSERT INTO character_completed_quests(character_id,quest_id,daily_period,answer) SELECT id,13601,0,NULL FROM characters");
        fixture.Sql($"INSERT INTO character_active_main_quests(character_id,slot,quest_id,condition_state,acceptance_id) SELECT id,5,13613,1,'{acceptance:N}' FROM characters");
        fixture.Session.ReturnToRoster();
        fixture.Session.Select(0, resumeTown: true);
        fixture.Session.MarkReady();
        That(fixture.Session.EnterFormalDungeon(4000, 13613, 0, dungeons, rooms) is null &&
            fixture.Session.LastFormalDungeonRejection == "lost-land-selection-mismatch",
            "接取后直接16仍不能绕过乔安选图");
        That(fixture.Session.BeginDungeonSelection() is not null, "接取13613后乔安仍能打开选图");
        var entered = fixture.Session.EnterFormalDungeon(4000, 13613, 0, dungeons, rooms);
        That(entered is { Entry.LostLand: not null, Entry.IsOrdinaryHunt: true, Entry.QuestId: 13613, Entry.RouteQuestId: 0 } &&
            entered.Entry.QuestAcceptanceId == acceptance,
            "选图后携带13613可以进入遗忘之地：" + fixture.Session.LastFormalDungeonRejection);
    }

    static void VerifyRescueSources(PvfArchive pvf, DungeonRoomCatalog rooms)
    {
        var objects = DungeonRoomCatalog.ParsePassiveDirectory(pvf.ReadTokens("passiveobject/passiveobject.lst"),pvf.ResolveString);
        var room = rooms.Get(new("map",new(1,9),11211,"map/forgotten_land/downroom3.map"));
        int ordinal = room.PassiveObjects.ToList().FindIndex(source => source.ObjectId == 37073);
        var warp = DungeonLostLandRescue.Read(ordinal,room,objects,pvf.ReadTokens,pvf.ResolveString);
        var frozen = rooms.WithLostLandWarps(room).LostLandWarps.Single(candidate => candidate.ObjectId == 37073);
        That(warp is not null && warp.ObjectOrdinal == ordinal && warp.ObjectId == 37073 &&
            warp.Destination == new DungeonPoint(9,6) && warp.PlayerX == 376 && warp.PlayerY == 320 && warp.MoveParameter == 0 &&
            warp.SourceChain.Count == 4 && warp.SourceChain.Contains(objects[37073]) && warp.SourceChain.Contains(objects[37080]) &&
            frozen.Destination == warp.Destination && frozen.ActionPath == warp.ActionPath && frozen.SourceChain.SequenceEqual(warp.SourceChain),
            "真实公主房连接实际公主、铁笼、基本动作及救援返程，并由原房间目录冻结资格");
        var files = warp!.SourceChain.ToDictionary(file => file,file => (IReadOnlyList<PvfToken>)pvf.ReadTokens(file));
        foreach (string file in warp.SourceChain)
            That(DungeonLostLandRescue.Read(ordinal,room,objects,
                candidate => candidate == file ? [] : files[candidate],pvf.ResolveString) is null,
                "救援链中任一实际OBJ或ACT缺失都不能授予返程导航");
        foreach (string file in warp.SourceChain.Where(file => file.EndsWith(".act",StringComparison.Ordinal)))
            That(DungeonLostLandRescue.Read(ordinal,room,objects,
                candidate => candidate == file ? files[candidate].Append(new PvfToken(0,1)).ToArray() : files[candidate],pvf.ResolveString) is null,
                "救援ACT附加未知条件或行为不能借用返程导航");
        var cage = room.PassiveObjects.Single(source => source.ObjectId == 37080);
        foreach (var sources in new[]
        {
            room.PassiveObjects.Where(source => source.ObjectId != 37080).ToArray(),
            room.PassiveObjects.Append(cage).ToArray(),
            room.PassiveObjects.Select(source => source == cage ? source with { Path = objects[37074] } : source).ToArray(),
            room.PassiveObjects.Select(source => source.ObjectId == 37073 ? source with { Path = objects[37074] } : source).ToArray()
        })
            That(DungeonLostLandRescue.Read(ordinal,room with { PassiveObjects = sources },objects,pvf.ReadTokens,pvf.ResolveString) is null,
                "缺少铁笼、歧义铁笼或实际OBJ引用不符均不能取得救援链资格");
        string basic = warp.SourceChain.Single(file => file.EndsWith("/basic.act",StringComparison.Ordinal));
        var wrongIndex = files[basic].ToArray();
        wrongIndex[45] = new(0,1);
        That(DungeonLostLandRescue.Read(ordinal,room,objects,
            candidate => candidate == basic ? wrongIndex : files[candidate],pvf.ResolveString) is null,
            "基本动作切换到不存在的自定义索引时不能取得救援返程资格");
    }

    static void VerifyCrevasseSources(PvfArchive pvf, DungeonRoomCatalog rooms)
    {
        var objects = DungeonRoomCatalog.ParsePassiveDirectory(pvf.ReadTokens("passiveobject/passiveobject.lst"),pvf.ResolveString);
        var room = rooms.Get(new("map",new(6,2),38006,"map/lost_land/snowflower_mountain/38006(1,1)normal.map"));
        int ordinal = room.PassiveObjects.ToList().FindIndex(source => source.ObjectId == 52915);
        var source = room.PassiveObjects[ordinal];
        var warp = DungeonLostLandCrevasse.Read(ordinal,source,objects,pvf.ReadTokens,pvf.ResolveString);
        string[] chain =
        [
            objects[52915],
            DungeonLostLandWarpRules.Action(objects[52915],"Action/Crevasse_Basic.act")!,
            objects[52914],
            objects[52886],
            DungeonLostLandWarpRules.Action(objects[52886],"Action/Crevasse_Basic.act")!,
            DungeonLostLandWarpRules.Action(objects[52886],"Action/Etc_Crevasse_1.act")!,
            DungeonLostLandWarpRules.Action(objects[52886],"Action/Etc_Crevasse_3.act")!,
            DungeonLostLandWarpRules.Action(objects[52886],"Action/Etc_Crevasse_0.act")!,
            DungeonLostLandWarpRules.Action(objects[52886],"Action/Etc_Crevasse_2.act")!
        ];
        var frozen = rooms.WithLostLandWarps(room).LostLandWarps.Single(candidate => candidate.ObjectId == 52915);
        That(warp is not null && warp.ObjectId == 52915 && warp.Destination == new DungeonPoint(7,5) &&
            warp.PlayerX == 927 && warp.PlayerY == 442 && warp.MoveParameter == 0 &&
            warp.SourceChain.SequenceEqual(chain) && frozen.Destination == warp.Destination &&
            frozen.PlayerX == warp.PlayerX && frozen.PlayerY == warp.PlayerY &&
            frozen.MoveParameter == warp.MoveParameter && frozen.ActionPath == warp.ActionPath &&
            frozen.SourceChain.SequenceEqual(warp.SourceChain),
            "真实雪山源房连接52915生成器、冰原、裂缝及昼夜MOVE，并由原房间目录冻结同一资格");
        var files = warp!.SourceChain.ToDictionary(file => file,file => (IReadOnlyList<PvfToken>)pvf.ReadTokens(file));
        foreach (string file in warp.SourceChain)
            That(DungeonLostLandCrevasse.Read(ordinal,source,objects,
                candidate => candidate == file ? [] : files[candidate],pvf.ResolveString) is null,
                "裂缝链中任一实际OBJ或ACT缺失都不能授予导航");
        foreach (string file in warp.SourceChain.Where(file => file.EndsWith(".act",StringComparison.Ordinal)))
            That(DungeonLostLandCrevasse.Read(ordinal,source,objects,
                candidate => candidate == file ? files[candidate].Append(new PvfToken(0,1)).ToArray() : files[candidate],pvf.ResolveString) is null,
                "裂缝ACT附加未知条件或行为不能借用导航");
        That(DungeonLostLandCrevasse.Read(ordinal,source with { ObjectId = 52914 },objects,pvf.ReadTokens,pvf.ResolveString) is null,
            "错误物件编号不能取得裂缝资格");
        var mapped = objects.ToDictionary(pair => pair.Key,pair => pair.Value);
        mapped[52915] = objects[52886];
        That(DungeonLostLandCrevasse.Read(ordinal,source,mapped,pvf.ReadTokens,pvf.ResolveString) is null,
            "目录索引与地图实际引用不符不能取得裂缝资格");
        string basic = chain[4];
        var wrongCustom = files[basic].ToArray();
        int custom = Array.FindIndex(wrongCustom,token => token.Type == 3 &&
            pvf.ResolveString(token.Value).Equals("[custom]",StringComparison.OrdinalIgnoreCase));
        wrongCustom[custom + 1] = new(0,4);
        That(DungeonLostLandCrevasse.Read(ordinal,source,objects,
            candidate => candidate == basic ? wrongCustom : files[candidate],pvf.ResolveString) is null,
            "基本动作的自定义索引不符时不能取得裂缝资格");
    }

    static void VerifyWhirlwindSources(PvfArchive pvf,DungeonRoomCatalog rooms)
    {
        var objects = DungeonRoomCatalog.ParsePassiveDirectory(pvf.ReadTokens("passiveobject/passiveobject.lst"),pvf.ResolveString);
        foreach (var (id,path,point,objectId,target) in new (int,string,DungeonPoint,int,DungeonPoint)[]
        {
            (11200,"map/forgotten_land/forgotten_land_1.map",new(9,6),37074,new(7,9)),
            (11214,"map/forgotten_land_hiden/forgotten_land_hiden1.map",new(7,9),37077,new(9,6))
        })
        {
            var room = rooms.Get(new("map",point,id,path));
            int ordinal = room.PassiveObjects.ToList().FindIndex(source => source.ObjectId == objectId);
            var source = room.PassiveObjects[ordinal];
            var warp = DungeonLostLandWhirlwind.Read(ordinal,source,objects,pvf.ReadTokens,pvf.ResolveString);
            That(warp is not null && warp.ObjectOrdinal == ordinal && warp.ObjectId == objectId &&
                warp.Destination == target && warp.MoveParameter == 550 &&
                warp.SourceChain.Contains(source.Path!) && warp.SourceChain.Contains(objects[objectId+1]) &&
                warp.SourceChain.Contains(objects[objectId+2]) && warp.SourceChain.Contains(warp.ActionPath),
                "真实去返旋风必须完整连接实际NPC、施法、两级生成、起始、传送和销毁资源");
            var files = warp!.SourceChain.ToDictionary(file => file,file => (IReadOnlyList<PvfToken>)pvf.ReadTokens(file));
            foreach (string file in warp.SourceChain)
                That(DungeonLostLandWhirlwind.Read(ordinal,source,objects,
                    candidate => candidate == file ? [] : files[candidate],pvf.ResolveString) is null,
                    "链中任一OBJ或ACT缺失均不得授予水旋风导航");
            foreach (string file in warp.SourceChain.Where(file => file.EndsWith(".act",StringComparison.Ordinal)))
                That(DungeonLostLandWhirlwind.Read(ordinal,source,objects,
                    candidate => candidate == file ? files[candidate].Append(new PvfToken(0,1)).ToArray() : files[candidate],pvf.ResolveString) is null,
                    "链中任一ACT附加未知条件或动作均不得授予水旋风导航");
            That(DungeonLostLandWhirlwind.Read(ordinal,source with { Path = objects[37073] },objects,pvf.ReadTokens,pvf.ResolveString) is null,
                "只报NPC编号而实际物件引用不符不能借用旋风链");
        }
    }

    static void VerifyLabGateSources(PvfArchive pvf, DungeonRoomCatalog rooms)
    {
        var objects = DungeonRoomCatalog.ParsePassiveDirectory(pvf.ReadTokens("passiveobject/passiveobject.lst"), pvf.ResolveString);
        var room38056 = rooms.Get(new("map", new(3, 4), 38056, "map/lost_land/disappeared_town/38056(2,1)hidden_normal.map"));
        int gateOrd = room38056.PassiveObjects.ToList().FindIndex(source => source.ObjectId == 37066);
        var gateWarp = DungeonLostLandLabGate.Read(gateOrd, room38056, objects, pvf.ReadTokens, pvf.ResolveString);
        string[] gateChain =
        [
            objects[37066],
            DungeonLostLandWarpRules.Action(objects[37066], "action/basic22.act")!,
            objects[37208],
            objects[37209],
            objects[37210],
            objects[37207],
            DungeonLostLandWarpRules.Action(objects[37207], "Action/CityHallGate.act")!,
            DungeonLostLandWarpRules.Action(objects[37207], "Action/CityHallGateOpen.act")!,
            DungeonLostLandWarpRules.Action(objects[37207], "Action/CityHallGateClose.act")!,
            DungeonLostLandWarpRules.Action(objects[37207], "Action/CityHallGateOpened.act")!
        ];
        var frozenGate = rooms.WithLostLandWarps(room38056).LostLandWarps.Single(candidate => candidate.ObjectId == 37066);
        That(gateWarp is not null && gateWarp.ObjectId == 37066 && gateWarp.Destination == new DungeonPoint(1, 2) &&
            gateWarp.PlayerX == 1276 && gateWarp.PlayerY == 243 && gateWarp.MoveParameter == 0 &&
            gateWarp.RequiredDeadMonsterId is null && gateWarp.SourceChain.SequenceEqual(gateChain) &&
            frozenGate.Destination == gateWarp.Destination && frozenGate.SourceChain.SequenceEqual(gateWarp.SourceChain),
            "消失的村庄MAP38056完整冻结37066与密码大门37207及转轮37208-37210");
        var gateFiles = gateWarp!.SourceChain.ToDictionary(file => file, file => (IReadOnlyList<PvfToken>)pvf.ReadTokens(file));
        foreach (string file in gateWarp.SourceChain)
            That(DungeonLostLandLabGate.Read(gateOrd, room38056, objects,
                candidate => candidate == file ? [] : gateFiles[candidate], pvf.ResolveString) is null,
                "密码门链中任一OBJ或ACT缺失都不能授予导航");
        foreach (string file in gateWarp.SourceChain.Where(file => file.EndsWith(".act", StringComparison.Ordinal)))
            That(DungeonLostLandLabGate.Read(gateOrd, room38056, objects,
                candidate => candidate == file ? gateFiles[candidate].Append(new PvfToken(0, 1)).ToArray() : gateFiles[candidate], pvf.ResolveString) is null,
                "密码门ACT附加未知条件不能授予导航");
        foreach (int requiredObj in new[] { 37207, 37208, 37209, 37210 })
        {
            var missing = room38056 with
            {
                PassiveObjects = Array.AsReadOnly(room38056.PassiveObjects.Where(row => row.ObjectId != requiredObj).ToArray())
            };
            int missingOrd = missing.PassiveObjects.ToList().FindIndex(row => row.ObjectId == 37066);
            That(DungeonLostLandLabGate.Read(missingOrd, missing, objects, pvf.ReadTokens, pvf.ResolveString) is null,
                $"缺失开关转轮或门主体 {requiredObj} 时拒绝开放37066");
            var dup = room38056.PassiveObjects.First(row => row.ObjectId == requiredObj);
            var duplicated = room38056 with { PassiveObjects = Array.AsReadOnly(room38056.PassiveObjects.Append(dup).ToArray()) };
            That(DungeonLostLandLabGate.Read(gateOrd, duplicated, objects, pvf.ReadTokens, pvf.ResolveString) is null,
                $"重复摆放开关或门主体 {requiredObj} 时拒绝开放37066");
        }
        var wrongMap = objects.ToDictionary(pair => pair.Key, pair => pair.Value);
        wrongMap[37066] = objects[37070];
        That(DungeonLostLandLabGate.Read(gateOrd, room38056, wrongMap, pvf.ReadTokens, pvf.ResolveString) is null,
            "目录索引与37066实际路径不符不能授予导航");

        var room38062 = rooms.Get(new("boss", new(1, 2), 38062, "map/lost_land/disappeared_town/38062(0,0)hidden.map"));
        int secretOrd = room38062.PassiveObjects.ToList().FindIndex(source => source.ObjectId == 37250);
        var secretWarp = DungeonLostLandLabGate.Read(secretOrd, room38062, objects, pvf.ReadTokens, pvf.ResolveString);
        var frozenSecret = rooms.WithLostLandWarps(room38062).LostLandWarps.Single(candidate => candidate.ObjectId == 37250);
        That(secretWarp is not null && secretWarp.ObjectId == 37250 && secretWarp.Destination == new DungeonPoint(0, 2) &&
            secretWarp.PlayerX == 416 && secretWarp.PlayerY == 276 && secretWarp.MoveParameter == 0 &&
            secretWarp.RequiredDeadMonsterId == 69660 && frozenSecret.RequiredDeadMonsterId == 69660 &&
            frozenSecret.SourceChain.SequenceEqual(secretWarp.SourceChain),
            "Boss房MAP38062冻结37250密室门到(0,2)并绑定怪物69660死亡条件");
        var secretFiles = secretWarp!.SourceChain.ToDictionary(file => file, file => (IReadOnlyList<PvfToken>)pvf.ReadTokens(file));
        foreach (string file in secretWarp.SourceChain)
            That(DungeonLostLandLabGate.Read(secretOrd, room38062, objects,
                candidate => candidate == file ? [] : secretFiles[candidate], pvf.ResolveString) is null,
                "密室门链任一文件缺失都不能授予导航");
        foreach (string file in secretWarp.SourceChain.Where(file => file.EndsWith(".act", StringComparison.Ordinal)))
            That(DungeonLostLandLabGate.Read(secretOrd, room38062, objects,
                candidate => candidate == file ? secretFiles[candidate].Append(new PvfToken(0, 1)).ToArray() : secretFiles[candidate], pvf.ResolveString) is null,
                "密室门ACT附加未知token不能授予导航");
        var noBossRoom = room38062 with
        {
            Monsters = Array.AsReadOnly(room38062.Monsters.Where(row => row.MonsterId != 69660).ToArray())
        };
        That(DungeonLostLandLabGate.Read(secretOrd, noBossRoom, objects, pvf.ReadTokens, pvf.ResolveString) is null,
            "房间不含69660怪物时不开放37250密室门");
    }

    static void VerifyLabGateAndCapsuleSession(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters,
        DungeonIncountCatalog incounts, DungeonCatalog dungeons, DungeonRoomCatalog rooms, ItemCatalog items)
    {
        var skills = SelfTestCatalogs.SkillLearning(pvf);
        var growth = SelfTestCatalogs.Growth(pvf, skills);
        var kills = SelfTestCatalogs.KillExperience(pvf);
        var clock = new LostLandTestClock();
        foreach (var (itemId, expected) in new (int Id, int[] Args)[]
        {
            (10093342, [9, 6, 300, 270, 0]),
            (10093343, [6, 7, 720, 230, 0]),
            (10093344, [5, 5, 200, 250, 0]),
            (10093345, [4, 5, 900, 260, 0]),
            (10093346, [4, 2, 830, 360, 0])
        })
        {
            var def = items.ActionConsumable(itemId);
            That(def is { Label: "[move map]", CoolTime: 60000, CoolGroup: 3, AllowedDungeons: { } allowed } &&
                def.Parameters.SequenceEqual(expected) && allowed.SetEquals(new uint[] { 4000 }) && def.AllowsDungeon(4000),
                $"真实PVF瞬移胶囊 {itemId} 按[move map] 5参数、60秒分组冷却3与副本4000装配");
        }

        var slot65 = new InventorySlot(InventoryListType.Main, 65);
        var slot66 = new InventorySlot(InventoryListType.Main, 66);
        using var f = new QuestSceneTests.Fixture(towns, characters, skills, growth, SelfTestCatalogs.Quests(pvf), false,
            level: 95, job: 4, completed: [3156], position: new(40, 0, 845, 155), timeProvider: clock, incounts: incounts,
            itemCatalog: items,
            inventorySetup: character => new(character.Inventory, character.Inventory with
            {
                Items = character.Inventory.Items
                    .Add(new(0, slot65, InventoryRewardGrantService.Create(items.Get(10093345), 2, utcNow: clock.GetUtcNow(), shopExpiration: true) with { ExpireTime = 0 }))
                    .Add(new(0, slot66, InventoryRewardGrantService.Create(items.Get(10093342), 2, utcNow: clock.GetUtcNow(), shopExpiration: true) with { ExpireTime = 0 }))
            }, "test_seed_lostland_capsules"));
        var session = f.Session;
        That(session.UseLostLandMoveMapConsumable(slot65, 9, 6, items, clock) is { Inventory.Accepted: false, Move: null } &&
            f.Read().Inventory.Find(slot65)?.Core.Count == 2,
            "城镇阶段禁止使用遗忘之地瞬移胶囊且不扣件");

        session.BeginDungeonSelection();
        var entered = session.EnterFormalDungeon(4000, 0, 0, dungeons, rooms)!;
        var loaded = session.CompleteFormalDungeonLoading()!;
        var timer = session.StartedLostLandTimer(loaded)!;
        var startKeys = loaded.Snapshot.LivingMonsters.ToArray();

        That(session.UseLostLandMoveMapConsumable(slot65, 4, 5, items, clock) is { Inventory.Accepted: false, Move: null } &&
            session.UseLostLandMoveMapConsumable(slot66, 9, 6, items, clock) is { Inventory.Accepted: false, Move: null } &&
            f.Read().Inventory.Find(slot65)?.Core.Count == 2 && f.Read().Inventory.Find(slot66)?.Core.Count == 2,
            "来源格不匹配或目标即当前房时拒绝瞬移胶囊并保留原数量");

        f.Sql("CREATE TRIGGER cap_abort BEFORE INSERT ON inventory_audit_log WHEN NEW.action_name='action_consumable_source' BEGIN SELECT RAISE(ABORT,'cap rollback'); END");
        TestCheck.Reject<SqliteException>(() => session.UseLostLandMoveMapConsumable(slot65, 9, 6, items, clock),
            "瞬移胶囊审计SQL失败抛出异常");
        That(f.Read().Inventory.Find(slot65)?.Core.Count == 2 &&
            session.DungeonSnapshot?.CurrentMap is { Position: { X: 9, Y: 6 }, Id: 11200 } &&
            session.Phase == SessionPhase.Dungeon,
            "SQL失败完整回滚胶囊库存、冷却与当前房间");
        f.Sql("DROP TRIGGER cap_abort");

        var teleported = session.UseLostLandMoveMapConsumable(slot65, 9, 6, items, clock);
        That(teleported.Inventory.Accepted && teleported.Inventory.Receipt is { } capReceipt &&
            session.CanPublishInventory(capReceipt) &&
            teleported.Move is { Snapshot.CurrentMap: { Position: { X: 4, Y: 5 }, Id: 38061 }, Snapshot.MapPayload: DungeonMapPayload.Build } move45 &&
            session.CanPublishFormalDungeon(move45) &&
            f.Read().Inventory.Find(slot65)?.Core.Count == 1 &&
            f.Read().Inventory.ConsumableStates.Any(state => state.Kind == ConsumableStateKind.Cooldown && state.CoolGroup == 3),
            "起始房使用10093345扣1件、写入组3冷却并将Receipt相位同步为Loading后发布38061");
        That(session.CompleteFormalDungeonLoading() is { LostLandStarted: false } &&
            Convert.ToInt64(f.Query("SELECT daily_used FROM character_dungeon_incount WHERE dungeon=4000")) == 1,
            "胶囊传送加载不重置1800秒计时或不重扣入场次数");
        That(session.UseLostLandMoveMapConsumable(slot66, 4, 5, items, clock) is { Inventory.Accepted: false, Move: null },
            "60秒分组冷却期内禁止再用其他瞬移胶囊");

        foreach (var (x, y, mapId) in new (byte, byte, int)[] { (4, 4, 38057), (3, 4, 38056) })
        {
            var step = session.MoveFormalDungeon(x, y);
            That(step is { Snapshot.CurrentMap.Id: var id } && id == mapId, $"沿普通门走到消失的村庄 ({x},{y}) -> {mapId}");
            session.CompleteFormalDungeonLoading();
        }
        var bossRoom = session.MoveFormalDungeon(1, 2);
        That(bossRoom is { Snapshot.CurrentMap: { Position: { X: 1, Y: 2 }, Id: 38062 }, Snapshot.MapPayload: DungeonMapPayload.Build },
            "消失的村庄37066经密码门整条链进入Boss房MAP38062");
        var loadedBoss = session.CompleteFormalDungeonLoading()!;
        That(session.MoveFormalDungeon(0, 2) is null, "69660莫罗博士存活时禁止CMD45进入密室(0,2)");

        var moreau = loadedBoss.Monsters.Monsters.Single(monster => monster.MonsterId == 69660 && monster.CanReportDeath);
        var killed = session.ObserveFormalDungeonDeath(FormalDungeonSessionTests.Observation(loadedBoss, moreau), kills, growth);
        That(killed.Outcome == DungeonRunOutcome.Accepted && killed.ClearFact is null && session.Phase == SessionPhase.Dungeon,
            "遗忘之地击杀69660仅确认怪物死亡，不触发普通结算");
        var secretRoom = session.MoveFormalDungeon(0, 2);
        That(secretRoom is { Snapshot.CurrentMap: { Position: { X: 0, Y: 2 }, Id: 11250 }, Snapshot.MapPayload: DungeonMapPayload.Build },
            "69660死亡确认后通过37250进入Boss密室MAP11250");
        session.CompleteFormalDungeonLoading();
        That(session.MoveFormalDungeon(1, 2) is { Snapshot.CurrentMap.Id: 38062, Snapshot.MapPayload: DungeonMapPayload.Cached },
            "密室37251返回Boss房MAP38062缓存");
        session.CompleteFormalDungeonLoading();
        That(session.MoveFormalDungeon(3, 4) is { Snapshot.CurrentMap.Id: 38056, Snapshot.MapPayload: DungeonMapPayload.Cached },
            "Boss房37070返回消失的村庄MAP38056缓存");
        session.CompleteFormalDungeonLoading();

        clock.Advance(TimeSpan.FromSeconds(60));
        clock.Now = clock.Now.AddSeconds(60);
        var backHome = session.UseLostLandMoveMapConsumable(slot66, 3, 4, items, clock);
        That(backHome.Inventory.Accepted &&
            backHome.Move is { Snapshot.CurrentMap: { Position: { X: 9, Y: 6 }, Id: 11200 }, Snapshot.MapPayload: DungeonMapPayload.Cached } home &&
            home.Snapshot.LivingMonsters.SequenceEqual(startKeys) &&
            f.Read().Inventory.Find(slot66)?.Core.Count == 1,
            "60秒冷却结束后使用10093342返回起始房缓存，保留原港口活怪与1800秒时限");
        session.CompleteFormalDungeonLoading();
        That(session.TickLostLandTimer(timer) is { Expired: false, Remaining.TotalSeconds: LostLandAdmission.InitialSeconds - 60 },
            "往返胶囊传送与Lab路线均保留同一1800秒倒计时");
    }
}
