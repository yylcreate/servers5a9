using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Protocol;
using DfoServer.Network.Parsers;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class FiendwarNeutralTcpTests
{
    internal static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        int before = Count;
        var clock = new LukeRaidClockTests.Clock();
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "fiendwar-neutral"),
            resources: resources, clock: clock);
        await fixture.StartAsync();

        var repository = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire("fiendneutral", () => { }))
        {
            var point = new Location(38, 0, 629, 196);
            var candidate = CharacterCreation.Prepare("FiendNeutral", resources.Characters.Get(0), point, point, resources.Learning.Get);
            var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
            var role = repository.Create(owner, candidate with
            {
                Level = 95,
                AcceptedStoryLevel = 95,
                CompletedQuests = [8672],
                InitialLearning = learning
            });
            var items = resources.ItemResources;
            InventoryService.Commit(repository, owner, role,
                new InventoryService(items.Items, items.GoldLimits, items.EpicPieces).Grant(role, [new(10306760, 2), new(1000, 2)]));
        }

        var raid = RaidCatalog.Load(resources.Archive).PrepareResources(resources.Archive,
            SelfTestCatalogs.Dungeons(resources.Archive), resources.ItemResources.Items).Find(2)!.Resources!;

        var fieldEnemies = new HashSet<int>();
        var fieldMonsters = new HashSet<int>();
        using var peer = Open(fixture, "fiendneutral", gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
        peer.Select();
        Read("selected");
        peer.Send(1426, []);
        That(Read("recruitment").Any(packet => packet is { Kind: 0, Opcode: 23 } && packet.Body[2] == 57 && packet.Body[3] == 1),
            "1426 进入 57/1 招募区");

        var waiting = resources.Towns.Entrance(new(57, 1, 0, 0), new(57, 2, 0, 0), new HashSet<int> { 8672 })!;
        peer.Send(36, Area(57, 2, waiting.X, waiting.Y, 57, 1));
        Read("waiting");
        peer.Send(664, Build(writer => { writer.Write((byte)2); writer.Write(7u); writer.Write("neutral"u8); writer.Write(new byte[] { 0, 0, 0, 7 }); }));
        That(Read("created").Any(packet => packet is { Kind: 1, Opcode: 664, Body: [1, ..] }), "创建漩涡攻坚队");
        peer.Send(36, Area(57, 2, waiting.X, waiting.Y, 57, 1));
        Read("waiting with raid");
        peer.Send(666);
        That(Read("started").Any(packet => packet is { Kind: 1, Opcode: 666, Body: [1] }), "单人正式开战");

        // 1. 真实未修改 PVF 下推进时间触发 create_monster，走 36 进入纯中立怪区域验证出怪为 107013145(兽人队长)。
        clock.Advance(3);
        Read("tick monster spawn");
        That(fieldMonsters.Any(candidate => !fieldEnemies.Contains(candidate)),
            "真实 create_monster 计时触发后应在战况 1526 刷出纯中立怪区域");
        int neutralArea = fieldMonsters.First(candidate => !fieldEnemies.Contains(candidate));
        int currentArea = 2;
        TravelTo(neutralArea, clearTarget: false);
        var neutralMonsters = EnterAndClearCurrentArea(neutralArea);
        That(neutralMonsters.Contains(107013145u) &&
            !neutralMonsters.Contains(107013152u) &&
            !neutralMonsters.Contains(107013183u),
            "纯中立怪区域真实进图出怪必须包含兽人队长(107013145)，不得出现超合金恶魔(107013152)或测试木桩面霸1号(107013183)");
        Read("after pure neutral clear");
        That(!fieldMonsters.Contains(neutralArea), "击败纯中立怪后 1526 应移除该区域中立怪");

        // 2. 在区域 20 (DGN 291100354) 注入真实 enemy_monster 并存(Enemy Kind 4 + Monster Kind 1)，验证先后进图与战况同步。
        var battle = ProbeBattle();
        InjectArea20Coexistence(battle);
        Read("sync coexistence snapshot");
        That(fieldEnemies.Contains(20) && fieldMonsters.Contains(20), "并存场景 1527 与 1526 同时包含区域 20");

        TravelTo(20, clearTarget: false);
        var sourcePosition = peer.SavedTownPosition();
        SinglePlayerDungeonRun? capturedSourceRun = null;
        HashSet<ushort>? capturedOldKeys = null;
        SinglePlayerDungeonRun sourceRun;
        HashSet<ushort> oldKeys;
        List<WirePacket> takeoverFrames = [];
        int takeoverStart = -1;
        WirePacket? sourceOffer = null;
        var session = ProbeSession();
        var previousCancel = session.FiendwarTakeoverCancelArrived!;
        var retired = new TaskCompletionSource<AntonRaidBattle.FiendwarTakeover>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FiendwarTakeoverCancelArrived = async transfer =>
        {
            bool written = await previousCancel(transfer);
            retired.TrySetResult(transfer);
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(15));
            return written;
        };
        HashSet<uint> firstMonsters;
        try
        {
            firstMonsters = EnterAndClearCurrentArea(20, segment: true, output: takeoverFrames, beforeClear: () =>
            {
                // Enter内部完成真实FWL与安装后，首个清怪回调尚未上报终杀，才能读取原formal。
                capturedSourceRun ??= ProbeRun();
                capturedOldKeys ??= capturedSourceRun.FiendwarPreviousKeys().ToHashSet();
                // 每房更新真实清怪前水位，最终窗口从末房终杀之前起算，不混入首次36的合法15。
                takeoverStart = takeoverFrames.Count;
                sourceOffer = takeoverFrames.Last(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode, Body.Length: 80 } &&
                    row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer &&
                    new Guid(row.Body.AsSpan(24, 16)) == capturedSourceRun.Snapshot.Identity.InstanceId);
            });
            sourceRun = capturedSourceRun ?? throw new InvalidOperationException("真实入场清怪前未捕获source Run");
            oldKeys = capturedOldKeys ?? throw new InvalidOperationException("真实入场清怪前未捕获source对象键");
            var transfer = await retired.Task.WaitAsync(TimeSpan.FromSeconds(10));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var sourceField = typeof(GameSession).GetField("fiendwarTakeoverSource", flags)!;
            var retiredSource = sourceField.GetValue(session)!;
            var actor = transfer.Pending.Members.Single().Actor;
            That(transfer.Stage == AntonRaidBattle.FiendwarTakeoverStage.Retired &&
                session.GetState() == UserState.DungeonSelect && !session.CheckState(UserStateRequirement.DungeonContext) &&
                session.CheckState(UserStateRequirement.WorldReady) && ReferenceEquals(ProbeRun(), sourceRun),
                "真实中立终点Retire后的Returned只在准确接管凭证下投影为不可战斗的DungeonSelect，不提前安装新Run");
            actor.Owner.Execute(() =>
            {
                sourceField.SetValue(session, null);
                bool rejected = false;
                try { session.GetState(); }
                catch (InvalidOperationException) { rejected = true; }
                finally { sourceField.SetValue(session, retiredSource); }
                That(rejected, "移除精确接管source后普通Returned仍拒绝状态读取，未全局放行");
                return true;
            });
            var original = session.Selected!;
            var beforeRun = sourceRun.Snapshot;
            var fact = sourceRun.ClearFact;
            var formal = typeof(GameSession).GetProperty("formalDungeon", flags)!.GetValue(session)!;
            var ground = (DungeonGroundState)formal.GetType().GetProperty("Ground")!.GetValue(formal)!;
            var beforeGround = ground.Snapshot;
            var occupied = ground.OccupiedKeysSnapshot().Order().ToArray();
            string beforeSql = RetiredSql();
            var discardSource = original.Inventory.Items.Single(item => item.Core.ItemId == 1000);
            byte[] discard = new byte[12];
            BinaryPrimitives.WriteUInt16LittleEndian(discard, 1453);
            BinaryPrimitives.WriteUInt16LittleEndian(discard.AsSpan(2), 266);
            discard[4] = (byte)discardSource.Position.List;
            BinaryPrimitives.WriteUInt16LittleEndian(discard.AsSpan(5), checked((ushort)discardSource.Position.Index));
            BinaryPrimitives.WriteUInt32LittleEndian(discard.AsSpan(7), 1);
            peer.Send(37, new byte[8]);
            takeoverFrames.AddRange(Read("retired old loading"));
            peer.Send(39, FormalDungeonTcpTests.Death(oldKeys.First(key => key != peer.Id), peer.Id, 95));
            takeoverFrames.AddRange(Read("retired old death"));
            peer.Send(47, discard);
            takeoverFrames.AddRange(Read("retired old discard"));
            var afterGround = ground.Snapshot;
            That(ReferenceEquals(session.Selected, original) && ReferenceEquals(sourceRun.ClearFact, fact) &&
                sourceRun.Snapshot.Identity == beforeRun.Identity && sourceRun.Snapshot.Phase == beforeRun.Phase &&
                sourceRun.Snapshot.CurrentMap == beforeRun.CurrentMap && sourceRun.Snapshot.LivingMonsters.SequenceEqual(beforeRun.LivingMonsters) &&
                afterGround.Identity == beforeGround.Identity && afterGround.Map == beforeGround.Map &&
                afterGround.Items.SequenceEqual(beforeGround.Items) && ground.OccupiedKeysSnapshot().Order().SequenceEqual(occupied) &&
                !ground.HasPendingOperation && RetiredSql() == beforeSql && session.CurrentFiendwarKeyPreparation() is null,
                "退休暂停窗口的真实registry 37/39/47不改变Selected、库存、原Run/ClearFact、Ground、SQL或建立半个新场景");

            string RetiredSql() => fixture.Snapshot("SELECT * FROM characters ORDER BY id") +
                fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id") +
                fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") +
                fixture.Snapshot("SELECT * FROM inventory_audit_log ORDER BY rowid");
        }
        finally
        {
            resume.TrySetResult();
            session.FiendwarTakeoverCancelArrived = previousCancel;
        }
        That(firstMonsters.Contains(107013145u) && !firstMonsters.Contains(107013152u),
            "区域20并存时首次进入中立怪兽人队长，选图冻结中立serial");
        takeoverFrames.AddRange(Read("after coexistence first clear"));
        // 释放退休窗口后异步发送泵仍需调度；持续处理真实握手直到新Run或明确超时，不以快速屏障轮数代替等待。
        for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(5) &&
            ProbeRun().Snapshot.Identity.InstanceId == sourceRun.Snapshot.Identity.InstanceId;)
        {
            takeoverFrames.AddRange(Read("automatic takeover ready"));
            if (ProbeRun().Snapshot.Identity.InstanceId == sourceRun.Snapshot.Identity.InstanceId) Thread.Sleep(1);
        }
        var enemyRun = ProbeRun();
        int? resourceCoinLimit = raid.EntryCatalog!.Find(291100354)!.CoinLimit;
        That(resourceCoinLimit is > 0 and <= byte.MaxValue && enemyRun.Entry.CoinLimit == resourceCoinLimit,
            "自动接管沿同份真实DGN冻结复活次数限制，不遗漏正式团队入场必需的CoinLimit");
        That(fieldEnemies.Contains(20) && fieldMonsters.Contains(20) && sourceRun.Phase == SinglePlayerDungeonPhase.Returned &&
            enemyRun.Snapshot.Identity.InstanceId != sourceRun.Snapshot.Identity.InstanceId &&
            peer.SavedTownPosition() == sourcePosition && oldKeys.Where(key => key != peer.Id).All(enemyRun.CanLeaseFiendwarObjectKey) &&
            !oldKeys.Contains(AntonTcpProbe.PeekFiendwarKey(peer)),
            "真实中立终点不清场地或提交目标位置，自动安装新Guid敌军Run且排除全部旧静态/动态/账本键");
        That(session.GetState() == UserState.Dungeon && session.CheckState(UserStateRequirement.DungeonContext) &&
            typeof(GameSession).GetField("fiendwarTakeoverSource", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session) is null &&
            session.CurrentFiendwarPending()?.Takeover?.Stage == AntonRaidBattle.FiendwarTakeoverStage.Installed,
            "新Offer候选及ready均经真实registry完成安装后恢复真实Dungeon资格并清原source");
        That(takeoverStart >= 0 && sourceOffer is not null, "自动接管窗口绑定末房真实清怪前水位和最后收到的完整旧Offer");
        var automaticFrames = takeoverFrames.Skip(takeoverStart).ToList();
        bool OriginalCancel(WirePacket row) => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode, Body.Length: 80 } &&
            row.Body[4] == (byte)FiendwarKeyLeaseKind.Cancel && row.Body[5] == 1 &&
            row.Body.AsSpan(8, 72).SequenceEqual(sourceOffer!.Body.AsSpan(8, 72));
        int cancelled = automaticFrames.FindIndex(OriginalCancel);
        int offered = automaticFrames.FindIndex(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode, Body.Length: 80 } &&
            row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer && U32(row.Body, 64) == 0 &&
            new Guid(row.Body.AsSpan(24, 16)) == enemyRun.Snapshot.Identity.InstanceId);
        That(cancelled >= 0 && offered > cancelled &&
            automaticFrames.Count(OriginalCancel) == 1 &&
            !automaticFrames.Any(row => row is { Kind: 1, Opcode: 15 or 36 or 42 } or { Kind: 0, Opcode: 23 or 24 }),
            "原实际FWL批次status1 Cancel先于新Run Offer；自动接管不需36/15/42或成功23/24中转");
        var secondMonsters = EnterAndClearCurrentArea(20, takeover: true);
        That(secondMonsters.Contains(107013152u) && !secondMonsters.Contains(107013145u),
            "区域20自动接管的新迷宫命中超合金恶魔");
        Read("after coexistence second clear");
        That(!fieldMonsters.Contains(20) && !fieldEnemies.Contains(20) &&
            battle.View.Dungeons[291100354] == RaidDungeonState.Open &&
            !battle.AllowsFiendwarEntry(291100354),
            "敌军终段真实ClearFact一次双删准确Enemy/Monster，区域20保持Open并提交目标安全点");

        Console.WriteLine($"PASS {Count - before} 漩涡中立怪与并存区域 TCP 端到端断言");

        GameSession ProbeSession()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var host = typeof(TcpTestFixture).GetField("runtimeHost", flags)!.GetValue(fixture)!;
            var protocol = host.GetType().GetFields(flags).Select(field => field.GetValue(host)).OfType<GameProtocolHandler>().Single();
            var directory = typeof(GameProtocolHandler).GetFields(flags).Select(field => field.GetValue(protocol)).OfType<OnlineSessionDirectory>().Single();
            return directory.Find("fiendneutral")!;
        }

        AntonRaidBattle ProbeBattle()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var session = ProbeSession();
            var binding = typeof(GameSession).GetField("raidCombat", flags)!.GetValue(session)!;
            return (AntonRaidBattle)binding.GetType().GetProperty("Battle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(binding)!;
        }

        SinglePlayerDungeonRun ProbeRun()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var formal = typeof(GameSession).GetProperty("formalDungeon", flags)!.GetValue(ProbeSession())!;
            return (SinglePlayerDungeonRun)formal.GetType().GetProperty("Run")!.GetValue(formal)!;
        }

        void InjectArea20Coexistence(AntonRaidBattle targetBattle)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var field = targetBattle.View.Fiendwar!;
            var now = clock.GetUtcNow();
            var updated = field with
            {
                Revision = field.Revision + 1,
                Areas = field.Areas.SetItem(20, new(Enemy: new(9001, 4), Monster: new(9002, 1), Occupied: true, Warning: true)),
                Timers = field.Timers
                    .SetItem(new("move_enemy", 20), new(now, now.AddSeconds(60)))
                    .SetItem(new("warning_enemy", 20), new(now, now.AddSeconds(6)))
            };
            var projected = (AntonRaidBattleView)typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!
                .Invoke(targetBattle, [targetBattle.View, updated])!;
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(targetBattle, projected);
            targetBattle.Publish(projected);
        }

        void TravelTo(int target, bool clearTarget)
        {
            for (int budget = 0; currentArea != target; budget++)
            {
                That(budget < 60, "按实际兵线移动到目标区域 " + target);
                var links = FindPath(allowEncounters: false);
                if (!links.ContainsKey(target)) links = FindPath(allowEncounters: true);
                That(links.ContainsKey(target), "存在可达路径到区域 " + target);
                var path = new List<int>();
                for (int step = target; step != currentArea; step = links[step]) path.Add(step);
                int next = path[^1];
                var arrival = resources.Towns.Entrance(new(57, checked((byte)currentArea), 0, 0),
                    new(57, checked((byte)next), 0, 0), new HashSet<int> { 8672 })!;
                peer.Send(36, Area(57, checked((byte)next), checked((ushort)arrival.X), checked((ushort)arrival.Y), 57, checked((ushort)currentArea)));
                var moved = Read("move " + next);
                That(moved.Any(packet => packet is { Kind: 0, Opcode: 23 } && packet.Body[2] == 57 && packet.Body[3] == next),
                    "36 移动确认：" + currentArea + "->" + next);
                currentArea = next;
                if ((clearTarget || next != target) && moved.Any(packet => packet is { Kind: 0, Opcode: 28 }))
                {
                    EnterAndClearCurrentArea(next);
                    Read("cleared intermediate " + next);
                }

                Dictionary<int, int> FindPath(bool allowEncounters)
                {
                    var queue = new Queue<int>();
                    queue.Enqueue(currentArea);
                    var map = new Dictionary<int, int> { [currentArea] = -1 };
                    while (queue.TryDequeue(out int node) && !map.ContainsKey(target))
                        foreach (int neighbour in raid.Fiendwar!.Areas[node].Neighbours.Where(neighbour =>
                            neighbour == target || neighbour is not (30 or 31) &&
                            (allowEncounters || !fieldEnemies.Contains(neighbour) && !fieldMonsters.Contains(neighbour))))
                            if (map.TryAdd(neighbour, node)) queue.Enqueue(neighbour);
                    return map;
                }
            }
        }

        HashSet<uint> EnterAndClearCurrentArea(int area, bool segment = false, bool takeover = false,
            List<WirePacket>? output = null, Action? beforeClear = null)
        {
            int dungeon = raid.Fiendwar!.Areas[area].DungeonId;
            var monsters = new HashSet<uint>();
            var report = new AntonTcpProbe.AntonProbeReport { Observe = packet => { Observe([packet]); output?.Add(packet); } };
            AntonTcpProbe.Enter(peer, raid.EntryCatalog!, dungeon, report, clear: true, leave: !segment, requireClearNotice: false,
                beforeRoomClear: map =>
                {
                    beforeClear?.Invoke();
                    for (int i = 0; i < map[18]; i++)
                        monsters.Add(U32(map, 19 + i * 22 + 8));
                }, fiendwarTakeover: takeover);
            if (!segment) That(peer.SavedTownPosition().Area == area, "清图退场返回原区域 " + area);
            return monsters;
        }

        List<WirePacket> Read(string action)
        {
            var rows = AntonTcpProbe.Barrier(peer, "fiendwar-neutral " + action);
            Observe(rows);
            return rows;
        }

        void Observe(IEnumerable<WirePacket> rows)
        {
            foreach (var frame in rows.Where(frame => frame is { Kind: 0, Opcode: 1526 or 1527 }))
            {
                int width = frame.Opcode == 1526 ? 10 : 14;
                var units = frame.Opcode == 1526 ? fieldMonsters : fieldEnemies;
                for (int index = 0; index < frame.Body[0]; index++)
                {
                    int at = 1 + index * width;
                    byte areaId = frame.Body[at];
                    uint op = U32(frame.Body, at + 6);
                    if (op == 1) units.Add(areaId);
                    else if (op == 2) units.Remove(areaId);
                }
            }
        }
    }
}
