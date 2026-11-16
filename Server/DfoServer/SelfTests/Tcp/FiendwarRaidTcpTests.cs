using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.GameWorld.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FiendwarRaidTcpTests
{
    static uint[] FacilityIds(IEnumerable<WirePacket> frames) => frames
        .Where(frame => frame is { Kind: 0, Opcode: 1530 }).SelectMany(frame =>
        {
            That(frame.Body.Length > 0 && frame.Body.Length == 1 + frame.Body[0] * 8,
                "真实设施同步保留原生1530完整计数和八字节行");
            return Enumerable.Range(0, frame.Body[0]).Select(index => U32(frame.Body, 1 + index * 8));
        }).Where(id => id is >= 81 and <= 88).ToArray();

    static (byte Area, byte Kind, uint End, uint Duration)[] TimerRows(byte[] body)
    {
        That(body.Length > 0 && body.Length == 1 + body[0] * 10, "真实1528保留完整计数及十字节行");
        var rows = Enumerable.Range(0, body[0]).Select(index =>
        {
            int at = 1 + index * 10;
            return (Area: body[at], Kind: body[at + 1], End: U32(body, at + 2), Duration: U32(body, at + 6));
        }).ToArray();
        That(rows.Select(row => (row.Area, row.Kind)).Distinct().Count() == rows.Length,
            "同一真实1528不含重复area/kind行");
        return rows;
    }

    // 轮转真实迷宫，确保每种人数都经过光、暗及核心原资源；不依赖随机碰巧抽到目标房。
    sealed class MazeCoverageRandom : Random
    {
        int next;
        public override int Next(int maxValue) => maxValue > 0 ? next++ % maxValue : base.Next(maxValue);
    }
    internal static void VerifyConsumable(TcpTestFixture fixture, TcpPeer peer, bool accepted, uint check,
        int itemId = 10312385)
    {
        var source = fixture.Query("SELECT s.slot_index,i.item_uid,i.item_core FROM character_inventory_items i JOIN character_inventory_slots s USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=0 AND json_extract(i.item_core,'$.ItemId')=$p1", peer.Id, itemId).Single();
        ushort slot = Convert.ToUInt16(source[0]);
        long uid = Convert.ToInt64(source[1]);
        var before = System.Text.Json.JsonSerializer.Deserialize<ItemCore>((string)source[2])!;
        long audits = Convert.ToInt64(fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE character_id=$p0", peer.Id)[0][0]);
        long revision = Convert.ToInt64(fixture.Query("SELECT revision FROM characters WHERE id=$p0", peer.Id)[0][0]);
        peer.Send(44, Build(writer => { writer.Write(slot); writer.Write((byte)0); writer.Write(check); writer.Write(itemId); writer.Write(0); }));
        var rows = AntonTcpProbe.Barrier(peer, "fiendwar consumable");
        Bytes(rows.Single(row => row is { Kind: 1, Opcode: 44 }).Body,
            Build(writer => { writer.Write(accepted ? (byte)1 : (byte)0); writer.Write(accepted ? slot : (ushort)123);
                writer.Write((byte)0); writer.Write(check); writer.Write(itemId); }),
            "真实44完整回应物品使用，保留源槽和核验值");
        That(!rows.Any(row => row is { Kind: 0, Opcode: 14 }), "药品成功由ACK自扣，拒绝也不重复发送源14");
        var after = System.Text.Json.JsonSerializer.Deserialize<ItemCore>((string)fixture.Query(
            "SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", uid)[0][0])!;
        That(after == (accepted ? before with { Value = before.Value - 1 } : before) &&
            Convert.ToInt64(fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE character_id=$p0", peer.Id)[0][0]) == audits + (accepted ? 1 : 0),
            "药品只在合法场景实际扣原UID一瓶并提交一条审计，拒绝保留完整Core和审计");
        That(accepted || Convert.ToInt64(fixture.Query("SELECT revision FROM characters WHERE id=$p0", peer.Id)[0][0]) == revision,
            "使用拒绝不修改角色持久revision");
    }

    internal static void VerifyBlockedLegacyConsumable(TcpTestFixture fixture, TcpPeer peer)
    {
        var source = fixture.Query("SELECT s.slot_index,i.item_uid,i.item_core FROM character_inventory_items i JOIN character_inventory_slots s USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=0 AND json_extract(i.item_core,'$.ItemId')=7180", peer.Id).Single();
        string before = System.Text.Json.JsonSerializer.Serialize(fixture.Query(
            "SELECT revision,revive_coins,(SELECT count(*) FROM inventory_audit_log WHERE character_id=$p0) FROM characters WHERE id=$p0", peer.Id));
        peer.Send(30, BitConverter.GetBytes(Convert.ToUInt16(source[0])));
        var rows = AntonTcpProbe.Barrier(peer, "fiendwar legacy consumable");
        Bytes(rows.Single(row => row is { Kind: 1, Opcode: 30 }).Body, [0, 19, 0],
            "漩涡正式实例拒绝非44币券入口，不能绕过专用消耗品门禁");
        That(!rows.Any(row => row is { Kind: 0, Opcode: 14 }) &&
            Equals(fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", source[1])[0][0], source[2]) &&
            System.Text.Json.JsonSerializer.Serialize(fixture.Query(
                "SELECT revision,revive_coins,(SELECT count(*) FROM inventory_audit_log WHERE character_id=$p0) FROM characters WHERE id=$p0", peer.Id)) == before,
            "拒绝币券保留原UID/Core、复活币、revision和审计，不先发钱包或源物品通知");
    }

    internal static async Task RunBattlePassTeamDeathAsync(ServerOptions source, string root, TcpTestResources resources)
        => await RunBattlePassTeamFixtureAsync(source, root, resources, 0);

    internal static async Task RunBattlePassTeamBoundaryAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await RunBattlePassTeamFixtureAsync(source, Path.Combine(root, "rollback"), resources, 1);
        await RunBattlePassTeamFixtureAsync(source, Path.Combine(root, "writer"), resources, 2);
    }

    static async Task RunBattlePassTeamFixtureAsync(ServerOptions source, string root, TcpTestResources resources, int probeCase)
    {
        var start = DateTimeOffset.Parse("2026-10-29T06:00:00+08:00");
        var policy = new BattlePassMissionPolicy("fiendwar-team-death-fixture", start, BattlePassCatalog.Load(resources.Archive));
        var now = Enumerable.Range(0, policy.Days).Select(day => start.AddDays(day).AddHours(2))
            .First(at => policy.Active(at).Any(row => row.Key.Category == 0 && row.Key.Id == 1));
        var clock = new LukeRaidClockTests.Clock(now);
        source = source with { BattlePassSeasonKey = policy.SeasonKey, BattlePassSeasonStart = start };
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "fiendwar-team-death"), resources: resources,
            clock: clock, fiendwarMazeRandom: new MazeCoverageRandom());
        await fixture.StartAsync();
        var raid = RaidCatalog.Load(resources.Archive).PrepareResources(resources.Archive,
            SelfTestCatalogs.Dungeons(resources.Archive), resources.ItemResources.Items).Find(2)!.Resources!;
        VerifyParties(fixture, resources, raid, new CharacterRepository(fixture.Database), clock, 4, policy, probeCase);
    }

    internal static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        FiendwarChannelTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
        var clock = new LukeRaidClockTests.Clock();
        DatabaseSchemaTests.FiendwarUpgrade(Path.Combine(root, "fiendwar-schema"));
        DatabaseSchemaTests.RaidGuildContributionUpgrade(Path.Combine(root, "fiendwar-schema"));
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "fiendwar-flow"), resources: resources, clock: clock,
            fiendwarMazeRandom: new MazeCoverageRandom());
        await fixture.StartAsync();
        var repository = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire("fiendflow", () => { }))
        {
            var point = new Location(38, 0, 629, 196);
            var candidate = CharacterCreation.Prepare("FiendFlow", resources.Characters.Get(0), point, point, resources.Learning.Get);
            var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
            var role = repository.Create(owner, candidate with { Level = 95, AcceptedStoryLevel = 95,
                CompletedQuests = [8672], InitialLearning = learning });
            var items = resources.ItemResources;
            var funded = InventoryService.Commit(repository, owner, role,
                new InventoryService(items.Items, items.GoldLimits, items.EpicPieces).Grant(role, [new(10306760, 2)]));
            repository.CommitInventory(owner, funded, new(funded.Inventory, funded.Inventory with { Gold = 1_000_000 }, "fixture_fiendwar_shop_gold"));
        }
        var raid = RaidCatalog.Load(resources.Archive).PrepareResources(resources.Archive,
            SelfTestCatalogs.Dungeons(resources.Archive), resources.ItemResources.Items).Find(2)!.Resources!;
        VerifyTownScopes(fixture, resources, repository, raid);
        var fieldEnemies = new HashSet<int>();
        var fieldMonsters = new HashSet<int>();
        var clearedAreas = new HashSet<int>();
        using var peer = Open(fixture, "fiendflow", gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
        peer.Select();
        Read("selected");
        BuyMerchant(false, "not started");
        peer.Send(1426, []);
        That(Read("recruitment").Any(packet => packet is { Kind: 0, Opcode: 23 } && packet.Body[2] == 57 && packet.Body[3] == 1),
            "真实1426进入57/1招募街区，不进入普通115");
        var waiting = resources.Towns.Entrance(new(57, 1, 0, 0), new(57, 2, 0, 0), new HashSet<int> { 8672 })!;
        That(waiting is not null, "原候战门存在真实到达坐标");
        peer.Send(36, Area(57, 2, waiting!.X, waiting.Y, 57, 1));
        Read("waiting without raid");
        That(fixture.Query("SELECT town,area FROM characters WHERE id=$p0", peer.Id) is [[57L, 1L]], "未建团不能进入候战区");
        peer.Send(36, Area(115, 0, 1301, 428, 57, 1));
        Read("normal cross route");
        That(fixture.Query("SELECT town,area FROM characters WHERE id=$p0", peer.Id) is [[57L, 1L]], "漩涡频道伪造36不能串入普通超时空之战");
        peer.Send(664, Build(writer => { writer.Write((byte)2); writer.Write(5u); writer.Write("fiend"u8); writer.Write(new byte[] { 0, 0, 0, 7 }); }));
        That(Read("created").Any(packet => packet is { Kind: 1, Opcode: 664, Body: [1, ..] }), "无公会真实创建漩涡攻坚队");
        peer.Send(36, Area(57, 2, waiting.X, waiting.Y, 57, 1));
        That(Read("waiting with raid").Any(packet => packet is { Kind: 0, Opcode: 23 } && packet.Body[2] == 57 && packet.Body[3] == 2) &&
            fixture.Query("SELECT count(*) FROM character_raid_runs WHERE character_id=$p0", peer.Id) is [[0L]],
            "已建团未开战可进57/2候战，未提前扣票或创建战斗账本");
        peer.Send(666);
        var started = Read("started");
        That(started.Any(packet => packet is { Kind: 1, Opcode: 666, Body: [1] }), "单人不编固定分队即可正式开战");
        That(started.Any(packet => packet is { Kind: 0, Opcode: 1522, Body: [] }), "漩涡开战使用原生空体1522");
        That(started.Any(packet => packet is { Kind: 0, Opcode: 1525 }), "开战发布真实战场成员位置");
        var initialSymbols = started.Last(packet => packet is { Kind: 0, Opcode: 1530 }).Body;
        That(initialSymbols.Length == 1 + initialSymbols[0] * 8 &&
            Enumerable.Range(0, initialSymbols[0]).All(index => U32(initialSymbols, 1 + index * 8) != 102),
            "漩涡开战保留原生1530状态行，省略击杀全员的102零执行事件");
        That(FacilityIds(started).Order().SequenceEqual(Enumerable.Range(81, 8).Select(id => (uint)id)),
            "真实START之后首次完整同步八个设施状态");
        That(started.Any(packet => packet is { Kind: 0, Opcode: 1528 } && packet.Body[0] > 0),
            "正式开战即发布原生1528兵线与设施时钟");
        That(fixture.Query("SELECT raid_type,state FROM character_raid_runs WHERE character_id=$p0", peer.Id) is [[2L, 0L]],
            "漩涡费用与类型2生命周期共同提交");
        peer.Send(666);
        var replayed = Read("start replay");
        That(replayed.Any(packet => packet is { Kind: 1, Opcode: 666, Body: [1] }), "重复开战回放原成功");
        That(FacilityIds(replayed).Length == 0, "重复开战回放不重复设施消息");
        That(fixture.Query("SELECT count(*) FROM character_raid_runs WHERE character_id=$p0", peer.Id) is [[1L]], "重复开战不新增账本");

        int area = 2;
        var merchant = started.Last(packet => packet is { Kind: 0, Opcode: 1529 }).Body;
        That(merchant.Length == 5 && raid.Fiendwar!.MerchantPositions.Any(row => row.Area == merchant[0]),
            "商人区域来自原资源并提供完整停留秒数");
        Travel(merchant[0]);
        BuyMerchant(true, "at merchant");
        Travel(raid.Fiendwar!.Areas[area].Neighbours.First(next => next is not (30 or 31) &&
            !fieldEnemies.Contains(next) && !fieldMonsters.Contains(next)));
        BuyMerchant(false, "left merchant");
        Travel(2);
        Travel(15, clearEncounter: false);
        var report = new AntonTcpProbe.AntonProbeReport();
        var beforeRadarEvents = fixture.Events();
        int eventsBeforeRadar = beforeRadarEvents.Length;
        var originalTimers = beforeRadarEvents.Where(row => row.GetProperty("Kind").GetString() == "send")
            .Select(row => row.GetProperty("Detail")).Where(detail => detail.GetProperty("Opcode").GetInt32() == 1528)
            .SelectMany(detail => TimerRows(Convert.FromHexString(detail.GetProperty("Body").GetString()!)))
            .GroupBy(row => (row.Area, row.Kind)).Select(group => group.Last()).ToArray();
        var expectedTimerRestores = originalTimers.Where(row => row.Kind == 0 && fieldEnemies.Contains(row.Area))
            .OrderBy(row => row.Area).ToArray();
        That(expectedTimerRestores.Length > 0 && expectedTimerRestores.All(row => row.End > 0 && row.Duration > 0),
            "雷达前剩余敌军推进计时有真实已成功写出的非零水位");
        int radarDungeon = raid.Fiendwar!.Areas[15].DungeonId;
        // 漩涡清图同步原生战况；不用安徒恩586或legacy117确认作为成功条件。
        AntonTcpProbe.Enter(peer, raid.EntryCatalog!, radarDungeon, report, clear: true, requireClearNotice: false);
        var radarEvents = fixture.Events().Skip(eventsBeforeRadar).ToArray();
        var radarClears = radarEvents.Where(row => row.GetProperty("Kind").GetString() == "formal_dungeon_death")
            .Select(row => row.GetProperty("Detail"))
            .Where(detail => detail.TryGetProperty("ClearFact", out var fact) &&
                fact.ValueKind == System.Text.Json.JsonValueKind.Object &&
                fact.GetProperty("DungeonId").GetUInt32() == (uint)radarDungeon).ToArray();
        That(radarClears.Length == 1 && radarClears[0].GetProperty("Outcome").GetInt32() == 0 &&
            radarClears[0].GetProperty("ClearFact").GetProperty("ConfirmedDeathEvents").GetArrayLength() > 0,
            "雷达真实39被接受并生成一次正式ClearFact，117不重复产生通关事实");
        var clearIdentity = radarClears.Single().GetProperty("ClearFact").GetProperty("Identity");
        string? radarRun = clearIdentity.GetProperty("InstanceId").GetString();
        That(radarEvents.Where(row => row.GetProperty("Kind").GetString() == "raid_run_clear")
            .Select(row => row.GetProperty("Detail")).Any(detail =>
                detail.GetProperty("Run").GetString() == radarRun &&
                detail.GetProperty("Dungeon").GetUInt32() == (uint)radarDungeon &&
                detail.GetProperty("AfterRevision").GetInt64() > detail.GetProperty("BeforeRevision").GetInt64() &&
                detail.GetProperty("State").GetString() == "Fighting"),
            "同一正式Run清图推进漩涡战况revision，保持整团Fighting");
        var radarTimerClears = radarEvents.Where(row => row.GetProperty("Kind").GetString() == "send")
            .Select(row => row.GetProperty("Detail")).Where(detail => detail.GetProperty("Opcode").GetInt32() == 1528)
            .Select(detail => TimerRows(Convert.FromHexString(detail.GetProperty("Body").GetString()!)))
            .Where(rows => rows.Any(row => row is { Area: 15, Kind: 12, End: 0, Duration: 0 })).ToArray();
        That(radarTimerClears.Length == 1, "雷达通关仅一次实发区域15种类12完整计时清零行");
        var clearedTimers = radarTimerClears.Single();
        That(clearedTimers.Length == 1 + expectedTimerRestores.Length &&
            clearedTimers.Where(row => row.Kind == 0).OrderBy(row => row.Area).SequenceEqual(expectedTimerRestores),
            "同一1528清除雷达局部计时，并按雷达前原End/Duration恢复剩余敌军推进计时，无无关行");
        That(fixture.Query("SELECT state FROM character_raid_runs WHERE character_id=$p0", peer.Id) is [[0L]],
            "雷达清图与正常退场不冒充整团胜利");
        foreach (int count in new[] { 1, 4, 8 }) VerifyParties(fixture, resources, raid, repository, clock, count);

        void BuyMerchant(bool expected, string action)
        {
            var before = fixture.Query("SELECT gold FROM characters WHERE id=$p0", peer.Id);
            peer.Send(21, Build(writer => { writer.Write(10312384); writer.Write(1); writer.Write(305); writer.Write(626); }));
            var ack = Read("merchant " + action).Single(row => row is { Kind: 1, Opcode: 21 });
            That(ack.Body[0] == (expected ? 1 : 0), "随机商人真实购买资格：" + action);
            var after = fixture.Query("SELECT gold FROM characters WHERE id=$p0", peer.Id);
            That(expected ? Convert.ToInt64(after[0][0]) < Convert.ToInt64(before[0][0]) : Equals(after[0][0], before[0][0]),
                "商人实际购买扣费，拒绝不扣费：" + action);
        }
        void Travel(int target, bool clearEncounter = true)
        {
        for (int budget = 0; area != target; budget++)
        {
        That(budget < 60, "按实际兵线逐区移动在完整地图预算内抵达目标");
        var previous = FindPath(allowEnemies: false);
        if (!previous.ContainsKey(target)) previous = FindPath(allowEnemies: true);
        That(previous.ContainsKey(target), "原生地图存在合法目标路线，空路被封时正常清沿途真实遭遇");
        var path = new List<int>();
        for (int step = target; step != area; step = previous[step]) path.Add(step);
        int next = path[^1];
        Dictionary<int, int> FindPath(bool allowEnemies)
        {
        var queue = new Queue<int>(); queue.Enqueue(area);
        var links = new Dictionary<int, int> { [area] = -1 };
        while (queue.TryDequeue(out int current) && !links.ContainsKey(target))
            foreach (int node in raid.Fiendwar!.Areas[current].Neighbours.Where(node => node == target ||
                node is not (30 or 31) && (allowEnemies || !fieldEnemies.Contains(node) && !fieldMonsters.Contains(node))))
                if (links.TryAdd(node, current)) queue.Enqueue(node);
        return links;
        }
            var destination = new Location(57, checked((byte)next), 0, 0);
            var arrival = resources.Towns.Entrance(new(57, checked((byte)area), 0, 0), destination, new HashSet<int> { 8672 });
            That(arrival is not null, "资源有真实相邻区域落点：" + area + "->" + next);
            peer.Send(36, Area(57, checked((byte)next), checked((ushort)arrival!.X), checked((ushort)arrival.Y), 57, checked((ushort)area)));
            var moved = Read("move " + next);
            That(moved.Any(packet => packet is { Kind: 0, Opcode: 23 } && packet.Body[2] == 57 && packet.Body[3] == next),
                "真实36沿三路战场移动：" + area + "->" + next);
            area = next;
            if ((clearEncounter || next != target) && moved.Any(packet => packet is { Kind: 0, Opcode: 28 }))
            {
                int dungeon = raid.Fiendwar!.Areas[next].DungeonId;
                int boundary = fixture.Events().Length;
                var travelReport = new AntonTcpProbe.AntonProbeReport { Observe = packet => Observe([packet]) };
                AntonTcpProbe.Enter(peer, raid.EntryCatalog!, dungeon, travelReport, clear: true, requireClearNotice: false);
                That(fixture.Events().Skip(boundary).Any(row => row.GetProperty("Kind").GetString() == "formal_dungeon_death" &&
                    row.GetProperty("Detail").TryGetProperty("ClearFact", out var fact) &&
                    fact.ValueKind == System.Text.Json.JsonValueKind.Object && fact.GetProperty("DungeonId").GetUInt32() == (uint)dungeon &&
                    row.GetProperty("Detail").GetProperty("Outcome").GetInt32() == 0),
                    "商人与敌军同区或路线被封时先以真实39完成沿途遭遇，不在Loading或Dungeon放宽购买");
                That(peer.SavedTownPosition().Area == next,
                    "正常42回到遭遇所在原地区，再继续路线或真实商店购买");
                clearedAreas.Add(next);
                Read("cleared target encounter " + next);
            }
        }
        }

        List<WirePacket> Read(string action)
        {
            var rows = AntonTcpProbe.Barrier(peer, "fiendwar " + action);
            Observe(rows);
            return rows;
        }
        void Observe(IEnumerable<WirePacket> rows)
        {
            foreach (var frame in rows.Where(frame => frame is { Kind: 0, Opcode: 1526 or 1527 }))
            {
                int width = frame.Opcode == 1526 ? 10 : 14;
                That(frame.Body.Length == 1 + frame.Body[0] * width, "主流程按完整原生兵线通知选择路线");
                var units = frame.Opcode == 1526 ? fieldMonsters : fieldEnemies;
                for (int index = 0; index < frame.Body[0]; index++)
                {
                    int at = 1 + index * width;
                    if (U32(frame.Body, at + 6) == 1) units.Add(frame.Body[at]);
                    else if (U32(frame.Body, at + 6) == 2) units.Remove(frame.Body[at]);
                    else That(false, "主流程兵线仅接受原生增删操作");
                }
            }
        }
    }

    // 共用本组已经启动的Runtime、资源及数据库；不为同屏用例再次冷启动战场。
    static void VerifyTownScopes(TcpTestFixture fixture, TcpTestResources resources, CharacterRepository repository, RaidResources raid)
    {
        var peers = new List<TcpPeer>();
        int movement = 0;
        GameSession[] Sessions()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var host = typeof(TcpTestFixture).GetField("runtimeHost", flags)!.GetValue(fixture)!;
            var protocol = host.GetType().GetFields(flags).Select(field => field.GetValue(host))
                .OfType<DfoServer.Network.Protocol.GameProtocolHandler>().Single();
            var directory = typeof(DfoServer.Network.Protocol.GameProtocolHandler).GetFields(flags)
                .Select(field => field.GetValue(protocol)).OfType<OnlineSessionDirectory>().Single();
            return Enumerable.Range(0, peers.Count).Select(index => directory.Find("fwscope" + index)!).ToArray();
        }
        List<WirePacket>[] ReadAll(int sender)
        {
            var result = peers.Select(_ => new List<WirePacket>()).ToArray();
            foreach (int index in Enumerable.Range(0, peers.Count).OrderBy(index => index == sender ? 0 : 1))
                result[index].AddRange(AntonTcpProbe.Barrier(peers[index], "fiendwar town scope"));
            return result;
        }
        bool Has(List<WirePacket> rows, ushort opcode, ushort actor) => rows.Any(row =>
            row is { Kind: 0 } && row.Opcode == opcode && row.Body.Length >= 2 && U16(row.Body, 0) == actor);
        void Join(int leader, int member)
        {
            peers[leader].Send(10, AntonRaidTcpTests.Peer(peers[member].Id, 0, true)); ReadAll(leader);
            peers[member].Send(11, AntonRaidTcpTests.Peer(peers[leader].Id, 0, false));
            That(ReadAll(member)[member].Any(row => row is { Kind: 1, Opcode: 11, Body: [1, ..] }), "真实邀请加入本团");
        }
        void Travel(int index, byte area)
        {
            var peer = peers[index]; var from = peer.SavedTownPosition();
            var landing = resources.Towns.Entrance(from, new(57, area, 0, 0), new HashSet<int> { 8672 })
                ?? throw new InvalidDataException("同屏回归缺少真实地区门");
            peer.Send(36, Area(57, area, landing.X, landing.Y, 57, from.Area));
            var rows = ReadAll(index);
            That(peer.SavedTownPosition().Town == 57 && peer.SavedTownPosition().Area == area, "真实36提交同屏目标地区");
            if ((index & 1) != 0)
                That(Has(rows[index], 23, peers[index - 1].Id), "后进入的同团队员建立先进入队长的地图实体");
            That(rows[index].All(row => row is not { Kind: 0, Opcode: 6 }), "同屏旅行不删除团队Actor/队伍槽");
        }
        void MoveAndCheck(int index, bool publicArea)
        {
            var peer = peers[index]; var point = peer.SavedTownPosition();
            ushort speed = checked((ushort)(137 + movement++));
            peer.Send(35, Build(w => { w.Write(point.X); w.Write(point.Y); w.Write((byte)5); w.Write(speed); }));
            var rows = ReadAll(index);
            foreach (int receiver in Enumerable.Range(0, peers.Count).Where(value => value != index))
                That(Has(rows[receiver], 22, peer.Id) == (publicArea || receiver / 2 == index / 2),
                    "真实位置只广播同团，公共街区恢复所有账号：" + index + "->" + receiver);
        }
        try
        {
            for (int index = 0; index < 4; index++)
            {
                string account = "fwscope" + index;
                using var owner = new AccountOwners().Acquire(account, () => { });
                var point = new Location(38, 0, 629, 196);
                var candidate = CharacterCreation.Prepare("FwScope" + index, resources.Characters.Get(0), point, point, resources.Learning.Get);
                var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
                var role = repository.Create(owner, candidate with { Level = 95, AcceptedStoryLevel = 95,
                    CompletedQuests = [8672], InitialLearning = learning });
                var items = resources.ItemResources;
                InventoryService.Commit(repository, owner, role, new InventoryService(items.Items, items.GoldLimits, items.EpicPieces)
                    .Grant(role, [new(10306760, 2)]));
                var peer = Open(fixture, account, gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
                peers.Add(peer); peer.Select(); ReadAll(index);
                peer.Send(1426, []); ReadAll(index);
            }
            That(peers.Select(peer => peer.Id).Distinct().Count() == 4, "两团使用四个不同账号和真实角色");
            MoveAndCheck(0, true);
            foreach (int leader in new[] { 0, 2 })
            {
                peers[leader].Send(664, Build(w => { w.Write((byte)2); w.Write(Name("scope" + leader)); w.Write(new byte[] { 0, 0, 0, 7 }); }));
                That(ReadAll(leader)[leader].Any(row => row is { Kind: 1, Opcode: 664, Body: [1, ..] }), "真实创建两个独立漩涡团队");
                Join(leader, leader + 1);
            }
            for (int i = 0; i < peers.Count; i++) Travel(i, 2);
            var sessions = Sessions();
            RaidTownScope Capture(int index) => sessions[index].CaptureRaidTownScope(sessions[index].Selected!);
            var waitingScopes = Enumerable.Range(0, 4).Select(Capture).ToArray();
            That(waitingScopes.All(scope => scope.IsCurrent) && waitingScopes[0].Scene == waitingScopes[1].Scene &&
                waitingScopes[2].Scene == waitingScopes[3].Scene && waitingScopes[0].Scene != waitingScopes[2].Scene,
                "真实Session捕获原聚合的同团身份，异团scope键不同");
            const System.Reflection.BindingFlags privateFields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var registry = (RaidRegistry)typeof(GameSession).GetField("raidRegistry", privateFields)!.GetValue(sessions[0])!;
            var originalParty = registry.FindCurrent(sessions[0], sessions[0].SelectionEpoch)!;
            MoveAndCheck(0, false); MoveAndCheck(2, false);
            peers[0].Send(665, Build(w => w.Write(peers[1].Id)));
            var kicked = ReadAll(0);
            That(peers[1].SavedTownPosition() is { Town: 57, Area: 1 } &&
                kicked[1].Any(row => row is { Kind: 1, Opcode: 665, Body: [1, 1] }), "候战踢人精确返回公共招募区");
            That(!waitingScopes[1].IsCurrent && waitingScopes[0].IsCurrent && waitingScopes[2].IsCurrent,
                "真实踢人只失效被踢原成员token，原团及他团不误失效");
            Join(0, 1); Travel(1, 2);
            var rejoined = Capture(1);
            That(rejoined.IsCurrent && !ReferenceEquals(rejoined.Member, waitingScopes[1].Member), "真实重新加入取得新成员发布token");
            peers[1].Send(665, Build(w => w.Write(peers[1].Id))); ReadAll(1);
            That(peers[1].SavedTownPosition() is { Town: 57, Area: 1 }, "主动退团同样返回公共招募区");
            That(!rejoined.IsCurrent, "主动退团同步撤销本次原成员token");
            Join(0, 1); Travel(1, 2);

            var occupied = new HashSet<int>();
            var beforeStart = Enumerable.Range(0, 4).Select(Capture).ToArray();
            foreach (int leader in new[] { 0, 2 })
            {
                peers[leader].Send(666);
                var started = ReadAll(leader);
                That(started[leader].Any(row => row is { Kind: 1, Opcode: 666, Body: [1] }) &&
                    new[] { leader, leader + 1 }.All(index => started[index].Any(row => row is { Kind: 0, Opcode: 1522 })),
                    "两个双成员团队都在同地实际开战，保留本人和队员必要通知");
                foreach (int index in new[] { leader, leader + 1 })
                {
                    That(!Has(started[index], 6, peers[index ^ 1].Id), "同地开战Hide不删除本团队伍Actor");
                    var current = Capture(index);
                    That(!beforeStart[index].IsCurrent && current.IsCurrent && current.Scene.Started is not null &&
                        ReferenceEquals(current.Scene.Raid, beforeStart[index].Scene.Raid) &&
                        !ReferenceEquals(current.Member, beforeStart[index].Member), "真实START保留团生命周期并轮换候战成员token");
                }
                foreach (var frame in started[leader].Where(row => row is { Kind: 0, Opcode: 1526 or 1527 }))
                {
                    int width = frame.Opcode == 1526 ? 10 : 14;
                    That(frame.Body.Length == 1 + frame.Body[0] * width, "开战兵线采用现有真实通知读宽");
                    for (int at = 1; at < frame.Body.Length; at += width)
                        if (U32(frame.Body, at + 6) == 1) occupied.Add(frame.Body[at]);
                }
            }
            MoveAndCheck(0, false); MoveAndCheck(2, false);
            byte empty = checked((byte)raid.Fiendwar!.Areas[2].Neighbours.First(next => next is not (30 or 31) && !occupied.Contains(next)));
            for (int i = 0; i < peers.Count; i++) Travel(i, empty);
            MoveAndCheck(0, false); MoveAndCheck(2, false);
            for (int i = 0; i < peers.Count; i++) Travel(i, 2);
            MoveAndCheck(0, false); MoveAndCheck(2, false);
            for (int i = 0; i < peers.Count; i++)
            {
                peers[i].Send(665, Build(w => w.Write(peers[i].Id))); ReadAll(i);
                That(peers[i].SavedTownPosition() is { Town: 57, Area: 1 }, "开战退团沿原路径回公共区域");
            }
            MoveAndCheck(0, true);
            That(!originalParty.TownIdentity.IsCurrent && beforeStart.All(scope => !scope.IsCurrent),
                "真实末位离团使原团生命周期及全部旧发布资格失效");
            // 只压到既有分配器的回绕边界，不创建65535个团；分配与新建仍由真实664执行。
            var next = (Dictionary<DfoServer.GameWorld.Channels.ChannelIdentity, ushort>)typeof(RaidRegistry)
                .GetField("next", privateFields)!.GetValue(registry)!;
            lock (typeof(RaidRegistry).GetField("gate", privateFields)!.GetValue(registry)!)
                next[originalParty.Channel] = checked((ushort)((originalParty.Key & 0xFFFF) - 1));
            peers[0].Send(664, Build(w => { w.Write((byte)2); w.Write(Name("scopeReuse")); w.Write(new byte[] { 0, 0, 0, 7 }); }));
            var recreated = ReadAll(0)[0].Single(row => row is { Kind: 1, Opcode: 664, Body: [1, ..] });
            var replacement = registry.FindCurrent(sessions[0], sessions[0].SelectionEpoch)!;
            That(U32(recreated.Body, 1) == originalParty.Key && !ReferenceEquals(replacement.TownIdentity, originalParty.TownIdentity),
                "真实分配器复用旧Key时新团仍取得独立生命周期");
            Join(0, 1); Travel(0, 2); Travel(1, 2); MoveAndCheck(0, false);
            for (int index = 0; index < 2; index++)
            {
                peers[index].Send(665, Build(w => w.Write(peers[index].Id))); ReadAll(index);
            }
        }
        finally { foreach (var peer in peers) peer.Dispose(); }
    }
}
