using System.Buffers.Binary;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DungeonPassiveDropTests
{
    public static void RunResources(TcpTestResources resources)
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "S5A9-passive-drops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "game.db");
        var repository = new CharacterRepository(path);
        var owners = new AccountOwners();
        using var owner = owners.Acquire("passive-drop-fixture", () => { });
        try
        {
            var fixture = SkillRepositoryTests.Fixture("PassiveLoot", resources.Towns, resources.Characters, resources.Learning) with
            { DungeonState = CharacterDungeonState.NewOrdinary, ActiveMainQuests = [] };
            var created = repository.Create(owner, fixture);
            var filler = InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(90032), 1, Now);
            var filled = created.Inventory with { Items = created.Inventory.Items.AddRange(Enumerable.Range(49, 48)
                .Select(slot => new InventoryItem(0, new(InventoryListType.GuildMedal, (short)slot), filler))) };
            created = InventoryService.Commit(repository, owner, created,
                new(true, 0, new(created.Inventory, filled, "pickup-slot-fixture", new(created))));
            var f = Fixture(created.Id, created.Revision + 1, checked((ushort)created.DungeonState!.NextObjectKey));
            DungeonGroundContent[] contents = [new(InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(1000), 3, Now)),
                new(InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(3037), 7, Now)),
                new(null, 25), new(DungeonDropCreation.Create(resources.ItemResources.Items.Get(101010912), 1, _ => 0, Now)),
                new(InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(90000), 2, Now)),
                new(InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(90001), 3, Now))];
            var origin = new DungeonPassiveDropOrigin(1, 0, 0, 0);
            var eventId = Guid.NewGuid();
            var grounds = contents.Select((content, index) => new DungeonGroundObject(eventId, f.Run.Snapshot.Identity,
                new(f.Plan.SpecialObjects[1].ObjectKey, checked((uint)(400 + index)), f.Entry.StartMap, 400, 250, 0, index), content)
            { PassiveOrigin = origin, UsesCollectionLedger = true, ResourceIdentity = "合成特殊物品事务来源" }).ToArray();
            var state = new DungeonGroundState(f.Run, [f.Plan], [], passiveGrounds: grounds);
            var current = repository.ReserveDungeonAttempt(owner, created, 500);
            state.PublishPassiveEntry();
            f.Run.CompleteLoading(f.Run.Snapshot.Identity, Guid.NewGuid());
            That(Scalar("SELECT count(*) FROM character_dungeon_passive_pickups") == 0 &&
                Scalar("SELECT count(*) FROM character_dungeon_growth_receipts") == 0 && current.DungeonState!.NextObjectKey == 500,
                "准入只保存attempt与key高水位，未拾取的生成物品不写表或伪造死亡经验");
            int picked = 0;
            foreach (var ground in grounds)
            {
                if (ground.Content.Item?.Kind == ItemKind.Equipment)
                    Sql("UPDATE sqlite_sequence SET seq=2147483647 WHERE name='character_inventory_items'");
                var available = state.FindAvailable(f.Run.Snapshot.Identity, ground.Reservation.GroundKey)!;
                var prepared = state.PreparePickup(f.Run.Snapshot.Identity, available)!;
                var plan = ground.IsGold ? DungeonPickupPlanning.Gold(current, ground.Content, resources.ItemResources.GoldLimits) :
                    DungeonPickupPlanning.Item(current, ground.Content, resources.ItemResources.Items.Get(ground.Core.ItemId),
                        resources.ItemResources.GoldLimits, resources.ItemResources.EpicPieces, Now);
                That(plan.Accepted, "原冻结内容复用正式拾取规划，装备种子与完整数量不重建");
                var old = current;
                string audit = ground.IsGold || CurrencyWallet.RewardKind(ground.Core.ItemId) is not null ? "currency_audit_log" : "inventory_audit_log";
                Sql($"CREATE TRIGGER passive_pickup_fail AFTER INSERT ON {audit} BEGIN SELECT RAISE(ABORT,'late passive pickup failure'); END");
                Reject<SqliteException>(() => repository.CommitDungeonPickup(owner, current, prepared, plan.Plan!),
                    "拾取回执末步失败完整回滚库存、UID、钱包与金币");
                That(JsonSerializer.Serialize(repository.LoadCharacter(owner, current.Slot)) == JsonSerializer.Serialize(current) &&
                    state.HasPendingPickup && Scalar("SELECT count(*) FROM character_dungeon_passive_pickups") == 0 &&
                    (DungeonTransientReceipts.Find(owner, f.Run.Snapshot.Identity)?.Pickups.Values.Count(value => value.Committed) ?? 0) == picked,
                    "SQL失败不留下拾取行，保留同一地面准备，不假报成功或自动重抽");
                Sql("DROP TRIGGER passive_pickup_fail");
                var committed = repository.CommitDungeonPickup(owner, current, prepared, plan.Plan!);
                var replay = repository.CommitDungeonPickup(owner, current, prepared, plan.Plan!);
                That(Scalar("SELECT count(*) FROM character_dungeon_passive_pickups") == 0 &&
                    DungeonTransientReceipts.Find(owner, f.Run.Snapshot.Identity)!.Pickups.Values.Count(value => value.Committed) == ++picked,
                    "成功拾取只确认当前实例缓存，重复不增加资产或旧SQL明细");
                That(!committed.Duplicate && replay.Duplicate && replay.ProjectionCurrent &&
                    replay.ItemUid == committed.ItemUid && replay.Character.Revision == committed.Character.Revision &&
                    replay.Character.Revision == old.Revision + 1, "结果丢失只读原回执恢复，每个地面key仅授予一次资产");
                if (ground.Content.Item?.Kind == ItemKind.GuardianGem)
                {
                    var destination = ground.Core.ItemId == 90000
                        ? new InventorySlot(InventoryListType.GuildMedal, 97) : new(InventoryListType.Main, 3);
                    That(committed.Destination == destination && replay.Destination == destination &&
                        committed.Character.Inventory.Find(destination) is { } actual && actual.Uid == committed.ItemUid && actual.Core == ground.Core,
                        "专用页和满页回退快捷栏使用实际列表、槽号及真实UID，原回执恢复不能强当Main");
                }
                if (ground.Content.Item?.Kind == ItemKind.Equipment)
                    That(committed.ItemUid > int.MaxValue && replay.ItemUid == committed.ItemUid,
                        "普通装备的内部64位UID完整保存和恢复，不套用客户端地面key或宠物键限制");
                That(state.ConfirmPickup(prepared) && state.FindAvailable(f.Run.Snapshot.Identity, ground.Reservation.GroundKey) is null,
                    "提交后消费原地面对象，重复请求不复活");
                if (!ground.IsGold)
                {
                    var changed = new DungeonGroundPickupPreparation(prepared.Identity,
                        ground with { Content = new(ground.Core with { Attr = 7 }) });
                    Reject<InvalidDataException>(() => repository.CommitDungeonPickup(owner, old, changed, plan.Plan!),
                        "即使已有拾取回执也不能更换冻结核心");
                }
                current = committed.Character;
            }
            That(Scalar("SELECT count(*) FROM character_dungeon_passive_pickups") == 0 &&
                DungeonTransientReceipts.Find(owner, f.Run.Snapshot.Identity)!.Pickups.Values.Count(value => value.Committed) == contents.Length &&
                Scalar("SELECT count(*) FROM character_dungeon_drop_batches") == 0 &&
                Scalar("SELECT count(*) FROM character_dungeon_growth_receipts") == 0,
                "特殊来源拾取共享资产事务，但不污染怪物集合或击杀来源");
            var reopened = new CharacterRepository(path).LoadCharacter(owner, current.Slot);
            That(JsonSerializer.Serialize(reopened) == JsonSerializer.Serialize(current), "仓储重建恢复完整已到账资产、UID和高水位");
            VerifyGrandineMagtonium(resources, repository, owner, reopened);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(root, recursive: true);
        }
        Console.WriteLine($"PASS {Count - before} 特殊物品准入与拾取真实SQLite回滚、幂等和多类别资产断言");

        void Sql(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        long Scalar(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }
    }

    static void VerifyGrandineMagtonium(TcpTestResources resources, CharacterRepository repository,
        AccountOwners.Lease owner, Character current)
    {
        var dungeons = SelfTestCatalogs.Dungeons(resources.Archive);
        if (!dungeons.ContainsDungeon(104)) return;
        var grandine = dungeons.Get(104);
        if (grandine.Mazes.Count == 0 || grandine.Mazes[0].MapSpecification is null) return;
        var maze = grandine.Mazes[0];
        var specs = maze.MapSpecification;
        if (specs is null || maze.StaticTopology.Links is not { } links) return;
        var rooms = SelfTestCatalogs.Rooms(resources.Archive);
        ushort nextKey = checked((ushort)(current.Id + 500));
        var roomsById = specs.Select(map =>
        {
            var plan = DungeonMonsterPlan.FromRoom(rooms.Get(map, requirePassiveDefinitions: false), current.Id, nextKey, 84);
            nextKey = checked((ushort)plan.NextObjectKey);
            return plan;
        }).ToArray();
        var plan42001 = roomsById.Single(plan => plan.Room.Map.Id == 42001);
        var plan42002 = roomsById.Single(plan => plan.Room.Map.Id == 42002);
        var plan42003 = roomsById.Single(plan => plan.Room.Map.Id == 42003);
        var plan42009 = roomsById.Single(plan => plan.Room.Map.Id == 42009);
        var entry = new DungeonEntryPlan(current.Id, current.Revision, 104, 0, 255, 0, maze, plan42001.Room.Map, plan42009.Room.Map)
        { BasisLevel = 84 };
        var policy = new DungeonPassiveDropPolicy(dungeons.Get, resources.ItemResources.Items.Get,
            DungeonDropRuleCatalog.LoadObjects(resources.Archive), resources.ItemResources.DungeonDropItems);
        var prepared42003 = policy.Prepare(entry, plan42003, _ => 0, Now);
        var prepared42009 = policy.Prepare(entry, plan42009, _ => 0, Now);
        That(prepared42003.Count == 4 && prepared42003.Select(row => row.Origin.AssociationSlot).SequenceEqual(new byte[] { 0, 1, 2, 3 }) &&
            prepared42003.All(row => row.Contents.Single().Item?.ItemId == 3341),
            "格兰迪42003房间非item建筑物16145跳过后四座10673关联槽从0连续绑定魔刹石3341");
        That(prepared42009.Count == 3 && prepared42009.Select(row => row.Origin.AssociationSlot).SequenceEqual(new byte[] { 0, 1, 2 }) &&
            prepared42009.All(row => row.Contents.Single().Item?.ItemId == 3341),
            "格兰迪42009Boss房三座10673关联槽从0连续绑定魔刹石3341");

        var authority = new GrandineCombatAuthority();
        var connections = Array.AsReadOnly(links.Select(link => new DungeonRouteConnection(link.First, link.Second)).ToArray());
        uint nextGroundKey = nextKey;
        uint monsterGroundKey = nextGroundKey++;
        ushort reservedNextKey = checked((ushort)(nextGroundKey + prepared42003.Count + prepared42009.Count));
        var reserved = repository.ReserveDungeonAttempt(owner, current, reservedNextKey);
        entry = entry with { CharacterRevision = reserved.Revision };
        if (!SinglePlayerDungeonRun.TryCreate(entry, reserved.DungeonState!.LastAttempt, 1,
                new(roomsById, connections), authority, out var maybeRun, out string reason) ||
            maybeRun is not { } run)
            throw new InvalidOperationException("格兰迪魔刹石回归Run创建失败: " + reason);
        var eventId = Guid.NewGuid();
        var passiveGrounds = new List<DungeonGroundObject>();
        foreach (var (plan, drops) in new[] { (plan42003, prepared42003), (plan42009, prepared42009) })
        {
            foreach (var drop in drops)
            {
                passiveGrounds.Add(new(eventId, run.Snapshot.Identity,
                    new(drop.Parent.ObjectKey, nextGroundKey++, plan.Room.Map,
                        checked((ushort)drop.Parent.Source.RawValues[1]), checked((ushort)drop.Parent.Source.RawValues[2]), 0),
                    drop.Contents.Single())
                { PassiveOrigin = drop.Origin, UsesCollectionLedger = true, ResourceIdentity = "格兰迪魔刹石回归" });
            }
        }
        var directMonster = plan42003.Monsters.First(m => m.IsBlocking);
        var groundState = new DungeonGroundState(run, roomsById,
            [new(directMonster.ObjectKey, monsterGroundKey, plan42003.Room.Map, 100, 100, 0)],
            passiveGrounds: passiveGrounds);
        groundState.PublishPassiveEntry();
        run.CompleteLoading(run.Snapshot.Identity, Guid.NewGuid());
        That(groundState.CurrentPassiveItems().IsEmpty, "格兰迪42001起点房不下发42003/42009建筑物魔刹石");
        long seq = 1;
        foreach (var (roomPlan, nextPos) in new[] { (plan42001, new DungeonPoint(1, 0)), (plan42002, new DungeonPoint(2, 0)) })
        {
            foreach (var monster in roomPlan.Monsters.Where(m => m.IsBlocking))
                That(run.AcceptConfirmedDeath(authority.Death(run.Snapshot.Identity, monster.ObjectKey, seq++)).Outcome == DungeonRunOutcome.Accepted,
                    $"清理格兰迪过路房 {roomPlan.Room.Map.Id} 阻挡怪物");
            That(run.Move(run.Snapshot.Identity, Guid.NewGuid(), nextPos).Outcome == DungeonRunOutcome.Accepted,
                $"过房推进至格兰迪 ({nextPos.X},{nextPos.Y})");
            run.CompleteLoading(run.Snapshot.Identity, Guid.NewGuid());
        }
        var currentItems = groundState.CurrentPassiveItems();
        var packet42003 = DungeonPackets.StartMap(entry with { StartMap = plan42003.Room.Map }, plan42003, 7, passiveItems: currentItems);
        int at = 19 + (plan42003.Monsters.Count + plan42003.SpecialObjects.Count) * 22;
        That(currentItems.Length == 4 && packet42003[at] == 4 &&
            Enumerable.Range(0, 4).All(i => packet42003[at + 1 + i * 21] == i &&
                BinaryPrimitives.ReadUInt32LittleEndian(packet42003.AsSpan(at + 6 + i * 21)) == 3341),
            "格兰迪42003房间NOTI 29精准携带4条AssociationSlot 0..3与3341魔刹石条目（不混入42009）");
        var directPending = run.PrepareConfirmedDeath(authority.Death(run.Snapshot.Identity, directMonster.ObjectKey, seq++)).Pending!;
        var monsterLoot = groundState.GetOrFreezeAssets(directPending, () => [new(null, 50)]);
        var directPlan = DungeonDirectPickupPlan.Create(reserved, directPending, monsterLoot, reserved.Inventory,
            resources.ItemResources.Items, resources.ItemResources.EpicPieces, true, Now, TimeProvider.System, resources.ItemResources.GoldLimits);
        var directCommit = repository.CommitDungeonGrowth(owner, reserved, run, directPending,
            new("grandine-direct", DungeonKillExperienceCatalog.ResourcePath, directMonster.MonsterId, 84, 1),
            SelfTestCatalogs.Growth(resources.Archive), monsterLoot, directPickup: directPlan);
        That(run.ConfirmCommittedDeath(directPending).Outcome == DungeonRunOutcome.Accepted &&
            groundState.PublishCommitted(directPending, monsterLoot, directCommit.DirectPickup.GroundKeys) &&
            directPlan.Entries.Length == 1 && directCommit.Character.Inventory.Gold == reserved.Inventory.Gold + 50 &&
            groundState.CurrentPassiveItems().Length == 4,
            "开启助手直入包清怪直领怪物掉落后，42003建筑物PassiveOrigin魔刹石不被提前发放或直入包清走");
        var first = groundState.FindAvailable(run.Snapshot.Identity, currentItems[0].Reservation.GroundKey)!;
        var prep = groundState.PreparePickup(run.Snapshot.Identity, first)!;
        var pickupPlan = DungeonPickupPlanning.Item(directCommit.Character, first.Content, resources.ItemResources.Items.Get(3341),
            resources.ItemResources.GoldLimits, resources.ItemResources.EpicPieces, Now);
        var commit = repository.CommitDungeonPickup(owner, directCommit.Character, prep, pickupPlan.Plan!);
        That(pickupPlan.Accepted && groundState.ConfirmPickup(prep) &&
            commit.Character.Inventory.Items.Count(item => item.Core.ItemId == 3341) >
            directCommit.Character.Inventory.Items.Count(item => item.Core.ItemId == 3341),
            "开启助手直入包后格兰迪42003建筑物魔刹石仍保持Available并可经普通CMD 43拾取入包");
    }

    sealed class GrandineCombatAuthority : DungeonCombatAuthority
    {
        public ConfirmedDungeonMonsterDeath Death(DungeonRunIdentity identity, ushort key, long sequence)
            => ConfirmDeath(identity, Guid.NewGuid(), key, sequence);
    }
}
