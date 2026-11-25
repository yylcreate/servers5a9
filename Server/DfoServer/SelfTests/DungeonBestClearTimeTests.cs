using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using DfoServer.Development.Dungeons;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.MonsterMockBattle;
using DfoServer.Game.Quests;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using PvfLib;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class DungeonBestClearTimeTests
{
    sealed class StepClock : TimeProvider
    {
        long ticks = 10_000_000;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void AdvanceMilliseconds(uint milliseconds) =>
            Interlocked.Add(ref ticks, (long)milliseconds * TimeSpan.TicksPerMillisecond);
    }

    public static void RunCore()
    {
        int before = Count;
        DungeonSettlementProtocolTests.PlayResultBestClearTime();
        VerifyPolicyBoundaries();
        string root = Path.Combine(Path.GetTempPath(), "S5A9-best-clear-core-" + Guid.NewGuid().ToString("N"));
        try
        {
            DatabaseSchemaTests.DungeonBestClearTimeUpgrade(Path.Combine(root, "schema"));
            VerifyCopyAndDeletion(Path.Combine(root, "copy-delete", "game.db"));
        }
        finally
        {
            if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, recursive: true);
        }
        Console.WriteLine($"PASS {Count - before} 最佳通关时间协议、准入边界、迁移与删角/复制核心断言");
    }

    static void VerifyPolicyBoundaries()
    {
        var map = new DungeonMap("normal", new DungeonPoint(0, 0), 76121, "map/76121.map");
        var boss = new DungeonMap("boss", new DungeonPoint(1, 0), 76126, "map/76126.map");
        var maze = new DungeonMaze(0, 2, 1, "00", [new(0, 0)], [new(1, 0)], [map, boss], []);
        var formal = new DungeonEntryPlan(4, 1, 3, 0, byte.MaxValue, 0, maze, map, boss) { RouteQuestId = 0 };
        That(DungeonBestClearTimePolicy.Applies(formal), "普通正式副本（QuestId=0, RouteQuestId=0）计入最佳通关时间");
        var ordinaryHunt = formal with { QuestId = 3200, ActiveQuestSlot = 0, RouteQuestId = 0, IsOrdinaryHunt = true };
        That(DungeonBestClearTimePolicy.Applies(ordinaryHunt), "不缩减地图的普通猎杀/寻物路线（RouteQuestId=0, IsOrdinaryHunt=true）计入最佳通关时间");
        That(!DungeonBestClearTimePolicy.Applies(formal with { QuestId = 3145, RouteQuestId = 3145 }), "主线缩减路线（RouteQuestId>0）排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { QuestId = 3145, RouteQuestId = 0, IsOrdinaryHunt = false }), "非普通猎杀的任务入场排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsPractice = true }), "练习模式排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsTutorial = true }), "新手教程排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsQuestReplay = true }), "已完成任务回放排除");
        var trainingMaze = maze with { IsTrainingRoom = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 5000, Maze = trainingMaze }), "修炼场排除");
        var experienceMaze = maze with { IsClassExperience = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 7142, Maze = experienceMaze }), "职业体验排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 11006 }), "极限祭坛排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 11008 }), "绝望之塔排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsTagEvildom = true }), "再战魔界排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsImperialArena = true }), "帝国竞技场排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsRevisedBeast = true }), "改版魔兽排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsCosmo = true }), "超星空裂缝排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsBossRush = true }), "BossRush排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { SuppressOrdinaryResultBoard = true }), "无普通结果页活动图排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { Strongway2019TimeLimitSeconds = 300 }), "强者之路独立计时排除");
        That(!DungeonBestClearTimePolicy.Applies(formal, evildomWar: true), "魔界大战战役小图排除");
        That(!DungeonBestClearTimePolicy.Applies(formal, strongway2019: true), "强者之路准入排除");
        var tournamentMaze = maze with { IsTournament = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { Maze = tournamentMaze }), "武斗大会排除");
        var griefMaze = maze with { IsGriefTower = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { Maze = griefMaze }), "悲叹之塔排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { RaidEntry = new RaidDungeonIdentity(Guid.NewGuid(), 1, 0, RaidKind.Anton) }), "攻坚团本排除");
        var mockAdmission = (MockBattleAdmission)RuntimeHelpers.GetUninitializedObject(typeof(MockBattleAdmission));
        That(!DungeonBestClearTimePolicy.Applies(formal with { MockBattle = mockAdmission }), "怪物模拟战排除");
    }

    static void VerifyCopyAndDeletion(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var repository = new CharacterRepository(dbPath);
        new AuthenticationService(new AuthenticationRepository(dbPath)).Create("best-copy-src", "pw");
        new AuthenticationService(new AuthenticationRepository(dbPath)).Create("best-copy-dst", "pw");
        var owners = new AccountOwners();
        using var srcOwner = owners.Acquire("best-copy-src", () => { });
        using var dstOwner = owners.Acquire("best-copy-dst", () => { });
        var loc = new Location(38, 1, 450, 234);
        var source = repository.Create(srcOwner, new NewCharacter("BestSrc", loc, loc)
        {
            InitialLearning = new CharacterLearningState(0, [new(0, 0, 0, []), new(1, 0, 0, [])])
        });
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false, ForeignKeys = true }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO character_dungeon_best_clear_times(
                  character_id,account,dungeon_id,difficulty,best_clear_time_ms,updated_instance_id,updated_is_new_record)
                VALUES($id,'best-copy-src',3,0,15432,'0123456789abcdef0123456789abcdef',0)
                """;
            cmd.Parameters.AddWithValue("$id", source.Id);
            cmd.ExecuteNonQuery();
        }
        That(repository.ReadBestClearTime(srcOwner, source.Id, 3, 0) == 15432u, "原角色成功读取已持久化的最佳通关时间");
        var copied = repository.CopyCharacter(srcOwner, new CharacterCopyRequest(source.Name, source.Id, source.Revision, "BestDst", loc, loc));
        That(repository.ReadBestClearTime(dstOwner, copied.Id, 3, 0) is null &&
            repository.ReadBestClearTime(srcOwner, source.Id, 3, 0) == 15432u,
            "角色复制通过关联表完整性检查且不把原角色的个人历史最快通关记录复制给新角色");
        repository.Delete(srcOwner, repository.LoadDeletionTarget(srcOwner, source.Slot));
        That(repository.ReadBestClearTime(srcOwner, source.Id, 3, 0) is null,
            "删除角色时同步清理character_dungeon_best_clear_times外键行");
    }

    public static void RunSessionAndStorage(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters, ItemResources itemResources)
    {
        int before = Count;
        var learning = SelfTestCatalogs.SkillLearning(pvf);
        var growth = SelfTestCatalogs.Growth(pvf);
        var kills = SelfTestCatalogs.KillExperience(pvf);
        var dungeons = SelfTestCatalogs.Dungeons(pvf);
        var rooms = SelfTestCatalogs.Rooms(pvf);
        var quests = SelfTestCatalogs.Quests(pvf);
        var clear = SelfTestCatalogs.ClearExperience(pvf);
        var drops = SelfTestCatalogs.MonsterDrops(pvf);
        var area = towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 291100319));
        var done = new HashSet<int>(area.Quests) { 3145, 6080 };
        if (area.AnyQuests.Length > 0) done.Add(area.AnyQuests[0]);
        done.UnionWith(area.Map(done).DungeonGates.Where(gate => gate.Conditions.Length == 0).SelectMany(gate => gate.Quests));
        var bounds = area.Map(done).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var harlemPosition = new Location(area.Town, area.Area, checked((ushort)(bounds.X + bounds.Width / 2)),
            checked((ushort)(bounds.Y + bounds.Height / 2)));

        string root = Path.Combine(Path.GetTempPath(), "S5A9-best-clear-session-" + Guid.NewGuid().ToString("N"));
        try
        {
            string dbPath = Path.Combine(root, "game.db");
            var clock = new StepClock();
            var repository = new CharacterRepository(dbPath, quests, growthCatalog: growth);
            new AuthenticationService(new AuthenticationRepository(dbPath)).Create("best-session", "pw");
            var owners = new AccountOwners();
            using var owner = owners.Acquire("best-session", () => { });
            var lostWrapper = new FormalDungeonPublicationTests.LostResultRepository(repository, loseGrowth: false, loseSettlement: false);
            var lorienCandidate = CharacterCreation.Prepare("BestLorien", characters.Get(0), towns.Room, towns.InitialReturn, learning.Get);
            var synced = SkillPointLedger.Synchronize(0, 0, 95,
                lorienCandidate.InitialLearning with { Experience = growth.GetLevelStartExperience(95) }, learning);
            var lorienCreated = repository.Create(owner, lorienCandidate with
            {
                Level = 95,
                AcceptedStoryLevel = 95,
                InitialLearning = synced,
                CompletedQuests = [.. done.Where(id => id != 3145)],
                ActiveMainQuests = [new(0, 3145, 1)]
            });
            var harlemCandidate = CharacterCreation.Prepare("BestHarlem", characters.Get(0), harlemPosition, harlemPosition, learning.Get);
            var created = repository.Create(owner, harlemCandidate with
            {
                Level = 95,
                AcceptedStoryLevel = 95,
                InitialLearning = synced,
                CompletedQuests = [.. done]
            });

            void ClearCurrentRun(GameSession activeSession, ushort actorId, uint elapsedMilliseconds)
            {
                var current = activeSession.CompleteFormalDungeonLoading() ?? throw new InvalidOperationException("首房加载失败");
                var path = QuestStoryRouteTests.Path(current.Entry.Maze.StaticTopology, current.Entry.StartMap.Position, current.Entry.BossMap.Position);
                for (int step = 0; step < path.Length; step++)
                {
                    if (step > 0)
                    {
                        var target = path[step];
                        That(activeSession.MoveFormalDungeon((byte)target.X, (byte)target.Y) is not null, "最佳时间Session回归沿合法连接过房");
                        current = activeSession.CompleteFormalDungeonLoading() ?? throw new InvalidOperationException("过房加载失败");
                    }
                    if (step == path.Length - 1)
                        clock.AdvanceMilliseconds(elapsedMilliseconds);
                    var blockers = current.Monsters.Monsters.Where(m => m.IsBlocking && m.CanReportDeath && !m.IsFriendly)
                        .OrderBy(m => m.IsBoss ? 1 : 0).ToArray();
                    foreach (var monster in blockers)
                    {
                        var death = activeSession.ObserveFormalDungeonDeath(new(monster.ObjectKey, actorId, 0x0111, actorId,
                            600, 3, 0, monster.SpawnType == 3 ? 6u : (uint)monster.CandidateLevel,
                            monster.SpawnType == 3 ? 0UL : 504UL, 620, 3, true, new string('A', 64)), kills, growth);
                        That(death.Outcome == DungeonRunOutcome.Accepted,
                            "最佳时间Session回归提交怪物死亡");
                    }
                }
            }

            // 1. 剧情缩减路线（Lorien 3, QuestId=3145, RouteQuestId=3145）与正式洛兰（Lorien 3, QuestId=0）：
            var lorienSession = new GameSession(lostWrapper, towns, owner, items: itemResources.Items, timeProvider: clock);
            lorienSession.Select(lorienCreated.Slot);
            lorienSession.MarkReady();
            That(lorienSession.LeaveRoom() && lorienSession.Travel(new(38, 2, 1085, 249, 5, 38, 0, 0)), "旅行至洛兰入口");
            lorienSession.BeginDungeonSelection();
            var storyEntry = lorienSession.EnterFormalDungeon(3, 3145, 0, dungeons, rooms)!;
            That(storyEntry.Entry.RouteQuestId == 3145 && !DungeonBestClearTimePolicy.Applies(storyEntry.Entry),
                "主线剧情路线RouteQuestId>0不适用正式最佳时间");
            ClearCurrentRun(lorienSession, lorienCreated.Id, 5_000);
            var storySettled = lorienSession.SettleFormalDungeon(lorienCreated.Id, 99, 99, [1, 2, 3], dungeons, clear, growth);
            That(storySettled.Outcome == DungeonRunOutcome.Accepted &&
                storySettled.Presentation is { ClearTimeMilliseconds: 5_000, BestClearTimeMilliseconds: 5_000, IsNewRecord: false } &&
                repository.ReadBestClearTime(owner, lorienCreated.Id, 3, 0) is null,
                "主线缩减路线通关不写入character_dungeon_best_clear_times，且isNewRecord=0");
            That(lorienSession.OpenFormalDungeonOtherSelection() is not null, "从剧情结算返回选图");
            _ = lorienSession.EnterFormalDungeon(3, 0, 0, dungeons, rooms, drops, itemResources.Items,
                pieces: itemResources.EpicPieces, prepareDrops: _ => _ => new("formal", []))!;
            ClearCurrentRun(lorienSession, lorienCreated.Id, 7_500);
            var lorienFirst = lorienSession.SettleFormalDungeon(lorienCreated.Id, 99, 99, [25, 26, 27], dungeons, clear, growth);
            That(lorienFirst.Outcome == DungeonRunOutcome.Accepted &&
                lorienFirst.Presentation is { ClearTimeMilliseconds: 7_500, BestClearTimeMilliseconds: 7_500, IsNewRecord: false } &&
                repository.ReadBestClearTime(owner, lorienCreated.Id, 3, 0) == 7_500u,
                "不同副本与角色独立建档，洛兰正式首通写入7500ms");
            // 2. 练习模式（Lorien 3, practice=true）：即使耗时(4000ms)更短，也不走正式结算，不覆盖历史最佳时间(7500ms)。
            That(lorienSession.OpenFormalDungeonOtherSelection() is not null, "洛兰正式通关后返回选图准备练习模式");
            var practiceEntry = lorienSession.EnterFormalDungeon(3, 0, 0, dungeons, rooms, drops, itemResources.Items,
                pieces: itemResources.EpicPieces, practice: true, prepareDrops: _ => _ => new("practice", []))!;
            That(practiceEntry.Entry.IsPractice && !DungeonBestClearTimePolicy.Applies(practiceEntry.Entry), "练习模式排除最佳时间");
            ClearCurrentRun(lorienSession, lorienCreated.Id, 4_000);
            That(lorienSession.SettleFormalDungeon(lorienCreated.Id, 99, 99, [4, 5, 6], dungeons, clear, growth).Outcome == DungeonRunOutcome.Rejected &&
                repository.ReadBestClearTime(owner, lorienCreated.Id, 3, 0) == 7_500u,
                "练习模式拒绝正式46结算且不写入/覆盖最佳通关时间");

            // 3. 正式副本首次通关（291100319, diff=0, 18000ms）：写入18000ms且isNewRecord=0。
            var session = new GameSession(lostWrapper, towns, owner, questCatalog: quests, items: itemResources.Items, timeProvider: clock);
            session.Select(created.Slot, resumeTown: true);
            session.MarkReady();
            That(session.BeginDungeonSelection() is not null, "打开哈林选图");
            That(session.EnterFormalDungeon(291100319, 0, 0, dungeons, rooms, drops, itemResources.Items,
                pieces: itemResources.EpicPieces, draw: _ => 0, prepareDrops: _ => _ => new("formal", [])) is not null,
                "进入291100319正式副本:" + session.LastFormalDungeonRejection);
            ClearCurrentRun(session, created.Id, 18_000);
            var firstFormal = session.SettleFormalDungeon(created.Id, 99, 99, [10, 11, 12], dungeons, clear, growth);
            That(firstFormal.Outcome == DungeonRunOutcome.Accepted &&
                firstFormal.Presentation is { ClearTimeMilliseconds: 18_000, BestClearTimeMilliseconds: 18_000, IsNewRecord: false } &&
                repository.ReadBestClearTime(owner, created.Id, 291100319, 0) == 18_000u,
                "正式副本首次通关原子写入18000ms且isNewRecord=0");
            That(session.OpenFormalDungeonOtherSelection() is not null, "首次正式通关后返回选图");

            // 4. 后续更慢通关（24000ms > 18000ms）：保持历史最佳18000ms且isNewRecord=0。
            _ = session.EnterFormalDungeon(291100319, 0, 0, dungeons, rooms, drops, itemResources.Items,
                pieces: itemResources.EpicPieces, draw: _ => 0, prepareDrops: _ => _ => new("formal", []))!;
            ClearCurrentRun(session, created.Id, 24_000);
            var slowerFormal = session.SettleFormalDungeon(created.Id, 99, 99, [13, 14, 15], dungeons, clear, growth);
            That(slowerFormal.Outcome == DungeonRunOutcome.Accepted &&
                slowerFormal.Presentation is { ClearTimeMilliseconds: 24_000, BestClearTimeMilliseconds: 18_000, IsNewRecord: false } &&
                repository.ReadBestClearTime(owner, created.Id, 291100319, 0) == 18_000u,
                "更慢通关保留历史最佳18000ms且isNewRecord=0");
            That(session.OpenFormalDungeonOtherSelection() is not null, "更慢通关后返回选图");

            // 5. 后续耗时完全相等（18000ms == 18000ms）：非严格小于，保持18000ms且isNewRecord=0。
            _ = session.EnterFormalDungeon(291100319, 0, 0, dungeons, rooms, drops, itemResources.Items,
                pieces: itemResources.EpicPieces, draw: _ => 0, prepareDrops: _ => _ => new("formal", []))!;
            ClearCurrentRun(session, created.Id, 18_000);
            var equalFormal = session.SettleFormalDungeon(created.Id, 99, 99, [16, 17, 18], dungeons, clear, growth);
            That(equalFormal.Outcome == DungeonRunOutcome.Accepted &&
                equalFormal.Presentation is { ClearTimeMilliseconds: 18_000, BestClearTimeMilliseconds: 18_000, IsNewRecord: false } &&
                repository.ReadBestClearTime(owner, created.Id, 291100319, 0) == 18_000u,
                "相等耗时不触发新纪录，保持18000ms且isNewRecord=0");
            That(session.OpenFormalDungeonOtherSelection() is not null, "相等耗时通关后返回选图");

            // 6. 严格更快通关（12500ms < 18000ms）+ 模拟末段写表失败回滚 + SQL提交后返回丢失重放：
            _ = session.EnterFormalDungeon(291100319, 0, 0, dungeons, rooms, drops, itemResources.Items,
                pieces: itemResources.EpicPieces, draw: _ => 0, prepareDrops: _ => _ => new("formal", []))!;
            ClearCurrentRun(session, created.Id, 12_500);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_settlement_receipt BEFORE INSERT ON character_dungeon_settlement_receipts BEGIN SELECT RAISE(ABORT,'settlement receipt failure'); END";
                cmd.ExecuteNonQuery();
            }
            Reject<SqliteException>(() => session.SettleFormalDungeon(created.Id, 99, 99, [19, 20, 21], dungeons, clear, growth),
                "结算事务后段失败抛出SQLite异常");
            That(repository.ReadBestClearTime(owner, created.Id, 291100319, 0) == 18_000u,
                "同事务后段失败整笔回滚，最佳通关时间仍保持18000ms");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "DROP TRIGGER fail_settlement_receipt";
                cmd.ExecuteNonQuery();
            }
            // 开启提交后返回丢失：首次写库成功（更新为12500ms且新纪录=1），重试经duplicate分支精确恢复isNewRecord=true！
            lostWrapper.ArmSettlementLoss();
            Reject<IOException>(() => session.SettleFormalDungeon(created.Id, 99, 99, [19, 20, 21], dungeons, clear, growth),
                "模拟SQLite提交成功后返回丢失");
            lostWrapper.DisarmSettlementLoss();
            That(repository.ReadBestClearTime(owner, created.Id, 291100319, 0) == 12_500u, "首次提交已原子写入12500ms");
            var recoveredFaster = session.SettleFormalDungeon(created.Id, 99, 99, [19, 20, 21], dungeons, clear, growth);
            That(recoveredFaster.Outcome == DungeonRunOutcome.Accepted &&
                recoveredFaster.Presentation is { ClearTimeMilliseconds: 12_500, BestClearTimeMilliseconds: 12_500, IsNewRecord: true },
                "同一实例重试经SQLite回执精确恢复BestClearTimeMilliseconds=12500与IsNewRecord=true");
            var inMemoryReplay = session.SettleFormalDungeon(created.Id, 99, 99, [19, 20, 21], dungeons, clear, growth);
            That(inMemoryReplay.Outcome == DungeonRunOutcome.Duplicate &&
                inMemoryReplay.Presentation is { ClearTimeMilliseconds: 12_500, BestClearTimeMilliseconds: 12_500, IsNewRecord: true },
                "内存已确认结算重复读取保持同一新纪录展示快照");
            That(session.OpenFormalDungeonOtherSelection() is not null, "破纪录通关后返回选图");

            // 7. 难度隔离：同副本更高难度（diff=4, 9000ms）独立首通isNewRecord=0，且不覆盖diff=0与洛兰记录。
            _ = session.EnterFormalDungeon(291100319, 0, 4, dungeons, rooms, drops, itemResources.Items,
                pieces: itemResources.EpicPieces, draw: _ => 0, prepareDrops: _ => _ => new("formal", []))!;
            ClearCurrentRun(session, created.Id, 9_000);
            var diffFourFirst = session.SettleFormalDungeon(created.Id, 99, 99, [22, 23, 24], dungeons, clear, growth);
            That(diffFourFirst.Outcome == DungeonRunOutcome.Accepted &&
                diffFourFirst.Presentation is { ClearTimeMilliseconds: 9_000, BestClearTimeMilliseconds: 9_000, IsNewRecord: false } &&
                repository.ReadBestClearTime(owner, created.Id, 291100319, 4) == 9_000u &&
                repository.ReadBestClearTime(owner, created.Id, 291100319, 0) == 12_500u &&
                repository.ReadBestClearTime(owner, lorienCreated.Id, 3, 0) == 7_500u,
                "同副本不同难度与不同副本各自独立建档，难度4首通isNewRecord=0且不改写难度0或洛兰记录");
            That(session.OpenFormalDungeonOtherSelection() is not null && session.ReturnFromDungeonSelection() is not null, "难度4通关后返回城镇");
        }
        finally
        {
            if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, recursive: true);
        }
        Console.WriteLine($"PASS {Count - before} 最佳通关时间Session、事务回滚、幂等重放与多难度/多副本隔离断言");
    }

    public static async Task RunSoloTcpAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        RunCore();
        SessionPlanningTests.Deletion();
        var clock = new StepClock();
        await using var fixture = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DungeonEntryProbeMode.Disabled },
            FreshTcpRoot(root, "best-clear-solo-tcp"), resources: resources, clock: clock);
        await fixture.StartAsync();
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        long level95Exp = checked((long)growth.GetLevelStartExperience(95));
        using var storyPeer = Open(fixture, "bestclearstory");
        storyPeer.Create("BestStory");
        fixture.Sql("""
            DELETE FROM character_active_main_quests WHERE character_id=$p0;
            INSERT INTO character_active_main_quests(character_id,slot,quest_id,condition_state,acceptance_id)
            VALUES($p0,0,3145,1,'00000000000000000000000000000001');
            UPDATE characters SET level=95,experience=$p1,accepted_story_level=95,town=38,area=2,x=1085,y=249 WHERE id=$p0;
            UPDATE character_fatigue SET used=0,maximum=156,remaining=156 WHERE character_id=$p0;
            """, storyPeer.Id, level95Exp);
        storyPeer.Select(prepared: true, resumeTown: true, room: false);
        PartyDungeonTcpTests.Drain(storyPeer);

        using var peer = Open(fixture, "bestclearsolo");
        peer.Create("BestSolo");
        fixture.Sql("""
            DELETE FROM character_active_main_quests WHERE character_id=$p0;
            INSERT INTO character_completed_quests(character_id,quest_id,daily_period,answer) VALUES($p0,3145,0,0);
            UPDATE characters SET level=95,experience=$p1,accepted_story_level=95,town=38,area=2,x=1085,y=249 WHERE id=$p0;
            UPDATE character_fatigue SET used=0,maximum=156,remaining=156 WHERE character_id=$p0;
            """, peer.Id, level95Exp);
        peer.Select(prepared: true, resumeTown: true, room: false);
        PartyDungeonTcpTests.Drain(peer);

        byte[] EnterAndClear(TcpPeer activePeer, uint dungeonId, uint questId, byte difficulty, uint clearTimeMs, bool retryFromSettlement = false)
        {
            if (retryFromSettlement)
            {
                activePeer.Send(72, [1, 1]);
                PartyDungeonTcpTests.Drain(activePeer);
                activePeer.Send(16, Selection(dungeonId, questId, difficulty));
            }
            else
            {
                activePeer.Send(15, new byte[4]);
                PartyDungeonTcpTests.Drain(activePeer);
                activePeer.Send(16, Selection(dungeonId, questId, difficulty));
            }
            var entered = PartyDungeonTcpTests.Drain(activePeer);
            byte[] info = entered.Single(p => p is { Kind: 0, Opcode: 28 }).Body;
            byte[] map = entered.Single(p => p is { Kind: 0, Opcode: 29 }).Body;
            activePeer.Send(37, new byte[8]);
            PartyDungeonTcpTests.Drain(activePeer);
            var maze = SelfTestCatalogs.Dungeons(resources.Archive).Get(checked((int)dungeonId)).Mazes.Single(m => m.SourceOrdinal == info[7]);
            var path = QuestStoryRouteTests.Path(maze.StaticTopology, new(map[0], map[1]), new(info[8], info[9]));
            for (int step = 0; step < path.Length; step++)
            {
                if (step > 0)
                {
                    var move = new byte[100];
                    move[0] = (byte)path[step].X;
                    move[1] = (byte)path[step].Y;
                    activePeer.Send(45, move);
                    map = PartyDungeonTcpTests.Drain(activePeer).Single(p => p is { Kind: 0, Opcode: 29 }).Body;
                    activePeer.Send(37, new byte[8]);
                    PartyDungeonTcpTests.Drain(activePeer);
                }
                if (step == path.Length - 1)
                    clock.AdvanceMilliseconds(clearTimeMs);
                foreach (int at in Enumerable.Range(0, map[18]).Select(i => 19 + 22 * i)
                    .Where(at => map[at + 21] == 0 && map[at + 13] != 9)
                    .OrderBy(at => map[at + 13] == 3))
                {
                    ushort key = U16(map, at + 6);
                    activePeer.Send(39, FormalDungeonTcpTests.Death(key, activePeer.Id, map[at + 12]));
                    PartyDungeonTcpTests.Drain(activePeer);
                }
            }
            byte[] report = DungeonSettlementProtocolTests.Report(activePeer.Id, 99);
            activePeer.Send(46, report);
            var settled = PartyDungeonTcpTests.Drain(activePeer);
            return settled.Single(p => p is { Kind: 0, Opcode: 34 }).Body;
        }

        // 1) 主线剧情路线（QuestId=3145 -> RouteQuestId=3145）：不入库且isNewRecord=0
        byte[] storyNoti34 = EnterAndClear(storyPeer, 3, 3145, 0, 5_200);
        That(storyNoti34.Length == 16 && U32(storyNoti34, 1) == 5_200 && U16(storyNoti34, 9) == storyPeer.Id &&
            U32(storyNoti34, 11) == 5_200 && storyNoti34[15] == 0 &&
            fixture.Query("SELECT count(*) FROM character_dungeon_best_clear_times WHERE character_id=$p0", storyPeer.Id) is [[0L]],
            "单人TCP主线缩减路线通关不写最佳时间记录且NOTI34新纪录标志为0");

        // 2) 正式首次通关（QuestId=0, 20000ms）：写入20000ms，isNewRecord=0
        byte[] firstNoti34 = EnterAndClear(peer, 3, 0, 0, 20_000);
        That(firstNoti34.Length == 16 && U32(firstNoti34, 1) == 20_000 && U16(firstNoti34, 9) == peer.Id &&
            U32(firstNoti34, 11) == 20_000 && firstNoti34[15] == 0 &&
            fixture.Query("SELECT best_clear_time_ms,updated_is_new_record FROM character_dungeon_best_clear_times WHERE character_id=$p0 AND dungeon_id=3 AND difficulty=0", peer.Id) is [[20_000L, 0L]],
            "单人TCP正式首通写入20000ms且NOTI34 isNewRecord=0");

        // 3) 再挑战更慢（25000ms > 20000ms）：NOTI34头为25000ms、成员行保留20000ms、isNewRecord=0
        byte[] slowerNoti34 = EnterAndClear(peer, 3, 0, 0, 25_000, retryFromSettlement: true);
        That(slowerNoti34.Length == 16 && U32(slowerNoti34, 1) == 25_000 && U16(slowerNoti34, 9) == peer.Id &&
            U32(slowerNoti34, 11) == 20_000 && slowerNoti34[15] == 0 &&
            fixture.Query("SELECT best_clear_time_ms FROM character_dungeon_best_clear_times WHERE character_id=$p0 AND dungeon_id=3 AND difficulty=0", peer.Id) is [[20_000L]],
            "单人TCP后续更慢通关保持20000ms历史最佳且isNewRecord=0");

        // 4) 再挑战严格更快（14200ms < 20000ms）：原子更新为14200ms，NOTI34 isNewRecord=1
        fixture.Sql("UPDATE character_fatigue SET used=0,remaining=156 WHERE character_id=$p0", peer.Id);
        byte[] fasterNoti34 = EnterAndClear(peer, 3, 0, 0, 14_200, retryFromSettlement: true);
        That(fasterNoti34.Length == 16 && U32(fasterNoti34, 1) == 14_200 && U16(fasterNoti34, 9) == peer.Id &&
            U32(fasterNoti34, 11) == 14_200 && fasterNoti34[15] == 1 &&
            fixture.Query("SELECT best_clear_time_ms,updated_is_new_record FROM character_dungeon_best_clear_times WHERE character_id=$p0 AND dungeon_id=3 AND difficulty=0", peer.Id) is [[14_200L, 1L]],
            "单人TCP严格更快通关更新最佳时间为14200ms且NOTI34 isNewRecord=1");
    }

    public static async Task RunPartyTcpAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var clock = new StepClock();
        await using var fixture = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DungeonEntryProbeMode.Disabled },
            FreshTcpRoot(root, "best-clear-party-tcp"), resources: resources, clock: clock);
        await fixture.StartAsync();
        using var first = Open(fixture, "bestpartya");
        using var second = Open(fixture, "bestpartyb");
        using var third = Open(fixture, "bestpartyc");
        first.Create("BestPartyA");
        second.Create("BestPartyB");
        third.Create("BestPartyC");
        var peers = new[] { first, second, third };
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        long level95Exp = checked((long)growth.GetLevelStartExperience(95));
        foreach (var peer in peers)
        {
            fixture.Sql("""
                DELETE FROM character_active_main_quests WHERE character_id=$p0;
                INSERT INTO character_completed_quests(character_id,quest_id,daily_period,answer) VALUES($p0,3145,0,0);
                UPDATE characters SET level=95,experience=$p1,accepted_story_level=95,town=38,area=2,x=1085,y=249 WHERE id=$p0;
                UPDATE character_fatigue SET used=0,maximum=156,remaining=156 WHERE character_id=$p0;
                """, peer.Id, level95Exp);
        }
        // 预置差异化历史记录：
        // - first：无历史记录 -> 本局15000ms首通，预期 (15000, isNewRecord=0)
        // - second：历史最佳22000ms -> 本局15000ms严格刷新，预期 (15000, isNewRecord=1)
        // - third：历史最佳9500ms -> 本局15000ms慢于最佳，预期 (9500, isNewRecord=0)
        fixture.Sql("""
            INSERT INTO character_dungeon_best_clear_times(
              character_id,account,dungeon_id,difficulty,best_clear_time_ms,updated_instance_id,updated_is_new_record)
            VALUES
              ($p0,'bestpartyb',3,0,22000,'11111111111111111111111111111111',0),
              ($p1,'bestpartyc',3,0,9500,'22222222222222222222222222222222',0);
            """, second.Id, third.Id);

        for (int i = 0; i < peers.Length; i++)
        {
            peers[i].Select(prepared: true, resumeTown: true, room: false);
            PartyDungeonTcpTests.Drain(peers[i]);
            peers[i].Send(2, Build(w =>
            {
                w.Write((byte)5);
                w.Write(0x0100007fu);
                w.Write(0x0100007fu);
                w.Write((ushort)(30600 + i));
                w.Write(512u);
            }));
            PartyDungeonTcpTests.Drain(peers[i]);
        }

        WirePacket[][] DrainAll(TcpPeer? requester = null)
        {
            requester ??= first;
            var result = new WirePacket[peers.Length][];
            int firstIndex = Array.IndexOf(peers, requester);
            result[firstIndex] = PartyDungeonTcpTests.Drain(requester);
            for (int index = 0; index < peers.Length; index++)
            {
                if (index != firstIndex)
                    result[index] = PartyDungeonTcpTests.Drain(peers[index]);
            }
            return result;
        }

        for (int memberIndex = 1; memberIndex < peers.Length; memberIndex++)
        {
            var member = peers[memberIndex];
            first.Send(10, Build(w => { w.Write(member.Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); }));
            DrainAll(first);
            member.Send(11, Build(w => { w.Write(first.Id); w.Write((byte)0); w.Write(0u); }));
            That(DrainAll(member).Take(memberIndex + 1)
                .All(rows => rows.Any(p => p is { Kind: 0, Opcode: 9 })), "组队最佳时间TCP组建三人队伍");
        }

        first.Send(15, new byte[4]);
        That(DrainAll(first).All(rows => rows.Any(p => p is { Kind: 0, Opcode: 27 })), "三人队伍打开选图");
        first.Send(16, Selection(3, 0, 0));
        var entered = DrainAll(first);
        byte[] info = entered[0].Single(p => p is { Kind: 0, Opcode: 28 }).Body;
        byte[] map = entered[0].Single(p => p is { Kind: 0, Opcode: 29 }).Body;
        foreach (var peer in peers) { peer.Send(37, new byte[8]); DrainAll(peer); }

        var maze = SelfTestCatalogs.Dungeons(resources.Archive).Get(3).Mazes.Single(m => m.SourceOrdinal == info[7]);
        var path = QuestStoryRouteTests.Path(maze.StaticTopology, new(map[0], map[1]), new(info[8], info[9]));
        for (int step = 0; step < path.Length; step++)
        {
            if (step > 0)
            {
                var move = new byte[100];
                move[0] = (byte)path[step].X;
                move[1] = (byte)path[step].Y;
                first.Send(45, move);
                map = DrainAll(first)[0].Single(p => p is { Kind: 0, Opcode: 29 }).Body;
                foreach (var peer in peers) { peer.Send(37, new byte[8]); DrainAll(peer); }
            }
            if (step == path.Length - 1)
                clock.AdvanceMilliseconds(15_000);
            foreach (int at in Enumerable.Range(0, map[18]).Select(i => 19 + 22 * i)
                .Where(at => map[at + 21] == 0 && map[at + 13] != 9)
                .OrderBy(at => map[at + 13] == 3))
            {
                ushort key = U16(map, at + 6);
                first.Send(39, FormalDungeonTcpTests.Death(key, first.Id, map[at + 12]));
                DrainAll(first);
            }
        }

        byte[] report = DungeonSettlementProtocolTests.Report(
            [(first.Id, (byte)99), (second.Id, (byte)85), (third.Id, (byte)70)]);
        first.Send(46, report);
        That(DrainAll(first).All(rows => rows.All(p => p is not { Kind: 0, Opcode: 34 })), "三人组队未收齐全部46前不提前发布NOTI34");
        second.Send(46, report);
        That(DrainAll(second).All(rows => rows.All(p => p is not { Kind: 0, Opcode: 34 })), "两人报告后仍等待第三名成员报告");
        third.Send(46, report);
        var settled = DrainAll(third);

        byte[] expectedRanks = [99, 85, 70];
        for (int memberIndex = 0; memberIndex < peers.Length; memberIndex++)
        {
            byte[] noti34 = settled[memberIndex].Single(p => p is { Kind: 0, Opcode: 34 }).Body;
            That(noti34.Length == 9 + 7 * 3 &&
                U32(noti34, 1) == 15_000 &&
                noti34[6] == expectedRanks[memberIndex] &&
                noti34[7] == 1 &&
                noti34[8] == 3 &&
                U16(noti34, 9) == first.Id && U32(noti34, 11) == 15_000 && noti34[15] == 0 &&
                U16(noti34, 16) == second.Id && U32(noti34, 18) == 15_000 && noti34[22] == 1 &&
                U16(noti34, 23) == third.Id && U32(noti34, 25) == 9_500 && noti34[29] == 0,
                $"组队NOTI34向成员{memberIndex}投影本人评分，且3条7B成员行各自携带个人最佳毫秒数与新纪录标志（首通0/破纪录1/保底历史最佳0）");
        }

        That(fixture.Query("SELECT best_clear_time_ms,updated_is_new_record FROM character_dungeon_best_clear_times WHERE character_id=$p0 AND dungeon_id=3 AND difficulty=0", first.Id) is [[15_000L, 0L]] &&
            fixture.Query("SELECT best_clear_time_ms,updated_is_new_record FROM character_dungeon_best_clear_times WHERE character_id=$p0 AND dungeon_id=3 AND difficulty=0", second.Id) is [[15_000L, 1L]] &&
            fixture.Query("SELECT best_clear_time_ms,updated_is_new_record FROM character_dungeon_best_clear_times WHERE character_id=$p0 AND dungeon_id=3 AND difficulty=0", third.Id) is [[9_500L, 0L]],
            "组队结算后数据库内三名成员各自独立持久化最新最快通关记录与新纪录状态");
    }

    // party-dungeon / 正式副本组与 dungeon-best-clear-time 共用同一 TCP 根。
    // 第二次启动若复用已有 Logs/ready.json，夹具会以 Fresh phase required 拒绝。
    static string FreshTcpRoot(string root, string name)
    {
        string path = Path.Combine(root, name);
        for (int suffix = 2; Directory.Exists(path); suffix++)
            path = Path.Combine(root, name + "-" + suffix);
        return path;
    }

    static byte[] Selection(uint dungeon, uint quest, byte difficulty = 0)
    {
        var body = Convert.FromHexString("030000000000000000FFFF0000000000000000000000000000");
        BinaryPrimitives.WriteUInt32LittleEndian(body, dungeon);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16), quest);
        body[4] = difficulty;
        return body;
    }
}
