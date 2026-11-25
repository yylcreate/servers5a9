using System.Buffers.Binary;
using System.Diagnostics;
using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Events;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Game.Raids;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection;
using DfoServer.Network.Parsers;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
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
    static void VerifyParties(TcpTestFixture fixture, TcpTestResources resources, RaidResources raid,
        CharacterRepository repository, LukeRaidClockTests.Clock clock, int count, BattlePassMissionPolicy? battlePassProbe = null, int battlePassCase = 0)
    {
        var peers = new List<TcpPeer>();
        var locations = new Dictionary<ushort, int>();
        var symbols = new Dictionary<(ushort Character, uint Symbol), uint>();
        var returned = new HashSet<ushort>();
        var results = new HashSet<ushort>();
        var victories = new HashSet<ushort>();
        var dungeonScenes = new HashSet<ushort>();
        var clearFrames = new Dictionary<ushort, (int Clear, int Town)>();
        var movieCards = new HashSet<ushort>();
        var movieChoices = new HashSet<(ushort Character, byte Kind)>();
        var teamRewards = new Dictionary<ushort, Dictionary<ushort, byte[]>>();
        var counterRooms = new Dictionary<ushort, byte[]>();
        var previousCounters = new Dictionary<ushort, byte[]>();
        var partyRemovals = new Dictionary<ushort, byte[]>();
        var nativeEntries = new Dictionary<ushort, List<WirePacket>>();
        var fieldEnemies = new HashSet<int>();
        var fieldMonsters = new HashSet<int>();
        bool titleReplayChecked = false;
        bool battlePassProbeChecked = false;
        bool counterRollbackChecked = false;
        int dynamicSpawnRooms = 0;
        bool readingSupport = false;
        int neutralHandoffs = 0;
        byte server = 0;
        try
        {
            for (int index = 0; index < count; index++)
            {
                string account = "fiend" + count + "x" + index;
                using var owner = new AccountOwners().Acquire(account, () => { });
                var point = new Location(38, 0, 629, 196);
                var candidate = CharacterCreation.Prepare("Fw" + count + "x" + index, resources.Characters.Get(0), point, point, resources.Learning.Get);
                var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
                var role = repository.Create(owner, candidate with { Level = 95, AcceptedStoryLevel = 95,
                    CompletedQuests = [8672], InitialLearning = learning });
                var items = resources.ItemResources;
                var grant = InventoryRewardGrantService.TryGrantBatch(role,
                    [new(10306760, 2), new(10312385, 2), new(1114, 3), new(7180, 2)],
                    items.Items, items.GoldLimits, items.EpicPieces, clock.GetUtcNow());
                var funded = InventoryService.Commit(repository, owner, role, grant);
                repository.CommitInventory(owner, funded, new(funded.Inventory, funded.Inventory with
                {
                    ReviveCoins = 20,
                    AccountWallet = funded.Inventory.AccountWallet.SetContractExpiry(97, clock.GetUtcNow().AddHours(2).ToUnixTimeSeconds())
                        .Set(CurrencyKind.BlackCube, 3).Set(CurrencyKind.WhiteCube, 3)
                        .Set(CurrencyKind.RedCube, 3).Set(CurrencyKind.BlueCube, 3)
                }, "fixture_fiendwar_coins"));
                if (index == 0)
                    fixture.Sql("""
                        INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix)
                        VALUES($p0,$p1,$p1,$p2,1000),($p3,$p4,$p4,$p2,1000)
                        """, 1000 + count, "FwGuild" + count, role.Id, 2000 + count, "FwOther" + count);
                if (count != 8 || index != 6)
                    fixture.Sql("INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES($p0,$p1,4,1000)",
                        count == 8 && index == 5 ? 2000 + count : 1000 + count, role.Id);
                var peer = Open(fixture, account, gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
                ConfigureBattlePassPeer(peer);
                peers.Add(peer); peer.Select(premiumContracts: true); Drain(peer); locations.Add(peer.Id, 2);
                if (battlePassProbe is not null)
                {
                    var observer = new CharacterRepository(fixture.Database);
                    observer.ConfigureBattlePassMissions(battlePassProbe);
                    using var observerOwner = new AccountOwners().Acquire(account, () => { });
                    That(observer.ReadBattlePassMissions(observerOwner, clock.GetUtcNow())!.Slots
                        .Any(row => row.Instance.Key.Category == 0 && row.Instance.Key.Id == 1 && row.Count == 0),
                        "团队真实死亡前由原资源政策提供活动中的每日击杀1，初始进度零");
                }
                VerifyConsumable(fixture, peer, true, 20, 1114);
            }
            That(resources.ItemResources.RecoveryConsumables.TryGet(1114, out var ordinary), "普通药使用真实目录声明");
            clock.Advance(checked((ordinary.CoolTime + 999) / 1000));
            var leader = peers[0];
            leader.Send(664, Build(writer => { writer.Write((byte)2); writer.Write(Name("Fiend")); writer.Write(new byte[] { 0, 0, 0, 7 }); }));
            var created = Drain(leader);
            That(created.Any(row => row is { Kind: 1, Opcode: 664, Body: [1, ..] }), "多人创建同一完整漩涡框架");
            uint raidKey = U32(created.Single(row => row is { Kind: 1, Opcode: 664 }).Body, 1);
            server = checked((byte)(raidKey >> 24));
            if (count == 1)
            {
                VerifyNameHistory(fixture, resources, repository, leader, server);
                VerifyCrossChannel(fixture, resources, repository, leader, server, raidKey);
            }
            That(!RaidPanelTests.ReadGuideFlag(created.Single(row => row is { Kind: 0, Opcode: 590 }).Body, 4), "可单人开战的完整团队面板不显示引导标记");
            foreach (var (peer, index) in peers.Skip(1).Select((peer, index) => (peer, index)))
            {
                var requester = index % 2 == 0 ? leader : peer;
                var responder = index % 2 == 0 ? peer : leader;
                CheckUser(requester, responder, server, index % 2 == 0 ? 0u : raidKey,
                    index % 2 == 0 ? (ushort)0 : leader.Id, index % 2 == 0 ? (byte)0 : checked((byte)(index + 1)));
                requester.Send(10, AntonRaidTcpTests.Peer(responder.Id, 0, true)); Drain(requester); Drain(responder);
                responder.Send(11, AntonRaidTcpTests.Peer(requester.Id, 0, false));
                That(Drain(responder).Any(row => row is { Kind: 1, Opcode: 11, Body: [1, ..] }), "真实邀请或申请进入八人攻坚名册");
                if (responder != peer) Drain(peer);
                foreach (var other in peers.Where(other => other != peer)) Drain(other);
            }
            leader.Send(1361, Build(writer => { writer.Write((byte)2); writer.Write(raidKey); }));
            That(!RaidPanelTests.ReadGuideFlag(Drain(leader).Single(row => row is { Kind: 1, Opcode: 1361 }).Body, 6),
                "完整名册信息在一人、四人、八人时均保持团队模式");
            CheckUser(leader, peers[^1], server, raidKey, leader.Id, checked((byte)count));
            leader.Send(891, [server, (byte)peers[^1].Id, (byte)(peers[^1].Id >> 8), 38]);
            That(Drain(leader).Any(row => row is { Kind: 1, Opcode: 891, Body: [0, ..] }), "891错误频道明确失败，不让客户端无限等待或泄漏错误目标");
            foreach (byte inactive in new byte[] { 1, 0 })
            {
                peers[^1].Send(825, [inactive]);
                foreach (var peer in peers.OrderBy(peer => peer == peers[^1] ? 0 : 1))
                {
                    var states = Drain(peer);
                    That(states.Any(row => row is { Kind: 0, Opcode: 764, Body.Length: 3 } &&
                        U16(row.Body) == peers[^1].Id && row.Body[2] == inactive), "825只改变本人状态并向全团发送真实764");
                    var snapshot = RaidPanelTests.ReadMemberStates(states.Single(row => row is { Kind: 0, Opcode: 765 }).Body);
                    That(snapshot.Count == count && snapshot[peers[^1].Id] == (inactive == 1) &&
                        snapshot.All(row => row.Key == peers[^1].Id || !row.Value), "765完整快照保留其他成员状态，不挪作准备或通关资格");
                }
                peers[^1].Send(825, [inactive]);
                That(!Drain(peers[^1]).Any(row => row is { Kind: 0, Opcode: 764 or 765 }), "重复状态幂等，不重复广播");
            }
            if (count == 4)
            {
                leader.Send(670, Build(writer => { writer.Write((byte)2); writer.Write(Name("FwPanel")); writer.Write((byte)7); }));
                That(Drain(leader).Any(row => row is { Kind: 1, Opcode: 670, Body: [1] }), "漩涡团长通过原面板改名");
                foreach (var peer in peers.Skip(1)) Drain(peer);
                leader.Send(669, Build(writer => { writer.Write(1u); writer.Write((uint)peers[1].Id); writer.Write(0u); }));
                That(Drain(leader).Any(row => row is { Kind: 1, Opcode: 669, Body: [1] }), "漩涡面板真实委任团长");
                foreach (var peer in peers.Skip(1)) Drain(peer);
                leader.Send(666);
                That(Drain(leader).Any(row => row is { Kind: 1, Opcode: 666, Body: [0, ..] }), "旧团长开战被拒绝，不扣费");
                peers[1].Send(669, Build(writer => { writer.Write(1u); writer.Write((uint)leader.Id); writer.Write(0u); }));
                That(Drain(peers[1]).Any(row => row is { Kind: 1, Opcode: 669, Body: [1] }), "新团长可通过原面板重新委任");
                foreach (var peer in peers.Where(peer => peer != peers[1])) Drain(peer);
                leader.Send(665, BitConverter.GetBytes(peers[3].Id));
                That(!Drain(leader).Any(row => row is { Kind: 1, Opcode: 665 }), "踢人不向团长发送关闭自身面板的退团回包");
                That(Drain(peers[3]).Any(row => row is { Kind: 1, Opcode: 665, Body: [1, 1] }), "被踢者收到强制退出面板通知");
                foreach (var peer in peers.Skip(1).Take(2)) Drain(peer);
                peers[3].Send(10, AntonRaidTcpTests.Peer(leader.Id, 0, true)); Drain(peers[3]); Drain(leader);
                leader.Send(11, AntonRaidTcpTests.Peer(peers[3].Id, 0, false));
                That(Drain(leader).Any(row => row is { Kind: 1, Opcode: 11, Body: [1, ..] }), "被踢者可重新申请，团长接受后恢复真实名册");
                foreach (var peer in peers.Skip(1)) Drain(peer);
            }
            CompletePriorCommands();
            SupportRequest(leader, [0], null);
            leader.Send(666);
            That(Drain(leader).Any(row => row is { Kind: 1, Opcode: 666, Body: [1] }), "多人不预设路线分队也能开团");
            foreach (var peer in peers.Skip(1))
                That(Drain(peer).Any(row => row is { Kind: 0, Opcode: 1522 }), "所有成员收到真实漩涡开战");
            if (count > 1) SupportRequest(peers[1], [0], null);
            SupportRequest(leader, [3], null);
            SupportRequest(leader, [0, 0], null);
            SupportRequest(leader, [0], 0);
            SupportRequest(leader, [1], null);
            clock.AdvanceMillisecondsWithoutCallbacks(2999);
            SupportRequest(leader, [1], null);
            clock.AdvanceMillisecondsWithoutCallbacks(1);
            SupportRequest(leader, [1], 1);
            clock.AdvanceWithoutCallbacks(3);
            SupportRequest(leader, [2], 2);
            foreach (var (peer, index) in peers.Select((peer, index) => (peer, index)))
                That(fixture.Query("SELECT guild_id,guild_joined_at FROM character_raid_runs WHERE character_id=$p0 AND state=0", peer.Id)
                    is [[long frozenGuild, long frozenJoined]] && frozenGuild ==
                        (count == 8 && index == 6 ? 0 : count == 8 && index == 5 ? 2000 + count : 1000 + count) &&
                    frozenJoined == (count == 8 && index == 6 ? 0 : 1000), "开战扣票事务冻结原会籍，无会籍明确记零");
            if (count == 8)
            {
                fixture.Sql("INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES($p0,$p1,4,1000)", 1000 + count, peers[6].Id);
                fixture.Sql("UPDATE guild_members SET joined_at_unix=1001 WHERE character_id=$p0", peers[7].Id);
            }
            if (count == 4) Reconnect(3);
            var first = peers.Take(4).ToArray(); var second = peers.Skip(4).ToArray();
            if (count == 1 && battlePassProbe is null)
            {
                CompletePriorCommands();
                var opened = Sessions(first);
                var handoffBattle = opened[0].CurrentRaidBattle(opened[0].ReadLukeDisconnectActorHint()!)!;
                That(opened.All(session => ReferenceEquals(session.CurrentRaidBattle(session.ReadLukeDisconnectActorHint()!), handoffBattle)),
                    "Area20共存注入使用开战分队的同一Battle");
                InjectArea20Coexistence(handoffBattle);
                for (int budget = 0; budget < 8 && !(fieldEnemies.Contains(20) && fieldMonsters.Contains(20)); budget++)
                    foreach (var peer in first) Drain(peer);
                That(fieldEnemies.Contains(20) && fieldMonsters.Contains(20), "真实战况同步已同时看到Area20的敌军与中立怪");
                MoveTeam(first, 20);
                That(locations[first[0].Id] == 20 && nativeEntries.ContainsKey(first[0].Id), "Area20已抵达且尚未清目标");
                int beforeHandoff = neutralHandoffs;
                Clear(first, 20, Enter(first, 20, direct: true));
                That(neutralHandoffs == beforeHandoff + 1, "Area20这一次Clear必须经过原Pending与源Run的接管并完成第二段");
                Console.WriteLine("PASS deterministic fiendwar neutral handoff");
                var returnedBattle = Sessions(first)[0].CurrentRaidBattle(Sessions(first)[0].ReadLukeDisconnectActorHint()!)!;
                var beforeReturn = returnedBattle.View;
                foreach (var member in first) { member.Send(42); Drain(member); }
                That(returnedBattle.View.FiendwarFailureCounts == beforeReturn.FiendwarFailureCounts &&
                    returnedBattle.View.FiendwarRecoveryEnds == beforeReturn.FiendwarRecoveryEnds,
                    "Area20最终Clear后的42退出回到安全位置，不增加个人次数或重置禁闭截止");
            }
            MoveTeam(first, 15);
            // 途中真实遭遇已完成专用战令探针时，到此结束；其36确认包已由该遭遇正常消费。
            if (battlePassProbeChecked) return;
            if (second.Length != 0) MoveTeam(second, 17);
            var entry = Enter(first, 15, direct: true);
            if (second.Length != 0) Enter(second, 17);
            VerifyPlayResultReport(first, false, "未清房");
            foreach (var peer in peers) VerifyCubeContractInRaid(fixture, peer);
            foreach (var peer in peers) InventoryTcpTests.VerifyItemSpaceSynchronization(fixture, peer);
            clock.AdvanceWithoutCallbacks(3);
            SupportRequest(leader, [0], 0);
            // 实际移动/快照不会重播已写支援；另一分队也必须只收到一次。
            foreach (var peer in peers)
                That(!Drain(peer).Any(row => row is { Kind: 0, Opcode: 1554 }), "同一支援事件在持续战况同步中不重播");
            foreach (var team in new[] { first, second }.Where(team => team.Length != 0))
                foreach (var peer in team)
                {
                    VerifyConsumable(fixture, peer, true, 21, 1114);
                    VerifyConsumable(fixture, peer, false, 22, 1114);
                    VerifyBlockedLegacyConsumable(fixture, peer);
                    VerifyConsumable(fixture, peer, true, 11);
                    VerifyConsumable(fixture, peer, false, 12);
                }
            if (count == 4) entry = VerifyKeyRecovery(fixture, first, entry, Drain, () => Enter(first, 15));
            // 本场四币由不同角色依次消耗；第五次不能借个人计数重新获得额度。
            for (int index = 0; index <= 4; index++)
            {
                var target = first[index % first.Length];
                long coins = Convert.ToInt64(fixture.Query("SELECT revive_coins FROM characters WHERE id=$p0", target.Id)[0][0]);
                target.Send(40, [0x74, 0, 4, 1, 0, 0]);
                foreach (var peer in first.OrderBy(peer => peer == target ? 0 : 1)) Drain(peer);
                target.Send(41, [(byte)target.Id, (byte)(target.Id >> 8)]);
                var own = Drain(target);
                foreach (var peer in first.Where(peer => peer != target)) Drain(peer);
                That(own.Any(row => row is { Kind: 1, Opcode: 41 } && row.Body[0] == (index < 4 ? 1 : 0)) &&
                    Convert.ToInt64(fixture.Query("SELECT revive_coins FROM characters WHERE id=$p0", target.Id)[0][0]) == coins - (index < 4 ? 1 : 0),
                    "共享四币实际扣钱包与第五次拒绝：" + index);
            }
            var spentRun = Sessions(first)[0].PartyDungeon!.Id;
            int? coinLimit = Sessions(first)[0].CurrentFormalDungeonScene()!.Entry.CoinLimit;
            RetreatDefeatedTeam(first);
            // 真实战败回基地，等原禁闭截止后沿原生路线重进；不补币或清空个人惩罚。
            entry = Enter(first, 15);
            var freshSession = Sessions(first)[0];
            var freshActor = freshSession.ReadLukeDisconnectActorHint()!;
            var freshBattle = freshSession.CurrentRaidBattle(freshActor)!;
            Guid freshRun = freshSession.PartyDungeon!.Id;
            That(freshRun != spentRun && freshSession.CurrentFormalDungeonScene()!.Entry.CoinLimit == coinLimit &&
                freshBattle.StatusSnapshot(freshBattle.View).Single(row => row.Run == freshRun).UsedCoins == 0,
                "战败后真实新Run身份不同、共享用币为零且保留原CoinLimit，旧钱包消耗不回填");
            // 四人场保留雷达，走真实终局正例；其余人数继续覆盖拆过设施的负例。
            if (count != 4) Clear(first, 15, entry);
            var clearedView = freshBattle.View;
            if (count is 1 or 8)
            {
                ReturnFromClearedMenu(first, count == 1 ? (byte)0 : (byte)1);
                That(freshBattle.View.FiendwarFailureCounts == clearedView.FiendwarFailureCounts &&
                    freshBattle.View.FiendwarRecoveryEnds == clearedView.FiendwarRecoveryEnds,
                    "真正Clear后的原菜单退出不增加战败次数或重置禁闭截止");
            }
            else
                RetreatDefeatedTeam(first);
            That(first.All(peer => fixture.Query("SELECT state FROM character_raid_runs WHERE character_id=$p0", peer.Id) is [[0L]]),
                "四人真实终图死亡清雷达只记局部成果");
            That(peers.All(peer => fixture.Query("SELECT count(*) FROM guild_contribution_events WHERE source=5 AND character_id=$p0", peer.Id) is [[0L]]),
                "真实局部清图不提前发放整团通关贡献");
            var timed = second;
            if (timed.Length == 0)
            {
                MoveTeam(first, 17, 15);
                timed = first; Enter(timed, 17);
            }
            // 一人/八人保留局部超时；单人另有299秒断线，四人保留较短安全通关正例。
            if (count != 4)
            {
                var sessions = Sessions(timed);
                var actors = sessions.Select(session => session.ReadLukeDisconnectActorHint()!).ToArray();
                var battle = sessions[0].CurrentRaidBattle(actors[0])!;
                Guid timedRun = sessions[0].PartyDungeon!.Id;
                var timedTarget = sessions[0].CurrentFiendwarPending()!.Target;
                var counts = actors.Select(actor => battle.View.FiendwarFailureCounts.GetValueOrDefault(actor.Character)).ToArray();
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                DateTimeOffset deadline;
                lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!)
                    deadline = ((Dictionary<Guid, (int Area, FiendwarCombatScale Scale, DateTimeOffset Started, DateTimeOffset Deadline)>)
                        typeof(AntonRaidBattle).GetField("fiendwarEncounters", flags)!.GetValue(battle)!)[timedRun].Deadline;
                clock.Advance(raid.Fiendwar!.Areas[17].LimitSeconds * 2);
                foreach (var peer in timed)
                {
                    // 时钟回调异步取得原命令门禁，等待真实退场包；不由测试代替发送42。
                    bool exitSeen = false;
                    for (int budget = 0; budget < 256 && !exitSeen; budget++)
                    {
                        var frame = peer.Read();
                        Observe(peer, frame);
                        exitSeen = frame is { Kind: 0, Opcode: 24, Body.Length: >= 4 } && frame.Body[0] == 57 &&
                            frame.Body[1] == battle.FiendwarBaseArea;
                    }
                    That(exitSeen, "局部超时自动返回资源基地，不要求客户端主动撤退"); Drain(peer);
                }
                That(battle.View.Fiendwar!.FailedTargets[17] == new FiendwarFieldEncounter(timedRun, timedTarget) &&
                    battle.View.Fiendwar.FailedTargetTimes[17] == deadline,
                    "局部超时准确失败事实匹配超时前冻结的原Run、完整target和真实encounter截止");
                FinishDefeatRecovery(timed, battle, actors, counts, deadline);
                Enter(timed, 17);
            }
            RetreatDefeatedTeam(timed);
            if (count == 4 && battlePassProbe is null) VerifyOutpostGrades(first);
            foreach (int camp in new[] { 27, 28, 29 })
            {
                MoveTeam(first, camp);
                var campEntry = Enter(first, camp); Clear(first, camp, campEntry);
                if (battlePassProbe is not null)
                {
                    That(battlePassProbeChecked, "团队战令探针经过真实首次死亡与原39重放");
                    return;
                }
                if (camp == 27) VerifyPlayResultReport(first, true, "原生报告后ESC退场");
                var beforeClearReturn = freshBattle.View;
                foreach (var peer in first) { peer.Send(42); Drain(peer); }
                That(freshBattle.View.FiendwarFailureCounts == beforeClearReturn.FiendwarFailureCounts &&
                    freshBattle.View.FiendwarRecoveryEnds == beforeClearReturn.FiendwarRecoveryEnds,
                    "三兵营真正Clear后的42退出不增加个人次数或重置禁闭截止");
                if (camp != 29)
                {
                    // 后返回成员的23仍会广播给先返回成员；先收齐本轮全队退场再隔离拒绝请求。
                    foreach (var peer in first) Drain(peer);
                    var before = first.Select(peer => peer.SavedTownPosition()).ToArray();
                    first[0].Send(36, Area(57, 30, 0, 0, 57, checked((ushort)camp)));
                    var rejected = first.Select(Drain).ToArray();
                    That(first.Select(peer => peer.SavedTownPosition()).SequenceEqual(before) &&
                        rejected.All(rows => !rows.Any(row => row is { Kind: 0, Opcode: 23 or 27 or 28 or 29 or FiendwarKeyLeaseRequests.Opcode })),
                        "三兵营未全破时，量子站默认坐标不绕过解锁、不改全队位置或准备进图");
                }
            }
            That(symbols[(first[0].Id, 125)] == 1, "三座兵营真实清图锁存Boss入口");
            That(count != 1 || counterRollbackChecked, "单人团队沿真实兵营终房完成一次破招生产者晚SQL回滚和重新入场");
            That(dynamicSpawnRooms > 0, "每种人数的团队真实终房均完成动态召唤生成及零奖励退休");
            int firstWorld = count == 4 ? 31 : 30, secondWorld = firstWorld == 30 ? 31 : 30;
            uint firstElementSymbol = firstWorld == 30 ? 92u : 93u, secondElementSymbol = firstWorld == 30 ? 93u : 92u;
            MoveTeam(first, firstWorld);
            var firstWorldSafe = first.ToDictionary(peer => peer.Id, peer => peer.SavedTownPosition());
            var blackRoom = Clear(first, firstWorld, Enter(first, firstWorld), terminal: false);
            if (count == 8)
            {
                uint elementBeforeDeath = symbols[(first[0].Id, 92)];
                ClearMap(first, blackRoom[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body, true);
                WaitReturn(first);
                That(first.All(peer => peer.SavedTownPosition() == firstWorldSafe[peer.Id] && locations[peer.Id] == firstWorldSafe[peer.Id].Area),
                    "机制未完成的提前击杀回真实source安全入口，没有Saved事实不提交桥位置");
                That(fixture.Query("SELECT phase0_event IS NULL FROM character_raid_runs WHERE character_id=$p0", first[0].Id) is [[1L]],
                    "机制尚未完成就击杀单侧本体，只安全退出原房间、不生成最终资格");
                blackRoom = Clear(first, 30, Enter(first, 30), terminal: false);
                That(symbols[(first[0].Id, 92)] == elementBeforeDeath,
                    "提前击杀后仍可重新进入，原未完成元素不重抽、不冒充完成");
            }
            uint firstElement = symbols[(first[0].Id, firstElementSymbol)];
            That(firstElement is >= 5 and <= 8 && symbols[(first[0].Id, 94)] == 1111,
                "单侧抵达真实本体即可获得元素并保持1111四行星生成状态，不等对侧上线");
            first[0].Send(1554, Build(writer => { writer.Write(1u); writer.Write(99u); }));
            That(!Drain(first[0]).Any(row => row is { Kind: 1, Opcode: 1554 }), "未知元素不授予成果或伪造成功");
            for (int element = 0; element < 3; element++) BossReport(first, 1, symbols[(first[0].Id, firstElementSymbol)], element % first.Length);
            That(symbols[(first[0].Id, firstElementSymbol)] == 9 && symbols[(first[0].Id, 94)] == 1111,
                "本侧三个不同真实元素完成后独立开原窗口且四行星生成状态保持1111");
            BossReport(first, 0, 20);
            BossReport(first, 0, 100, first.Length - 1);
            That(symbols[(first[0].Id, firstWorld == 30 ? 95u : 96u)] == 20, "自然回血或首帧满血百分比报告不回退已产生伤害");
            BossReport(first, 0, 0);
            if (count == 4) { clock.Advance(15); BossReport(first, 2, 0, first.Length - 1); }
            else
            {
                ClearMap(first, blackRoom[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body, true);
                That(fixture.Query("SELECT phase0_event IS NULL FROM character_raid_runs WHERE character_id=$p0", first[0].Id) is [[1L]],
                    "黑世界死亡先于1554保存时只记录本侧结果，不生成整团胜利或奖励资格");
            }
            WaitReturn(first);
            That(first.All(peer => locations[peer.Id] == secondWorld &&
                fixture.Query("SELECT town,area FROM characters WHERE id=$p0", peer.Id) is [[57L, long area]] && area == secondWorld &&
                !dungeonScenes.Contains(peer.Id)), "先黑或先白完成本侧后自动保存到对侧桥，仅退场不自动创建新Run");
            if (count == 1)
            {
                uint saved = symbols[(first[0].Id, 95)];
                first[0] = Reconnect(0);
                That(symbols[(first[0].Id, 95)] == saved && symbols[(first[0].Id, 92)] == 9,
                    "全团离线重返保留原黑世界完成状态与实际剩余HP，不重抽元素或回血");
            }
            var white = second.Length == 0 ? first : second;
            MoveTeam(white, secondWorld);
            var whiteRoom = Clear(white, secondWorld, Enter(white, secondWorld), terminal: false);
            var whiteSessions = Sessions(white);
            var whiteActors = whiteSessions.Select(session => session.ReadLukeDisconnectActorHint()!).ToArray();
            Guid whiteRun = whiteSessions[0].PartyDungeon!.Id;
            That(whiteActors.Select((actor, index) => actor.IsCurrent &&
                    ReferenceEquals(whiteSessions[index].CurrentRaidBattle(actor), freshBattle) &&
                    whiteSessions[index].PartyDungeon?.Id == whiteRun && whiteSessions[index].CurrentFormalDungeonScene() is { } scene &&
                    scene.Entry.RaidEntry?.InstanceId == freshBattle.Instance && scene.Snapshot.Identity.InstanceId == whiteRun &&
                    scene.Snapshot.Identity.CharacterId == actor.Character).All(value => value),
                "白侧真实当前成员及场景均绑定原Battle和同一正式Run，不以原地15/16入口必须有pending为前提");
            That(symbols[(white[0].Id, secondElementSymbol)] is >= 5 and <= 8, "另一侧保留第四个必要元素，接力不重抽已做成果");
            BossReport(white, 1, symbols[(white[0].Id, secondElementSymbol)]);
            That(symbols[(white[0].Id, secondElementSymbol)] == 9, "完成第四元素才开启另一侧原窗口");
            BossReport(white, 0, 0);
            if (count == 4)
            {
                clock.Advance(15); BossReport(white, 2, 0);
                That(symbols[(white[0].Id, 95)] == 0 && symbols[(white[0].Id, 96)] == 0,
                    "两侧真实输出结果汇合归零，尚不能用报告替代终图死亡");
            }
            That(fixture.Query("SELECT phase0_event IS NULL FROM character_raid_runs WHERE character_id=$p0", white[0].Id) is [[1L]],
                "纯Boss报告尚未产生胜利奖励资格");
            var bossMap = whiteRoom[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body;
            if (count == 4)
            {
                white[0].Send(40, [0x74, 0, 4, 1, 0, 0]);
                foreach (var peer in white) Drain(peer);
                white[0].Send(41, [(byte)white[0].Id, (byte)(white[0].Id >> 8)]);
                That(Drain(white[0]).Any(row => row is { Kind: 1, Opcode: 41, Body: [1, ..] }),
                    "白世界实际使用一枚共享币，后续成就按本场用币事实判断");
                foreach (var peer in white.Skip(1)) Drain(peer);
            }
            AntonRaidBattle.FiendwarPending? finalPending = null;
            FiendwarBossRound? finalBoss = null;
            Location[]? finalSources = null;
            if (count == 8)
            {
                finalPending = Sessions(white)[0].CurrentFiendwarPending();
                That(finalPending is { IsCurrent: true } && ReferenceEquals(finalPending.Battle, freshBattle) && finalPending.RunId == whiteRun &&
                    Sessions(white).All(session => session.CurrentFiendwarPending() == finalPending),
                    "最终本体原Run保持精确pending，双侧关门只限制新准入而不能撤销已有Run");
                finalBoss = finalPending!.Battle.View.FiendwarBoss;
                finalSources = white.Select(peer => peer.SavedTownPosition()).ToArray();
                fixture.Sql($"CREATE TRIGGER fail_final_fiendwar_clear BEFORE UPDATE OF area ON characters " +
                    $"WHEN NEW.id={white[1].Id} AND NEW.area={secondWorld} " +
                    $"AND (SELECT area FROM characters WHERE id={white[0].Id})={secondWorld} " +
                    "BEGIN SELECT RAISE(ABORT,'final world clear rollback'); END");
            }
            bool finalBaseThreatened = freshBattle.View.Fiendwar!.BaseThreatened;
            ClearMap(white, bossMap, true);
            if (finalPending is not null)
            {
                That(finalPending.IsCurrent && finalPending.Battle.View.FiendwarBoss == finalBoss && !finalPending.Completed &&
                    white.Select(peer => peer.SavedTownPosition()).SequenceEqual(finalSources!) &&
                    finalPending.Members.All(row => !finalPending.Battle.HasDungeonContribution(row.Actor, finalPending.RunId!.Value)),
                    "最后侧真实39的位置事务在第二成员SQL故障时整队回滚，不改变原Boss、位置或贡献");
                var finalSessions = Sessions(white);
                AccountOwners.Lease.ExecuteGroup(finalPending.Members.Select(row => (row.Actor.Owner, row.Actor.Character)).ToArray(), () =>
                {
                    const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var formal = typeof(GameSession).GetProperty("formalDungeon", flags)!;
                    var facts = finalPending.Members.Select(row =>
                    {
                        var dungeon = formal.GetValue(row.Actor.Session)!;
                        var run = (SinglePlayerDungeonRun)dungeon.GetType().GetProperty("Run")!.GetValue(dungeon)!;
                        return (row.Actor, Fact: run.ClearFact!);
                    }).ToArray();
                    That(facts.All(row => row.Fact is not null && row.Fact.Identity.InstanceId == finalPending.RunId),
                        "COMMIT故障窗口复用原真实39已保存的全员ClearFact");
                    var beforeCommit = finalPending.Battle.View;
                    var selected = finalSessions.Select(session => session.Selected).ToArray();
                    string sql = fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
                    Guid finalRun = finalPending.RunId!.Value;
                    var runs = (System.Collections.IDictionary)typeof(AntonRaidBattle).GetField("dungeonRuns", flags)!.GetValue(finalPending.Battle)!;
                    var raidRun = runs[finalRun]!;
                    var clearFacts = (System.Collections.IDictionary)raidRun.GetType().GetProperty("ClearFacts")!.GetValue(raidRun)!;
                    bool reachedCommit = false, installed = false, failedCommit = false;
                    try
                    {
                        _ = finalPending.Battle.CompleteFiendwarDungeon(facts, finalPending, () =>
                        {
                            reachedCommit = true;
                            throw new Microsoft.Data.Sqlite.SqliteException("Controlled final COMMIT failure", 10);
                        }, () => installed = true);
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException) when (reachedCommit) { failedCommit = true; }
                    That(reachedCommit && failedCommit && !installed && clearFacts.Count == 0 &&
                        ReferenceEquals(finalPending.Battle.View, beforeCommit) && beforeCommit.FiendwarBoss == finalBoss &&
                        !finalPending.Completed && finalPending.IsCurrent &&
                        finalSessions.Select((session, index) => ReferenceEquals(session.Selected, selected[index])).All(value => value) &&
                        facts.All(row => !finalPending.Battle.HasDungeonContribution(row.Actor, finalRun)) &&
                        sql == fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id"),
                        "Join0候选已推演后COMMIT委托抛错，Battle引用、Run.ClearFacts、贡献、pending及全员位置均未安装");
                    return true;
                });
                fixture.Sql("DROP TRIGGER fail_final_fiendwar_clear");
                int last = Enumerable.Range(0, bossMap[18]).Where(index => bossMap[19 + index * 22 + 21] != 1 &&
                    bossMap[19 + index * 22 + 13] != 9).OrderBy(index => bossMap[19 + index * 22 + 13] == 3).Last();
                int at = 19 + last * 22;
                white[0].Send(39, FormalDungeonTcpTests.Death(U16(bossMap, at + 6), white[0].Id, bossMap[at + 12]));
                foreach (var peer in white) Drain(peer);
                That(finalPending.Completed && finalPending.Battle.View.FiendwarBoss is { Joined: true, RemainingHp: 0 },
                    "同一本体ClearFact重放才原子安装Join0与全员位置，原Run未被新准入关门误取消");
            }
            foreach (var peer in white) Drain(peer);
            WaitReturn(white);
            foreach (var peer in peers) Drain(peer);
            That(peers.All(peer => fixture.Query("SELECT state FROM character_raid_runs WHERE character_id=$p0", peer.Id) is [[2L]]),
                "两世界机制、汇合及正式死亡后只产生一次整团通关");
            SupportRequest(peers[0], [0], null);
            foreach (var peer in white)
                That(fixture.Query("SELECT quest_id,total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id IN(7003,7008) ORDER BY quest_id", peer.Id)
                        is var worldFacts && (count == 4 ? worldFacts is [[7003L, 1L, 1L]] : count == 1
                            ? worldFacts is [[7003L, 2L, 2L], [7008L, 2L, 2L]] : worldFacts is [[7003L, 1L, 1L], [7008L, 1L, 1L]]) &&
                    fixture.Query("SELECT remaining1 FROM character_title_progress WHERE character_id=$p0 AND quest_id=7003", peer.Id)
                        is [[long remaining]] && remaining == (count == 1 ? 28 : 29) &&
                    (count == 4 ? fixture.Query("SELECT count(*) FROM character_title_progress WHERE character_id=$p0 AND quest_id=7008", peer.Id) is [[0L]] :
                        fixture.Query("SELECT remaining1+remaining2+remaining3 FROM character_title_progress WHERE character_id=$p0 AND quest_id=7008", peer.Id) is [[0L]]),
                    "双侧实际击杀各记一次清图，无币称号复验各自本场共享用币事实；报告退出不冒充击杀");
            That(peers.All(peer => fixture.Query("SELECT count(*) FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7005", peer.Id)
                    is [[long facilityFacts]] && facilityFacts == (count == 4 ? 1 : 0)),
                "真实未拆设施通关记一次，拆过雷达的场次不记成就");
            var safetyTotalsBefore = peers.Select(peer => fixture.Snapshot(
                "SELECT total FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7004", peer.Id)).ToArray();
            foreach (var peer in peers)
            {
                // 已返场的另一分队沿原生417消费持久事实；客户端任意Delta不能多记或补造。
                peer.Send(417, Build(writer => { writer.Write(7004); writer.Write(ushort.MaxValue);
                    writer.Write(ushort.MaxValue); writer.Write(ushort.MaxValue); }));
                Drain(peer);
            }
            That(peers.Select((peer, index) => fixture.Query("SELECT total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7004", peer.Id)
                    is var safetyFacts && (finalBaseThreatened ? safetyFacts.Length == 0 : safetyFacts is [[1L, 1L]]) &&
                    safetyTotalsBefore[index] == fixture.Snapshot(
                        "SELECT total FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7004", peer.Id)).All(value => value),
                "真实终局威胁决定安全事实无行或恰一次；首次417只消费已有事实，不由最大Delta补造total");
            var safetyFactsBefore = peers.Select(peer => fixture.Snapshot(
                "SELECT total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7004", peer.Id)).ToArray();
            foreach (var peer in peers)
            {
                peer.Send(417, Build(writer => { writer.Write(7004); writer.Write(ushort.MaxValue);
                    writer.Write(ushort.MaxValue); writer.Write(ushort.MaxValue); }));
                Drain(peer);
            }
            That(peers.Select((peer, index) => safetyFactsBefore[index] == fixture.Snapshot(
                    "SELECT total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7004", peer.Id)).All(value => value),
                "消费后重放417最大自报前后完整事实不变，不重复消费或放大事实");
            foreach (var (peer, index) in peers.Select((peer, index) => (peer, index)))
            {
                long expected = count == 1 ? 250 : count == 4 || index < 4 ? 1000 : index is 6 or 7 ? 0 : 250;
                That(fixture.Query("SELECT points FROM guild_contribution_events WHERE character_id=$p0 AND source=5", peer.Id)
                    is [[long points]] && points == expected,
                    "真实终局按最后小队及原会籍计贡献；混会、入场后入会、退会重入不借八人整团人数放大");
            }
            string guildSnapshot = fixture.Snapshot("SELECT * FROM guild_contribution_events WHERE source=5 ORDER BY character_id");
            foreach (var peer in peers)
            {
                peer.Send(1403, [0, 0]);
                var adventure = Drain(peer).Single(row => row is { Kind: 1, Opcode: 1403 }).Body;
                That(adventure[0] == 1 && U32(adventure, 19 + 32) == 1 &&
                    U32(adventure, 19 + 28) == 0 && U32(adventure, 19 + 36) == 0,
                    "1/4/8人正式终局后原生冒险团面板读取本账号真实漩涡累计，不串其他团本");
            }
            // 最后一个并发退场执行器可能在1403回包后才完成重放；以真实ACK屏障等待通知，保持结果顺序断言。
            for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(5) && !peers.All(peer => results.Contains(peer.Id) && victories.Contains(peer.Id));)
            {
                foreach (var peer in peers) Drain(peer);
            }
            That(peers.All(peer => results.Contains(peer.Id) && victories.Contains(peer.Id)),
                $"原生601结果与1523胜利到达每个角色，不套用587（人数{count}，结果缺失[{string.Join(',', peers.Where(peer => !results.Contains(peer.Id)).Select(peer => peer.Id))}]，胜利缺失[{string.Join(',', peers.Where(peer => !victories.Contains(peer.Id)).Select(peer => peer.Id))}]）");
            foreach (var peer in peers)
            {
                string beforeSkip = fixture.Snapshot("SELECT * FROM character_raid_reward_receipts WHERE character_id=$p0 ORDER BY kind", peer.Id);
                peer.Send(659, [0]);
                var skipped = Drain(peer);
                That(skipped.Any(row => row is { Kind: 1, Opcode: 659, Body: [1] }) &&
                    skipped.Any(row => row is { Kind: 0, Opcode: 599, Body.Length: 0 }) &&
                    !skipped.Any(row => row is { Kind: 0, Opcode: 600 } or { Kind: 0, Opcode: 1523, Body: [4, ..] }),
                    "659跳过仅确认并通知599，不提前打开牌面");
                int rejectedEvents = fixture.Events().Length;
                peer.Send(660, [1, 3]);
                That(!Drain(peer).Any(row => row is { Kind: 1, Opcode: 660, Body: [1] }) && beforeSkip ==
                    fixture.Snapshot("SELECT * FROM character_raid_reward_receipts WHERE character_id=$p0 ORDER BY kind", peer.Id),
                    "659零值不解除演出屏障，提前660不提交资产");
                That(SpinWait.SpinUntil(() => fixture.Events().Skip(rejectedEvents).Any(row =>
                    row.GetProperty("Kind").GetString() == "raid_reward_rejected" &&
                    row.GetProperty("Detail").GetProperty("Reason").GetString() == "battle-claim-gate-rejected"),
                    TimeSpan.FromSeconds(10)), "提前660的日志保留实际领取门拒绝，不用通用成功或泛化原因代替");
            }
            if (count == 8)
            {
                clock.Advance(20);
                foreach (var peer in peers) Drain(peer);
                for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(5) && !peers.All(peer => movieCards.Contains(peer.Id) &&
                    movieChoices.Contains((peer.Id, 1)) && movieChoices.Contains((peer.Id, 0)));)
                {
                    foreach (var peer in peers) Drain(peer);
                }
                That(peers.All(peer => movieCards.Contains(peer.Id) && movieChoices.Contains((peer.Id, 1)) && movieChoices.Contains((peer.Id, 0))),
                    "整团电影确认缺失时原演出期限也可开放两类牌面");
            }
            foreach (var peer in peers)
            {
                That(fixture.Query("SELECT count(*) FROM character_raid_reward_receipts WHERE character_id=$p0 AND raid_type=2", peer.Id) is [[0L]],
                    "本人未领奖拒绝前确认原漩涡回执为零，peerId=" + peer.Id);
                ExitWaiting(peer, accepted: false);
                int movieEvents = count == 1 ? fixture.Events().Length : 0;
                peer.Send(659, [1]);
                That(Drain(peer).Any(row => row is { Kind: 1, Opcode: 659, Body: [1] }),
                    "每个真实Present成员沿659一确认演出结束");
                That(movieCards.Contains(peer.Id) && movieChoices.Contains((peer.Id, 1)) && movieChoices.Contains((peer.Id, 0)),
                    "本人真实电影结束立即收到两类牌面，不等待其余成员或20秒备用期限");
                if (count == 1)
                    That(SpinWait.SpinUntil(() => fixture.Events().Skip(movieEvents).Any(row =>
                        row.GetProperty("Kind").GetString() == "raid_movie_request" &&
                        row.GetProperty("Detail").GetProperty("CompletionRequested").GetBoolean() &&
                        row.GetProperty("Detail").GetProperty("ConfirmationAccepted").GetBoolean() &&
                        row.GetProperty("Detail").GetProperty("AckQueued").GetBoolean()), TimeSpan.FromSeconds(10)),
                        "真实659日志区分接管请求与实际接受确认，ACK入队不冒称网络已写出");
                if (count == 4 && peer == peers[0])
                    That(peers.Skip(1).All(other => !movieCards.Contains(other.Id)),
                        "首名成员开牌不会冒充其他三名成员的电影确认");
                ClaimRewards(peer);
                VerifyWaitingExit(peer);
                if (count == 4 && peer == peers[0])
                    That(peers.Skip(1).All(other => !movieCards.Contains(other.Id) && other.SavedTownPosition().Area == 2 &&
                        fixture.Query("SELECT count(*) FROM character_raid_reward_receipts WHERE character_id=$p0", other.Id) is [[0L]]),
                        "首人本人两类奖励写出后即可出图，不代领、不等待其余三人的电影与翻牌");
            }
            foreach (var peer in peers) Drain(peer);
            That(peers.All(peer => movieCards.Contains(peer.Id) && movieChoices.Contains((peer.Id, 1)) && movieChoices.Contains((peer.Id, 0))),
                "全员真实电影确认后1523四和两种600空选择表到达原角色");
            That(peers.All(peer => fixture.Query("SELECT count(*) FROM character_raid_reward_receipts WHERE character_id=$p0 AND raid_type=2", peer.Id) is [[2L]]),
                "同框架1/4/8人实际各领取两类末期奖励");
            foreach (var peer in peers)
            {
                That(fixture.Query("SELECT m.balance,m.raid_earned FROM account_material_balances m JOIN characters c ON c.account=m.account WHERE c.id=$p0 AND m.item_id=10308807", peer.Id)
                    is [[150L, 150L]], "660直接到账150不渝及周获得，重复翻牌不重复计入");
                That(fixture.Query("SELECT count(*) FROM character_inventory_items WHERE character_id=$p0 AND json_extract(item_core,'$.ItemId')=10306817", peer.Id)
                    is [[0L]], "翻牌不再发需要另开160的150不渝源盒");
            }
            That(peers.All(peer => fixture.Query("SELECT m.balance,m.raid_earned FROM account_material_balances m JOIN characters c ON c.account=m.account WHERE c.id=$p0 AND m.item_id=10308807", peer.Id)
                is [[150L, 150L]]), "团队翻牌直接到账150不渝，完整团队和本人结果不重复发放");
            That(guildSnapshot == fixture.Snapshot("SELECT * FROM guild_contribution_events WHERE source=5 ORDER BY character_id"),
                "通关贡献不依赖660翻牌，领取及重复请求均不再发分");
            Console.WriteLine("PASS fiendwar native encounter roster=" + count);
        }
        finally { foreach (var peer in peers) peer.Dispose(); }

        void ClaimRewards(TcpPeer peer)
        {
            foreach (byte kind in new byte[] { 1, 0 })
            {
                int rewardEvents = count == 1 ? fixture.Events().Length : 0;
                peer.Send(660, [kind, 3]);
                var claimed = Drain(peer);
                int ack = claimed.FindIndex(row => row is { Kind: 1, Opcode: 660, Body: [1] });
                var display = claimed.SingleOrDefault(row => row is { Kind: 0, Opcode: 600 });
                That(ack >= 0 && display is not null && claimed.IndexOf(display) < ack &&
                    display.Body[0] == kind && display.Body[1] == 1 && U16(display.Body, 2) == peer.Id &&
                    display.Body[4] == 3 && display.Body[5] > 0 && display.Body.Length == 6 + 16 * display.Body[5],
                    "真实产物先提交与展示，再回复660成功，通用16B行属于本人");
                if (count == 1)
                    That(SpinWait.SpinUntil(() => fixture.Events().Skip(rewardEvents).Any(row =>
                        row.GetProperty("Kind").GetString() == "raid_reward_response" &&
                        row.GetProperty("Detail").GetProperty("Kind").GetByte() == kind &&
                        row.GetProperty("Detail").GetProperty("ReplyGuardPassed").GetBoolean() &&
                        row.GetProperty("Detail").GetProperty("ResponseMs").GetDouble() >= 0 &&
                        row.GetProperty("Detail").GetProperty("ElapsedMs").GetDouble() >=
                            row.GetProperty("Detail").GetProperty("ResponseMs").GetDouble()), TimeSpan.FromSeconds(10)),
                        "领取响应日志使用单调阶段耗时，保留原kind，不将提交时刻当客户端到账时刻");
                if (kind == 0) That(teamRewards[peer.Id][peer.Id].AsSpan().SequenceEqual(display!.Body.AsSpan(6)),
                    "完整团队页本人的冻结产物与真实660资产回执逐字节一致");
                else That(display!.Body[5] == 1 && U32(display.Body, 7) == 10308807 && U16(display.Body, 11) == 150 &&
                    claimed.Any(row => row is { Kind: 0, Opcode: 563, Body.Length: 10 } && row.Body[0] == 1 &&
                        U32(row.Body, 2) == 10308807 && U32(row.Body, 6) == 150) &&
                    claimed.Any(row => row is { Kind: 0, Opcode: 1460 }) && claimed.Any(row => row is { Kind: 0, Opcode: 1461 }),
                    "第一轮直接显示150不渝并同步账号余额及两级周额度，不显示源礼盒");
                var receipts = fixture.Snapshot("SELECT * FROM character_raid_reward_receipts WHERE character_id=$p0 ORDER BY kind", peer.Id);
                string assets = fixture.Snapshot("SELECT * FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) +
                    fixture.Snapshot("SELECT * FROM account_material_balances ORDER BY account,item_id");
                peer.Send(660, [kind, 3]);
                That(Drain(peer).Any(row => row is { Kind: 1, Opcode: 660, Body: [1] }) &&
                    receipts == fixture.Snapshot("SELECT * FROM character_raid_reward_receipts WHERE character_id=$p0 ORDER BY kind", peer.Id) &&
                    assets == fixture.Snapshot("SELECT * FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) +
                        fixture.Snapshot("SELECT * FROM account_material_balances ORDER BY account,item_id"),
                    "660重放不增加收据、不重抽已冻结奖励");
                if (kind == 1)
                {
                    That(fixture.Query("SELECT count(*) FROM character_raid_reward_receipts WHERE character_id=$p0 AND raid_type=2", peer.Id) is [[1L]],
                        "仅领第一类拒绝前确认本人恰一张原漩涡回执，peerId=" + peer.Id);
                    ExitWaiting(peer, accepted: false);
                }
            }
        }

        Location WaitingExitArrival(TcpPeer peer, int destination) =>
            resources.Towns.Entrance(peer.SavedTownPosition(), new(57, checked((byte)destination), 0, 0), new HashSet<int> { 8672 })
                ?? resources.Towns.Spawn(new(57, checked((byte)destination), 0, 0), new HashSet<int> { 8672 })
                ?? throw new InvalidDataException("Fiendwar waiting exit has no valid landing");

        void ExitWaiting(TcpPeer peer, bool accepted, int destination = 1)
        {
            var before = peer.SavedTownPosition();
            var arrival = WaitingExitArrival(peer, destination);
            peer.Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, before.Area));
            var rows = Drain(peer);
            // 同区队友先出图会合法广播其23；只有本人actor的通知才能证明本次旅行成功。
            That(rows.Any(row => row is { Kind: 0, Opcode: 23 } && U16(row.Body) == peer.Id &&
                    row.Body[2] == 57 && row.Body[3] == destination) == accepted &&
                peer.SavedTownPosition().Area == (accepted ? destination : before.Area),
                "团队领奖候战出口真实36及保存位置：peerId=" + peer.Id + " " + before.Area + "->" + destination + " accepted=" + accepted);
        }

        void VerifyWaitingExit(TcpPeer peer)
        {
            var session = Sessions([peer])[0];
            var actor = session.ReadLukeDisconnectActorHint()!;
            var battle = session.CurrentRaidBattle(actor)!;
            That(battle.CanExitFiendwarWaiting(actor) && peer.SavedTownPosition().Area == 2,
                "本人全部冻结奖励确认且已实际返候战区，才取得独立出口资格");
            if (count == 4 && peer == peers[0])
            {
                That(battle.View.State == AntonRaidBattleState.Reward, "首人出图时其余成员仍处于原奖励阶段");
                var arrival = WaitingExitArrival(peer, 1);
                var request = new DfoServer.Game.Town.AreaRequest(57, 1, arrival.X, arrival.Y, 5, 57, 2, 0);
                session.CommandGate.Wait();
                try
                {
                    var before = session.Selected;
                    string positions = fixture.Snapshot("SELECT id,revision,town,area,x,y FROM characters ORDER BY id");
                    fixture.Sql($"CREATE TRIGGER fail_fiendwar_waiting_exit BEFORE UPDATE OF area ON characters WHEN NEW.id={peer.Id} AND NEW.area=1 " +
                        "BEGIN SELECT RAISE(ABORT,'fiendwar waiting exit rollback'); END");
                    bool failed = false;
                    try { session.Travel(request); }
                    catch (Microsoft.Data.Sqlite.SqliteException) { failed = true; }
                    finally { fixture.Sql("DROP TRIGGER fail_fiendwar_waiting_exit"); }
                    That(failed && ReferenceEquals(session.Selected, before) &&
                        positions == fixture.Snapshot("SELECT id,revision,town,area,x,y FROM characters ORDER BY id"),
                        "出口SQL失败保留原角色及全员持久位置，不能提前消费离开事实");
                }
                finally { session.CommandGate.Release(); }
            }
            var finalView = battle.View;
            ExitWaiting(peer, accepted: true);
            session.CommandGate.Wait();
            try
            {
                That(!session.NeedsFiendwarFinalReturn() && session.ReturnFromFiendwarBattlefield() is null &&
                    ReferenceEquals(session.CurrentRaidBattle(actor), battle),
                    "成功出口保留原奖励绑定，旧最终返场执行复验不再归位");
            }
            finally { session.CommandGate.Release(); }
            battle.Publish(finalView);
            That(!Drain(peer).Any(row => row is { Kind: 0, Opcode: 24, Body: [57, 2, ..] }) && peer.SavedTownPosition().Area == 1,
                "迟到原终局Publish不把已保存离开的本人拉回候战房");
            ExitWaiting(peer, accepted: false, destination: 2);
            string receipts = fixture.Snapshot("SELECT * FROM character_raid_reward_receipts WHERE character_id=$p0 ORDER BY kind", peer.Id);
            string assets = fixture.Snapshot("SELECT * FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) +
                fixture.Snapshot("SELECT * FROM account_material_balances ORDER BY account,item_id");
            foreach (byte kind in new byte[] { 1, 0 })
            {
                peer.Send(660, [kind, 3]);
                That(Drain(peer).Any(row => row is { Kind: 1, Opcode: 660, Body: [1] }), "合法出图后仍可重放本人原660收据");
            }
            That(receipts == fixture.Snapshot("SELECT * FROM character_raid_reward_receipts WHERE character_id=$p0 ORDER BY kind", peer.Id) &&
                assets == fixture.Snapshot("SELECT * FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) +
                    fixture.Snapshot("SELECT * FROM account_material_balances ORDER BY account,item_id"),
                "出图与旧660重放均不重复发放完整冻结资产");
        }

        TcpPeer Reconnect(int index, bool advanceToDeadline = true)
        {
            var old = peers[index]; ushort id = old.Id;
            string before = fixture.Snapshot("SELECT * FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", id);
            old.Dispose();
            var wait = Stopwatch.StartNew();
            while (fixture.LukeRejoinCandidate(id) is not { OldOwnerReleased: true } && wait.Elapsed < TimeSpan.FromSeconds(10))
                Task.Delay(10).GetAwaiter().GetResult();
            var candidate = fixture.LukeRejoinCandidate(id);
            That(candidate is { OldOwnerReleased: true }, "漩涡真实断线释放原owner后保留原团五分钟候选");
            if (count == 1 && advanceToDeadline) clock.Advance(299);
            var fresh = Open(fixture, "fiend" + count + "x" + index,
                gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
            ConfigureBattlePassPeer(fresh);
            peers[index] = fresh;
            var selected = fresh.Select().Concat(Drain(fresh)).ToArray();
            That(selected.Any(frame => frame is { Kind: 0, Opcode: 835 } &&
                BinaryPrimitives.ReadUInt32LittleEndian(frame.Body) == candidate!.Key), "新连接收到指向原团的835");
            fresh.Send(668, BitConverter.GetBytes(candidate!.Key + 1));
            That(Drain(fresh).Any(frame => frame is { Kind: 1, Opcode: 668, Body: [0, 19, 0] }), "错团重返拒绝且不消费候选");
            fresh.Send(668, BitConverter.GetBytes(candidate.Key));
            var rejoined = Drain(fresh);
            That(rejoined.Any(frame => frame is { Kind: 1, Opcode: 668, Body: [1] }), "668实际恢复原Battle与战场位置");
            That(rejoined.Any(frame => frame is { Kind: 0, Opcode: 1522, Body: [] }) &&
                FacilityIds(rejoined).Order().SequenceEqual(Enumerable.Range(81, 8).Select(value => (uint)value)),
                "真实668 START后完整同步当前设施，不把重返当作历史设施消息重播");
            // 单人第299秒成功重返后保持在线跨过原300秒，再走原668幂等及后续战场操作。
            if (count == 1 && advanceToDeadline) clock.Advance(1);
            fresh.Send(668, BitConverter.GetBytes(candidate.Key));
            var replayed = Drain(fresh);
            That(replayed.Any(frame => frame is { Kind: 1, Opcode: 668, Body: [1] }) &&
                fixture.Snapshot("SELECT * FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", id) == before &&
                fixture.Query("SELECT count(*) FROM character_raid_runs WHERE character_id=$p0", id) is [[1L]],
                "重返及重复请求不重扣门票、不新建入场或重抽奖励");
            That(replayed.Any(frame => frame is { Kind: 0, Opcode: 1522, Body: [] }) &&
                FacilityIds(replayed).Order().SequenceEqual(Enumerable.Range(81, 8).Select(value => (uint)value)),
                "同连接重复668实际重建START后不能沿用旧设施cache而漏掉同步");
            foreach (var peer in peers.Where(peer => peer != fresh)) Drain(peer);
            return fresh;
        }

        void CompletePriorCommands()
        {
            var wait = Stopwatch.StartNew();
            var previous = new System.Text.Json.JsonElement[peers.Count];
            System.Text.Json.JsonElement[] beforeEvents = [];
            // 同一份完整日志快照固定全员当前连接/代际/选角epoch，不能借旧连接满足屏障。
            while (wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                beforeEvents = fixture.Events();
                for (int index = 0; index < peers.Count; index++)
                {
                    var peer = peers[index];
                    previous[index] = default;
                    var selected = beforeEvents.LastOrDefault(row => row.GetProperty("Kind").GetString() == "selected" &&
                        row.GetProperty("Detail").GetProperty("Character").GetUInt16() == peer.Id);
                    if (selected.ValueKind == System.Text.Json.JsonValueKind.Undefined) continue;
                    int currentConnection = selected.GetProperty("Detail").GetProperty("Connection").GetInt32();
                    previous[index] = beforeEvents.LastOrDefault(row => row.GetProperty("Kind").GetString() == "command_completed" &&
                        row.GetProperty("Detail").GetProperty("Connection").GetInt32() == currentConnection &&
                        row.GetProperty("Detail").GetProperty("Character").ValueKind == System.Text.Json.JsonValueKind.Number &&
                        row.GetProperty("Detail").GetProperty("Character").GetUInt16() == peer.Id);
                }
                if (previous.All(row => row.ValueKind != System.Text.Json.JsonValueKind.Undefined)) break;
                Task.Delay(10).GetAwaiter().GetResult();
            }
            int eventBoundary = beforeEvents.Length;
            var pending = new List<(int Connection, long Generation, long Epoch, ushort Character, ulong Serial, ushort Sequence)>();
            for (int index = 0; index < peers.Count; index++)
            {
                var peer = peers[index];
                That(previous[index].ValueKind != System.Text.Json.JsonValueKind.Undefined,
                    $"开战前取得成员{peer.Id}本连接完成身份，不能只凭ACK");
                var before = previous[index].GetProperty("Detail");
                pending.Add((before.GetProperty("Connection").GetInt32(), before.GetProperty("Generation").GetInt64(),
                    before.GetProperty("SelectionEpoch").GetInt64(), peer.Id, before.GetProperty("RequestSerial").GetUInt64(),
                    peer.NextClientSequence));
                That(wait.Elapsed < TimeSpan.FromSeconds(10), "发送1278前仍在10秒轮询/阶段边界预算内");
                // 仍逐人成帧读取及执行全部Observe/原生握手；只合并其后的日志落盘等待。
                Drain(peer);
                That(wait.Elapsed < TimeSpan.FromSeconds(10), "1278读取后核10秒阶段边界，不声称中断socket读取");
            }
            var completed = new bool[pending.Count];
            while (wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                // 每轮只读取解析一次日志，全员共享同一完成尾界，避免逐人等待一秒落盘。
                foreach (var row in fixture.Events().Skip(eventBoundary))
                {
                    if (row.GetProperty("Kind").GetString() != "command_completed") continue;
                    var detail = row.GetProperty("Detail");
                    for (int index = 0; index < pending.Count; index++)
                    {
                        var member = pending[index];
                        if (detail.GetProperty("Connection").GetInt32() == member.Connection &&
                            detail.GetProperty("Generation").GetInt64() == member.Generation &&
                            detail.GetProperty("SelectionEpoch").GetInt64() == member.Epoch &&
                            detail.GetProperty("Character").ValueKind == System.Text.Json.JsonValueKind.Number &&
                            detail.GetProperty("Character").GetUInt16() == member.Character &&
                            detail.GetProperty("Opcode").GetUInt16() == 1278 &&
                            detail.GetProperty("Sequence").GetUInt16() == member.Sequence &&
                            detail.GetProperty("RequestSerial").GetUInt64() > member.Serial)
                            completed[index] = true;
                    }
                }
                if (completed.All(value => value)) break;
                Task.Delay(10).GetAwaiter().GetResult();
            }
            for (int index = 0; index < pending.Count; index++)
            {
                var member = pending[index];
                That(completed[index], $"成员{member.Character}连接{member.Connection}/代际{member.Generation}/epoch{member.Epoch}/1278序号{member.Sequence}完成全部请求刷新，10秒轮询/阶段边界预算内不重发开战");
            }
            That(wait.Elapsed < TimeSpan.FromSeconds(10), "全员完成日志核对仍在原10秒总预算内");
        }

        GameSession[] TeamProbeSessions(TcpPeer[] team)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var host = typeof(TcpTestFixture).GetField("runtimeHost", flags)!.GetValue(fixture)!;
            var protocol = host.GetType().GetFields(flags).Select(field => field.GetValue(host)).OfType<GameProtocolHandler>().Single();
            var directory = typeof(GameProtocolHandler).GetFields(flags).Select(field => field.GetValue(protocol)).OfType<OnlineSessionDirectory>().Single();
            var sessions = team.Select((peer, member) => directory.Find("fiend" + count + "x" + member)!).ToArray();
            That(sessions.Length == 4 && sessions.Select((session, member) => session.Selected!.Id == team[member].Id &&
                session.PartyDungeon is not null && ReferenceEquals(session.PartyDungeon, sessions[0].PartyDungeon)).All(value => value),
                "只读诊断取得本场四名原连接Session及同一共享实例，不创建替身actor或直接签发死亡");
            return sessions;
        }

        static SinglePlayerDungeonRun? TeamProbeRun(GameSession session)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var context = typeof(GameSession).GetProperty("formalDungeon", flags)!.GetValue(session);
            if (context is null) return null;
            return (SinglePlayerDungeonRun)context.GetType().GetProperty("Run", flags | System.Reflection.BindingFlags.Public)!.GetValue(context)!;
        }

        static PreparedDungeonDeath? TeamProbePending(GameSession session)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var run = TeamProbeRun(session);
            if (run is null) return null;
            return (PreparedDungeonDeath?)typeof(SinglePlayerDungeonRun).GetField("pendingDeath", flags)!.GetValue(run);
        }

        static void VerifyTeamProbeFrozen(PartyDungeonInstance instance, GameSession[] sessions, TcpPeer[] team,
            ushort key, uint monster, DateTimeOffset planned)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            var pending = typeof(PartyDungeonInstance).GetField("pendingDeath", flags)!.GetValue(instance)!;
            var type = pending.GetType();
            That((bool)type.GetProperty("RaidEligibilitiesCaptured", flags)!.GetValue(pending)!,
                "原writer排队前全部当前成员的只读资格快照回调已完成");
            var tickets = (System.Collections.IDictionary)type.GetProperty("RaidEligibilities", flags)!.GetValue(pending)!;
            That(tickets.Count == 4, "本场资格字典仅包含四名原实际参与者");
            var references = new List<object>();
            foreach (var (peer, member) in team.Select((peer, member) => (peer, member)))
            {
                var ticket = tickets[peer.Id];
                That(ticket is not null, "团队当前成员各自在本人preflight时取得合法资格，非仅首成员非空");
                var ticketType = ticket!.GetType();
                var identity = (DungeonRunIdentity)ticketType.GetField("identity", flags)!.GetValue(ticket)!;
                var run = (SinglePlayerDungeonRun)ticketType.GetField("run", flags)!.GetValue(ticket)!;
                var actor = (RaidActor)ticketType.GetField("actor", flags)!.GetValue(ticket)!;
                var map = (DfoServer.GameWorld.Dungeons.DungeonMap)ticketType.GetField("map", flags)!.GetValue(ticket)!;
                var at = (DateTimeOffset)ticketType.GetProperty("CapturedAt", flags)!.GetValue(ticket)!;
                That(ReferenceEquals(run, TeamProbeRun(sessions[member])) && identity == run.Snapshot.Identity &&
                    identity.CharacterId == peer.Id && actor.Character == peer.Id && ReferenceEquals(actor.Session, sessions[member]) &&
                    map == run.Snapshot.CurrentMap && Convert.ToUInt16(ticketType.GetField("monsterKey", flags)!.GetValue(ticket)) == key &&
                    Convert.ToUInt32(ticketType.GetField("monsterId", flags)!.GetValue(ticket)) == monster &&
                    (RaidKind)ticketType.GetProperty("Kind", flags)!.GetValue(ticket)! == RaidKind.Fiendwar && at == planned,
                    "四份资格分别绑定原actor/run/角色/地图/怪物和本人冻结时刻，恒定测试时钟尚未跨期限");
                if (member != 0)
                    That(TeamProbePending(sessions[member]) is null,
                        "后续成员只取得无副作用资格快照，首成员等writer时尚未预签原死亡或EventId");
                references.Add(ticket);
                Console.WriteLine($"TEAM_PREFLIGHT_OBS member={member} character={peer.Id} at={at:O} kind=Fiendwar key={key} monster={monster}");
            }
            That(references.Distinct(ReferenceEqualityComparer.Instance).Count() == 4,
                "四名实际参与者各持独立资格对象，不能共享首人的角色票据");
        }

        string TeamProbeSnapshot(TcpPeer peer)
        {
            int member = peers.FindIndex(candidate => ReferenceEquals(candidate, peer));
            string account = "fiend" + count + "x" + member;
            return System.Text.Json.JsonSerializer.Serialize(new object[]
            {
                fixture.Query("SELECT * FROM characters WHERE id=$p0", peer.Id),
                fixture.Query("SELECT * FROM character_dungeon_growth_receipts WHERE character_id=$p0 ORDER BY event_id", peer.Id),
                fixture.Query("SELECT * FROM character_fiendwar_title_facts WHERE character_id=$p0 ORDER BY quest_id", peer.Id),
                fixture.Query("SELECT * FROM character_title_progress WHERE character_id=$p0 ORDER BY quest_id", peer.Id),
                fixture.Query("SELECT * FROM account_battle_pass_source_events WHERE account=$p0 ORDER BY source_kind,source_id", account),
                fixture.Query("SELECT * FROM account_battle_pass_mission_progress WHERE account=$p0 ORDER BY season_key,category,period_key,mission_id", account),
                fixture.Query("SELECT * FROM account_battle_pass_seasons WHERE account=$p0 ORDER BY season_key", account)
            });
        }

        void VerifyBattlePassTeamCommitted(TcpPeer[] team, string stage, List<WirePacket>[]? packets = null)
        {
            foreach (var (peer, member) in team.Select((peer, member) => (peer, member)))
            {
                string account = "fiend" + count + "x" + member;
                var growth = fixture.Query("SELECT event_id,amount FROM character_dungeon_growth_receipts WHERE character_id=$p0", peer.Id);
                long sources = Convert.ToInt64(fixture.Query("SELECT count(*) FROM account_battle_pass_source_events WHERE account=$p0 AND source_kind='fiendwar_team_monster_death'", account)[0][0]);
                long progress = Convert.ToInt64(fixture.Query("SELECT coalesce(sum(current_count),0) FROM account_battle_pass_mission_progress WHERE account=$p0 AND category=0 AND mission_id=1", account)[0][0]);
                string titles = System.Text.Json.JsonSerializer.Serialize(fixture.Query("SELECT total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7007", peer.Id));
                Console.WriteLine($"TEAM_BOUNDARY_OBS stage={stage} member={member} character={peer.Id} growth={growth.Length} sources={sources} daily1={progress} titles={titles}");
                That(growth.Length == 1 && Convert.ToInt64(growth[0][1]) == 0 && sources == 1 && progress == 1,
                    "团队每名原实际参与者的真实死亡均只提交一次原成长、来源和每日击杀1");
                if (packets is not null)
                {
                    var observer = new CharacterRepository(fixture.Database);
                    observer.ConfigureBattlePassMissions(battlePassProbe!);
                    using var observerOwner = new AccountOwners().Acquire(account, () => { });
                    var state = observer.ReadBattlePassMissions(observerOwner, clock.GetUtcNow())!;
                    That(packets[member].Any(row => row is { Kind: 0, Opcode: 1801 } && row.Body.SequenceEqual(state.ToPayload())),
                        "团队各成员由原死亡投影发布提交后的完整权威1801，不依赖主动刷新");
                }
            }
            That(fixture.Query("SELECT count(DISTINCT event_id) FROM character_dungeon_growth_receipts WHERE account LIKE 'fiend4x%'") is [[4L]],
                "四名角色各持独立原EventId，不把共享怪物键当跨角色成长事件");
        }

        void VerifyBattlePassTeamBoundary(TcpPeer[] team, byte[] map, int offset)
        {
            var sessions = TeamProbeSessions(team);
            ushort key = U16(map, offset + 6);
            byte[] request = FormalDungeonTcpTests.Death(key, team[0].Id, map[offset + 12]);
            if (battlePassCase == 1)
            {
                var failed = team[1];
                string beforeFailed = TeamProbeSnapshot(failed);
                fixture.Sql("CREATE TRIGGER fail_team_bp BEFORE INSERT ON account_battle_pass_source_events " +
                    "WHEN NEW.account='fiend4x1' AND NEW.source_kind='fiendwar_team_monster_death' " +
                    "BEGIN SELECT RAISE(ABORT,'team battle pass rollback'); END");
                string committedFirst;
                Guid retryEvent;
                try
                {
                    That(partyRemovals.TryGetValue(team[0].Id, out var removal), "团队晚SQL故障前已取得原队伍完整移除身份");
                    team[0].Send(39, request);
                    team[0].ClosedAfterFiendwarPartyRemoval(removal!);
                    That(SpinWait.SpinUntil(() => fixture.LukeRejoinCandidate(team[0].Id) is { OldOwnerReleased: true },
                        TimeSpan.FromSeconds(10)), "SQL异常真实关闭原报告连接并释放其owner，存活成员保留原共享实例");
                    That(TeamProbeSnapshot(failed) == beforeFailed,
                        "第二成员战令来源晚SQL失败原子回滚其完整角色、原成长、称号事实/进度与战令源/任务/赛季版本");
                    That(fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts WHERE character_id=$p0", team[0].Id) is [[1L]] &&
                        fixture.Query("SELECT count(*) FROM account_battle_pass_source_events WHERE account='fiend4x0' AND source_kind='fiendwar_team_monster_death'") is [[1L]] &&
                        team.Skip(1).All(peer => fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts WHERE character_id=$p0", peer.Id) is [[0L]]),
                        "保留原逐角色事务：先成员已提交不回滚，失败及后续成员没有半提交");
                    committedFirst = TeamProbeSnapshot(team[0]);
                    var failedPending = TeamProbePending(sessions[1]);
                    That(failedPending is { BattlePassActivity.SourceKind: "fiendwar_team_monster_death" } &&
                        failedPending.Death.Identity.CharacterId == failed.Id && failedPending.Death.EventId != Guid.Empty,
                        "晚SQL失败保留失败成员原权威pending和战令来源，不撤销再签新死亡");
                    retryEvent = failedPending!.Death.EventId;
                    Console.WriteLine("TEAM_ROLLBACK_OBS firstCommitted=1 failedGrowth=0 failedSources=0 laterGrowth=0");
                }
                finally { fixture.Sql("DROP TRIGGER fail_team_bp"); }
                foreach (var peer in team.Skip(1)) Drain(peer);
                team[1].Send(39, FormalDungeonTcpTests.Death(key, team[1].Id, map[offset + 12]));
                var retried = team.Skip(1).Select(Drain).ToArray();
                That(retried[0].Any(row => row is { Kind: 0, Opcode: 38 }), "存活原成员以同一真实怪物键重试原共享pending死亡并收到成功");
                That(TeamProbeSnapshot(team[0]) == committedFirst, "共享pending重试跳过已完成首成员，不重发或重写其原事务");
                VerifyBattlePassTeamCommitted(team, "rollback-retry");
                That(fixture.Query("SELECT event_id FROM character_dungeon_growth_receipts WHERE character_id=$p0", failed.Id)
                    is [[string retriedEvent]] && retriedEvent == retryEvent.ToString("N"),
                    "存活成员共享pending重试提交晚SQL失败前的同一EventId，不重抽或重签来源");
                string[] committed = team.Select(TeamProbeSnapshot).ToArray();
                team[1].Send(39, FormalDungeonTcpTests.Death(key, team[1].Id, map[offset + 12]));
                foreach (var peer in team.Skip(1)) Drain(peer);
                That(team.Select(TeamProbeSnapshot).SequenceEqual(committed), "晚SQL重试成功后同39重放不重复任何角色成长、称号或战令状态");
                return;
            }
            That(battlePassCase == 2, "团队边界探针类型明确");
            var originalWriterGate = (SemaphoreSlim)(typeof(SqliteWriteGate)
                .GetField("Gate", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(null) ?? throw new InvalidOperationException("原writer gate缺失"));
            var waiterField = typeof(SemaphoreSlim).GetField("m_waitCount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? typeof(SemaphoreSlim).GetField("_waitCount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("原writer waiter计数不可观测");
            var planned = clock.GetUtcNow();
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = fixture.Database, Pooling = false }.ToString()))
            {
                connection.Open();
                using var heldWriter = connection.BeginWrite("FiendwarRaidTcpTests.TeamDeathWriterHold");
                using var transaction = heldWriter.Transaction;
                That(originalWriterGate.CurrentCount == 0 && SqliteWriteGate.ActiveWriters == 1, "团队原writer已真实占用");
                team[0].Send(39, request);
                That(SpinWait.SpinUntil(() => Convert.ToInt32(waiterField.GetValue(originalWriterGate)) >= 1,
                    TimeSpan.FromSeconds(10)), "团队真实39已到达原writer排队，未由测试直接生成死亡");
                VerifyTeamProbeFrozen(sessions[0].PartyDungeon!, sessions, team, key, U32(map, offset + 8), planned);
                clock.AdvanceMillisecondsWithoutCallbacks(3610 * 1000);
                That(clock.GetUtcNow() == planned.AddSeconds(3610), "writer仍占用时跨过团队总战场和本遭遇期限，不执行回调代替原死亡");
            }
            var completed = team.Select(Drain).ToArray();
            That(completed[0].Any(row => row is { Kind: 0, Opcode: 38 }), "原时限内接纳的团队死亡在writer释放后成功投影");
            VerifyBattlePassTeamCommitted(team, "writer-deadline", completed);
            string[] committedWriter = team.Select(TeamProbeSnapshot).ToArray();
            team[0].Send(39, request);
            foreach (var peer in team) Drain(peer);
            That(team.Select(TeamProbeSnapshot).SequenceEqual(committedWriter), "全员冻结后的跨writer期限原39重放不重复任何已提交状态");
        }

        void ConfigureBattlePassPeer(TcpPeer peer)
        {
            if (battlePassProbe is null) return;
            peer.ExpectedOpenEvents = [282, 2449, 414, 181, ServerEventService.NolanVisibilityId, ServerEventService.MileageShopId, 2520];
            peer.ExpectedBattlePassEnd = checked((uint)battlePassProbe.End.ToUnixTimeSeconds());
        }

        void ReturnFromClearedMenu(TcpPeer[] team, byte option)
        {
            string Ledger() => fixture.Snapshot("SELECT * FROM character_raid_runs ORDER BY character_id,raid_type") +
                fixture.Snapshot("SELECT * FROM character_raid_reward_receipts ORDER BY character_id,kind") +
                fixture.Snapshot("SELECT * FROM guild_contribution_events ORDER BY character_id,event_id") +
                fixture.Snapshot("SELECT * FROM character_dungeon_growth_receipts ORDER BY character_id,event_id");
            string before = Ledger();
            VerifyPlayResultReport(team, true, "已清房");
            VerifyPlayResultReport(team, true, "精确重复");
            VerifyPlayResultReport(team, false, "非原入场名册", foreignMember: true);
            VerifyPlayResultReport(team, false, "正文检查值损坏", corrupt: true);
            if (team.Length > 1)
            {
                team[1].Send(72, [1, option]);
                foreach (var peer in team)
                    That(!Drain(peer).Any(row => row is { Kind: 1, Opcode: 72, Body: [1, ..] } or
                        { Kind: 0, Opcode: 24 or 15 or 27 or 28 or 29 }), "非队长不能通过清房菜单带队退场或重开");
                That(before == Ledger(), "非队长清房菜单拒绝不改原通关与奖励账本");
            }
            team[0].Send(72, [1, option]);
            foreach (var peer in team)
            {
                var rows = Drain(peer);
                int ack = rows.FindIndex(row => row is { Kind: 1, Opcode: 72, Body: [1, 1, 2] });
                int town = rows.FindIndex(row => row is { Kind: 0, Opcode: 24, Body: [57, ..] });
                That(ack >= 0 && town > ack && !rows.Any(row => row is { Kind: 0, Opcode: 15 or 27 or 28 or 29 }),
                    "真实漩涡清房菜单" + option + "先确认返回再全队回当前战场，不重开普通选图");
            }
            That(before == Ledger(), "真实清房菜单退场不重复通关、次数、奖励或死亡账本");
            VerifyPlayResultReport(team, false, "已退出原Run");
            team[0].Send(72, [1, option]);
            foreach (var peer in team)
                That(!Drain(peer).Any(row => row is { Kind: 1, Opcode: 72, Body: [1, ..] } or
                    { Kind: 0, Opcode: 24 or 15 or 27 or 28 or 29 }), "已退场旧清房菜单重放不再次迁移或重开");
            That(before == Ledger(), "旧清房菜单重放不重复原账本");
        }

        void VerifyPlayResultReport(TcpPeer[] team, bool accepted, string stage, bool foreignMember = false, bool corrupt = false)
        {
            string State() => fixture.Snapshot() +
                fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") +
                fixture.Snapshot("SELECT * FROM character_inventory_slots ORDER BY character_id,list_type,slot_index") +
                fixture.Snapshot("SELECT * FROM character_raid_runs ORDER BY character_id,raid_type") +
                fixture.Snapshot("SELECT * FROM character_raid_reward_receipts ORDER BY character_id,kind") +
                fixture.Snapshot("SELECT * FROM character_dungeon_settlement_receipts ORDER BY character_id,event_id") +
                fixture.Snapshot("SELECT * FROM character_dungeon_growth_receipts ORDER BY character_id,event_id") +
                fixture.Snapshot("SELECT * FROM mailbox_messages");
            string before = State();
            bool IsReportOutcome(System.Text.Json.JsonElement row)
            {
                if (!row.TryGetProperty("Kind", out var kind)) return false;
                if (kind.GetString() == "raid_dungeon_play_result_received") return true;
                if (kind.GetString() != "unimplemented" || !row.TryGetProperty("Detail", out var detail) ||
                    !detail.TryGetProperty("Opcode", out var opcode)) return false;
                return opcode.ValueKind == System.Text.Json.JsonValueKind.Number && opcode.GetUInt16() == 46;
            }
            var beforeEvents = fixture.Events();
            int eventsBefore = beforeEvents.Length;
            int outcomesBefore = beforeEvents.Count(IsReportOutcome);
            var members = team.Select(peer => (peer.Id, (byte)90)).ToArray();
            if (foreignMember) members = [.. members, (ushort.MaxValue, (byte)90)];
            byte[] report = DungeonSettlementProtocolTests.Report(members);
            if (corrupt) report[^1] ^= 1;
            foreach (var peer in team)
            {
                peer.Send(46, report);
                That(!Drain(peer).Any(row => row is { Kind: 1, Opcode: 46 } or { Kind: 0, Opcode: 34 or 35 }),
                    "漩涡46" + stage + "不伪造ACK或普通结果页/翻牌");
            }
            // ACK1278先于日志定时落盘。接纳及拒绝都必须等本轮每个46的处理结果完整落盘，
            // 不能把“暂时读不到接纳”视为拒绝，也不能让上一轮迟到日志混入本轮。
            System.Text.Json.JsonElement[] observed = [];
            That(SpinWait.SpinUntil(() =>
            {
                observed = fixture.Events();
                return observed.Count(IsReportOutcome) >= outcomesBefore + team.Length;
            }, TimeSpan.FromSeconds(10)), "漩涡46" + stage + "全部接纳/拒绝处理日志在有界预算内落盘");
            var outcomes = observed.Skip(eventsBefore).Where(IsReportOutcome).ToArray();
            That(outcomes.Length == team.Length, "漩涡46" + stage + "每个真实请求恰有一个处理结果");
            var received = outcomes
                .Where(row => row.GetProperty("Kind").GetString() == "raid_dungeon_play_result_received")
                .Select(row => row.GetProperty("Detail")).ToArray();
            That(received.Length == (accepted ? team.Length : 0) && received.All(detail =>
                team.Any(peer => detail.GetProperty("Character").GetUInt16() == peer.Id) &&
                detail.GetProperty("Members").GetInt32() == team.Length),
                "漩涡46" + stage + "依据真实清图/原成员边界明确接纳或拒绝");
            That(before == State(), "漩涡46" + stage + "不改变角色资产、通关、次数、普通结算或奖励账本");
        }

        List<WirePacket> Drain(TcpPeer peer)
        {
            var frames = AntonTcpProbe.Barrier(peer, "fiendwar party " + count);
            foreach (var frame in frames) Observe(peer, frame);
            return frames;
        }
        void Observe(TcpPeer peer, WirePacket frame)
        {
                if (frame is { Kind: 0, Opcode: 31 or 24 })
                {
                    var seen = clearFrames.GetValueOrDefault(peer.Id);
                    clearFrames[peer.Id] = frame.Opcode == 31 ? (seen.Clear + 1, seen.Town) : (seen.Clear, seen.Town + 1);
                }
                if (frame is { Kind: 0, Opcode: 1526 or 1527 })
                {
                    int width = frame.Opcode == 1526 ? 10 : 14;
                    That(frame.Body.Length == 1 + frame.Body[0] * width, "自然路线依据完整真实兵线通知");
                    var units = frame.Opcode == 1526 ? fieldMonsters : fieldEnemies;
                    for (int index = 0; index < frame.Body[0]; index++)
                    {
                        int at = 1 + index * width;
                        if (U32(frame.Body, at + 6) == 1) units.Add(frame.Body[at]);
                        else if (U32(frame.Body, at + 6) == 2) units.Remove(frame.Body[at]);
                        else That(false, "兵线通知操作只能是原生增加或移除");
                    }
                }
                if ((count == 1 || battlePassCase == 1) && server != 0 && frame is { Kind: 0, Opcode: 9, Body.Length: > 11 } && frame.Body[9] == 0)
                {
                    That(U16(frame.Body) == 1 && U16(frame.Body, 2) == 9999 && U16(frame.Body, 4) != 0 &&
                        frame.Body[6] == server && frame.Body[7] == 39 && frame.Body[8] == 0 && frame.Body[10] == 0,
                        "自然队伍名册的完整移除前缀匹配本场server、channel与队伍");
                    partyRemovals[peer.Id] = frame.Body[..9].Concat(new byte[] { 3, 0 }).ToArray();
                }
                if (frame is { Kind: 0, Opcode: 1554 })
                    That(readingSupport, "移动、进退图、重返及持续战况不重播已写或过期的支援提示");
                That(frame is not { Kind: 0, Opcode: 587 }, "漩涡只走自己的1523状态合同");
                if (frame is { Kind: 0, Opcode: 29 }) dungeonScenes.Add(peer.Id);
                if (frame is { Kind: 0, Opcode: 24, Body: [57, byte area, ..] })
                { dungeonScenes.Remove(peer.Id); locations[peer.Id] = area; }
                if (frame is { Kind: 0, Opcode: 601, Body.Length: 10 })
                {
                    That(!dungeonScenes.Contains(peer.Id) && returned.Contains(peer.Id), "真实24返城先于最终601，不在旧副本场景开电影");
                    That(U32(frame.Body, 2) > 0 && locations[peer.Id] == 2 &&
                        fixture.Query("SELECT town,area FROM characters WHERE id=$p0", peer.Id) is [[57L, 2L]],
                        "团队结果使用真实耗时，全部成员已保存回起始候战房");
                    results.Add(peer.Id);
                }
                if (frame is { Kind: 0, Opcode: 1523, Body: [3, 0, 0] })
                {
                    That(results.Contains(peer.Id), "最终601先于1523成功演出");
                    victories.Add(peer.Id);
                }
                if (frame is { Kind: 0, Opcode: 600, Body: [3, > 0, ..] })
                {
                    var table = FiendwarPacketTests.ReadTeamResults(frame.Body);
                    That(table.Keys.Order().SequenceEqual(peers.Select(member => member.Id).Order()), "团队第二页包含全部合格1/4/8名成员，无遗漏或组外owner");
                    teamRewards[peer.Id] = table;
                }
                if (frame is { Kind: 0, Opcode: 1523, Body: [4, 0, 0] })
                {
                    That(teamRewards.ContainsKey(peer.Id), "完整团队权益表先于state4装配第二页");
                    movieCards.Add(peer.Id);
                }
                if (frame is { Kind: 0, Opcode: 600, Body: [byte kind, 0] })
                {
                    That(movieCards.Contains(peer.Id), "1523四先于600原生选择列表");
                    movieChoices.Add((peer.Id, kind));
                }
                if (frame is { Kind: 0, Opcode: 24, Body.Length: >= 2 } && frame.Body[0] == 57) returned.Add(peer.Id);
                if (frame is not { Kind: 0, Opcode: 1530, Body.Length: > 0 }) return;
                for (int i = 0; i < frame.Body[0]; i++)
                    symbols[(peer.Id, BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(1 + i * 8)))] =
                        BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(5 + i * 8));
        }
        void WaitReturn(TcpPeer[] team)
        {
            foreach (var peer in team)
            {
                for (int budget = 0; budget < 256 && !returned.Contains(peer.Id); budget++)
                    Observe(peer, peer.Read());
                That(returned.Contains(peer.Id), "保存本侧成果后自动正常返回战场"); Drain(peer);
            }
        }
        void BossReport(TcpPeer[] team, uint operation, uint value, int reporterIndex = 0)
        {
            var reporter = team[reporterIndex];
            reporter.Send(1554, Build(writer => { writer.Write(operation); writer.Write(value); }));
            var frames = Drain(reporter);
            That(frames.Any(row => row is { Kind: 0, Opcode: 1530 }), "Boss报告通过正式实例校验后发布真实机制符号");
            That(!frames.Any(row => row.Opcode == 1554), "Boss报告不伪造同号支援通知或未知成功ACK");
            foreach (var peer in team.Where(peer => peer != reporter)) Drain(peer);
        }
        void SupportRequest(TcpPeer source, byte[] body, byte? accepted)
        {
            string before = System.Text.Json.JsonSerializer.Serialize(fixture.Query(
                "SELECT id,revision FROM characters ORDER BY id"));
            source.Send(1570, body);
            readingSupport = accepted.HasValue;
            foreach (var peer in peers.OrderBy(peer => peer == source ? 0 : 1))
            {
                var frames = Drain(peer);
                var notices = frames.Where(row => row is { Kind: 0, Opcode: 1554 }).ToArray();
                That(notices.Length == (accepted.HasValue ? 1 : 0), "真实1570仅向原团全体广播一次合格团长支援，拒绝不通知");
                if (accepted is { } lane) Bytes(notices.Single().Body, [lane], "真实1554完整字节为上中下路线号");
                That(!frames.Any(row => row is { Kind: 1, Opcode: 1570 }), "1570不伪造原生空回调的成功ACK");
            }
            readingSupport = false;
            That(before == System.Text.Json.JsonSerializer.Serialize(fixture.Query(
                "SELECT id,revision FROM characters ORDER BY id")), "支援显示不修改角色持久revision或资产");
        }
        void RetreatDefeatedTeam(TcpPeer[] team)
        {
            var sessions = Sessions(team);
            var actors = sessions.Select(session => session.ReadLukeDisconnectActorHint()!).ToArray();
            var battle = sessions[0].CurrentRaidBattle(actors[0])!;
            Guid run = sessions[0].PartyDungeon!.Id;
            var target = sessions[0].CurrentFiendwarPending()!.Target;
            var counts = actors.Select(actor => battle.View.FiendwarFailureCounts.GetValueOrDefault(actor.Character)).ToArray();
            var failedAt = clock.GetUtcNow();
            string Wallets() => fixture.Snapshot("SELECT id,revive_coins FROM characters ORDER BY id");
            string wallets = Wallets();
            foreach (var peer in team)
            {
                peer.Send(42);
                var frames = Drain(peer);
                That(frames.Count(row => row is { Kind: 1, Opcode: 42, Body: [1] }) == 1 &&
                    frames.Any(row => row is { Kind: 0, Opcode: 24, Body: [57, byte area, ..] } && area == battle.FiendwarBaseArea),
                    "未清图真实42恰一次成功ACK并实际24返回资源基地");
            }
            CompletePriorCommands();
            foreach (var peer in team) Drain(peer);
            That(battle.View.Fiendwar!.FailedTargets[target.Area] == new FiendwarFieldEncounter(run, target) &&
                battle.View.Fiendwar.FailedTargetTimes[target.Area] == failedAt && Wallets() == wallets,
                "主动战败保持原Run、完整target和首次失败时刻，退出不更改先前实际消耗的钱包");
            FinishDefeatRecovery(team, battle, actors, counts, failedAt);
        }
        void FinishDefeatRecovery(TcpPeer[] team, AntonRaidBattle battle, RaidActor[] actors, int[] beforeCounts,
            DateTimeOffset expectedFailureAt)
        {
            CompletePriorCommands();
            foreach (var peer in team) Drain(peer);
            var sessions = Sessions(team);
            var durations = battle.FiendwarDefinition!.DieImprisonSeconds;
            var counts = battle.View.FiendwarFailureCounts;
            var ends = battle.View.FiendwarRecoveryEnds;
            foreach (int index in Enumerable.Range(0, team.Length))
            {
                var peer = team[index];
                var session = sessions[index];
                var position = session.Selected!.Position;
                That(session.Phase == SessionPhase.Town && session.PartyDungeon is null && position.Town == 57 &&
                    position.Area == battle.FiendwarBaseArea && session.Selected.Return == position &&
                    peer.SavedTownPosition() == position && locations[peer.Id] == battle.FiendwarBaseArea &&
                    fixture.Query("SELECT town,area,x,y,return_town,return_area,return_x,return_y FROM characters WHERE id=$p0", peer.Id)
                        .Single().Select(value => Convert.ToInt64(value)).SequenceEqual(new long[]
                            { position.Town, position.Area, position.X, position.Y, position.Town, position.Area, position.X, position.Y }),
                    "失败实际退场后Session、真实24、SavedTownPosition和SQL的Position/Return均为资源基地");
                That(counts[peer.Id] == beforeCounts[index] + 1 && ends[peer.Id] == checked((uint)expectedFailureAt
                    .AddSeconds(durations[Math.Min(beforeCounts[index], durations.Length - 1)]).ToUnixTimeSeconds()),
                    "个人战败恰加一次，禁闭截止由失败前计数、独立真实失败时刻及资源末档封顶确定");
            }
            var now = clock.GetUtcNow();
            long stamp = clock.GetTimestamp();
            uint maxEnd = actors.Max(actor => ends[actor.Character]);
            var remaining = DateTimeOffset.FromUnixTimeSeconds(maxEnd) - now;
            if (remaining > TimeSpan.Zero)
            {
                int destination = raid.Fiendwar!.Areas[battle.FiendwarBaseArea].Neighbours.First();
                var source = sessions[0].Selected!.Position;
                var landing = resources.Towns.Entrance(source, new Location(57, checked((byte)destination), 0, 0), new HashSet<int> { 8672 })
                    ?? resources.Towns.Spawn(new Location(57, checked((byte)destination), 0, 0), new HashSet<int> { 8672 })
                    ?? throw new InvalidDataException("Fiendwar base exit has no valid landing");
                string Assets() => fixture.Snapshot() +
                    fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") +
                    fixture.Snapshot("SELECT * FROM character_inventory_slots ORDER BY character_id,list_type,slot_index") +
                    fixture.Snapshot("SELECT * FROM account_wallets ORDER BY account") +
                    fixture.Snapshot("SELECT * FROM account_material_balances ORDER BY account,item_id");
                string assets = Assets();
                var selected = sessions.Select(session => session.Selected).ToArray();
                foreach (int index in Enumerable.Range(0, team.Length).Where(index => ends[team[index].Id] > now.ToUnixTimeSeconds()))
                {
                    That(!battle.CanEnterFiendwarEncounter(actors[index]), "原截止前领域进图仍被个人禁闭拒绝");
                    using var movement = battle.ReserveFiendwarMovement(actors[index], destination);
                    That(movement is null, "原截止前资源基地出口不能预留真实移动");
                    team[index].Send(36, Area(57, checked((byte)destination), landing.X, landing.Y, 57, checked((ushort)battle.FiendwarBaseArea)));
                    var rejected = team.Select(Drain).ToArray();
                    That(rejected.All(frames => !frames.Any(row => row is { Kind: 0, Opcode: 23 or 24 or 27 or 28 or 29 or FiendwarKeyLeaseRequests.Opcode })) &&
                        sessions.Select((session, member) => ReferenceEquals(session.Selected, selected[member])).All(value => value) &&
                        Assets() == assets && battle.View.FiendwarFailureCounts == counts && battle.View.FiendwarRecoveryEnds == ends,
                        "禁闭期真实合法36被拒绝，不发布移动或FWL、不改SQL/revision/完整钱包资产或个人截止");
                }
                That(remaining <= TimeSpan.FromSeconds(durations.Max()), "恢复仅推进本次真实禁闭剩余差值，不超过资源末档");
                int milliseconds = checked((int)(remaining.Ticks / TimeSpan.TicksPerMillisecond));
                That(TimeSpan.FromMilliseconds(milliseconds) == remaining, "真实绝对截止可精确表示为一次毫秒推进");
                clock.AdvanceMillisecondsWithoutCallbacks(milliseconds);
                That(clock.GetUtcNow() == DateTimeOffset.FromUnixTimeSeconds(maxEnd) && clock.GetTimestamp() - stamp == milliseconds,
                    "只推进一次正差到真实Unix截止，不追加固定等待或一秒宽限");
            }
            else
                That(clock.GetTimestamp() == stamp && clock.GetUtcNow() == now, "截止已经过去时零次推进，不伪造禁闭前拒绝");
            That(battle.View.FiendwarFailureCounts == counts && battle.View.FiendwarRecoveryEnds == ends &&
                actors.All(actor => battle.CanEnterFiendwarEncounter(actor)),
                "到期恢复原角色领域入口，历史次数及绝对截止原样保留，后继原MoveTeam/Enter核真实成功");
        }
        void VerifyOutpostGrades(TcpPeer[] team)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            FiendwarFacilityEncounter? originalFacility = null;
            Guid previousRun = Guid.Empty;
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                int grade = Math.Min(3, attempt);
                MoveTeam(team, 19);
                _ = Enter(team, 19);
                var sessions = Sessions(team);
                var instance = sessions[0].PartyDungeon!;
                var actors = sessions.Select(session => session.ReadLukeDisconnectActorHint()!).ToArray();
                var battle = sessions[0].CurrentRaidBattle(actors[0])!;
                var target = sessions[0].CurrentFiendwarPending()!.Target;
                var facility = battle.View.FiendwarFacilities[19];
                originalFacility ??= facility;
                That(target.Grade == grade && target == (originalFacility.Target with { Grade = grade }) &&
                    facility.Boss == originalFacility.Boss && instance.Id != previousRun &&
                    battle.FiendwarScale(instance.Id) is { } scale && scale.Grade == grade &&
                    scale.ScaleHp(900) == (ulong)(300 * (grade + 2)) && scale.ScaleDefense(900) == (ulong)(300 * (grade + 2)) &&
                    scale.ScaleAttack(900) == 900,
                    "真实36/FWL新Run冻结原前哨Boss/代次/serial和一级、二级、三级血防，四人攻击不加Grade");
                if (previousRun != Guid.Empty)
                {
                    foreach (var actor in actors) battle.ReleaseDungeon(actor, previousRun);
                    That(battle.IsFiendwarRunCurrent(instance.Id), "前哨旧Run迟到释放不拆同serial的新Grade正式Run");
                }
                var counts = actors.Select(actor => battle.View.FiendwarFailureCounts.GetValueOrDefault(actor.Character)).ToArray();
                var failedAt = clock.GetUtcNow();
                var facilitiesBefore = battle.View.FiendwarFacilities;
                AntonRaidBattleView expiredOnly;
                lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!)
                    expiredOnly = (AntonRaidBattleView)typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!.Invoke(battle,
                        [battle.View with { FiendwarExpiredRuns = battle.View.FiendwarExpiredRuns.Add(instance.Id) }, battle.View.Fiendwar!])!;
                That(expiredOnly.FiendwarFacilities == facilitiesBefore, "原Installed Run仅Expired而无准确失败事实不升前哨Grade");
                var runs = (System.Collections.IDictionary)typeof(AntonRaidBattle).GetField("dungeonRuns", flags)!.GetValue(battle)!;
                var run = runs[instance.Id]!;
                void Fail()
                {
                    lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!)
                        typeof(AntonRaidBattle).GetMethod("FailFiendwarRunLocked", flags)!.Invoke(battle, [run, failedAt]);
                }
                Fail();
                var failed = battle.View;
                var upgraded = failed.FiendwarFacilities[19];
                That(upgraded == (facility with { Target = target with { Grade = Math.Min(3, grade + 1) } }) &&
                    facilitiesBefore.Where(row => row.Key != 19).All(row => failed.FiendwarFacilities[row.Key] == row.Value) &&
                    failed.Fiendwar!.FailedTargets[19] == new FiendwarFieldEncounter(instance.Id, target) &&
                    failed.Fiendwar.FailedTargetTimes[19] == failedAt && !battle.IsFiendwarRunCurrent(instance.Id) &&
                    (grade == 3 || !battle.IsFiendwarTargetCurrent(target, target.Dungeon, target.MazeOrdinal)) &&
                    actors.All(actor => battle.CanReturnFiendwarDefeat(actor, instance.Id)),
                    "准确Installed原Run失败只升原前哨一次且三级封顶，保留失败旧target/首次时刻并拒绝旧选择");
                Fail();
                That(ReferenceEquals(battle.View, failed), "前哨同一失败Run重试不再升级或续期");
                var service = new PartyDungeonService(new DfoServer.Game.Party.PartyService(repository), repository);
                string Positions() => fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
                int disconnected = -1;
                if (grade == 1)
                {
                    string before = Positions();
                    fixture.Sql($"CREATE TRIGGER fail_outpost_base BEFORE UPDATE OF area ON characters WHEN NEW.id={team[1].Id} AND NEW.area={battle.FiendwarBaseArea} " +
                        $"AND (SELECT area FROM characters WHERE id={team[0].Id})={battle.FiendwarBaseArea} BEGIN SELECT RAISE(ABORT,'outpost base rollback'); END");
                    bool rejected = false;
                    try { service.ReturnFiendwarDefeat(sessions[0], instance); }
                    catch (Microsoft.Data.Sqlite.SqliteException) { rejected = true; }
                    finally { fixture.Sql("DROP TRIGGER fail_outpost_base"); }
                    That(rejected && Positions() == before && battle.View.FiendwarFacilities[19] == upgraded &&
                        sessions.All(session => session.PartyDungeon == instance) &&
                        actors.Select((actor, index) => battle.View.FiendwarFailureCounts.GetValueOrDefault(actor.Character) == counts[index]).All(value => value),
                        "首次前哨失败后基地SQL整批回滚，重试前Grade只升一次、无人提前加禁闭次数");
                    clock.AdvanceMillisecondsWithoutCallbacks(5000);
                    disconnected = peers.FindIndex(peer => ReferenceEquals(peer, team[1]));
                    That(disconnected >= 0, "真实失败回滚后只断开原四人名册中的第二成员");
                    team[1].Dispose();
                    That(SpinWait.SpinUntil(() => fixture.LukeRejoinCandidate(team[1].Id) is { OldOwnerReleased: true },
                        TimeSpan.FromSeconds(10)), "已有准确失败且基地SQL未消费时，真实断线释放原owner并保留重返候选");
                    uint expectedEnd = checked((uint)failedAt.AddSeconds(battle.FiendwarDefinition!.DieImprisonSeconds[
                        Math.Min(counts[1], battle.FiendwarDefinition.DieImprisonSeconds.Length - 1)]).ToUnixTimeSeconds());
                    That(battle.View.FiendwarFailureCounts.GetValueOrDefault(team[1].Id) == counts[1] + 1 &&
                        battle.View.FiendwarRecoveryEnds[team[1].Id] == expectedEnd && battle.View.FiendwarFacilities[19] == upgraded &&
                        actors.Select((actor, member) => member == 1 ||
                            battle.View.FiendwarFailureCounts.GetValueOrDefault(actor.Character) == counts[member]).All(value => value),
                        "普通断线只消费本人已有原Run/旧target/首次FailureAt，不因目标已升Grade而漏罚，不提前消费存活队友");
                    var consumedCounts = battle.View.FiendwarFailureCounts;
                    var consumedEnds = battle.View.FiendwarRecoveryEnds;
                    battle.DetachStart(actors[1], disconnected: true);
                    battle.ReleaseDungeon(actors[1], instance.Id);
                    That(battle.View.FiendwarFailureCounts == consumedCounts && battle.View.FiendwarRecoveryEnds == consumedEnds &&
                        battle.View.FiendwarFacilities[19] == upgraded, "旧owner重复断线与迟到原Run释放不重复消费或续期");
                }
                var returnedNotices = service.ReturnFiendwarDefeat(sessions[0], instance);
                That(returnedNotices.Length == team.Length - (disconnected >= 0 ? 1 : 0),
                    "基地事务只提交仍属原Run的真实成员，断线成员已由准确原失败消费");
                PartyDungeonProjection.PublishAsync(returnedNotices).GetAwaiter().GetResult();
                foreach (var peer in team.Where((_, index) => disconnected < 0 || index != 1)) Drain(peer);
                if (disconnected >= 0)
                {
                    var consumedCounts = battle.View.FiendwarFailureCounts;
                    var consumedEnds = battle.View.FiendwarRecoveryEnds;
                    team[1] = Reconnect(disconnected, advanceToDeadline: false);
                    sessions = Sessions(team);
                    actors = sessions.Select(session => session.ReadLukeDisconnectActorHint()!).ToArray();
                    That(battle.View.FiendwarFailureCounts == consumedCounts && battle.View.FiendwarRecoveryEnds == consumedEnds &&
                        actors.All(actor => actor.IsCurrent && ReferenceEquals(actor.Session.CurrentRaidBattle(actor), battle)),
                        "原角色668重返沿首次截止恢复基地，同团新owner不再消费已完成的原失败");
                }
                That(sessions.All(session => session.Phase == SessionPhase.Town &&
                    session.Selected!.Position.Area == battle.FiendwarBaseArea && session.Selected.Return == session.Selected.Position) &&
                    actors.Select((actor, index) => battle.View.FiendwarFailureCounts[actor.Character] == counts[index] + 1 &&
                        battle.View.FiendwarRecoveryEnds[actor.Character] == (uint)failedAt.AddSeconds(battle.FiendwarDefinition!.DieImprisonSeconds[
                            Math.Min(counts[index], battle.FiendwarDefinition.DieImprisonSeconds.Length - 1)]).ToUnixTimeSeconds()).All(value => value) &&
                    battle.View.FiendwarFacilities[19] == upgraded,
                    "前哨原名册实际基地/Return事务与个人次数一起提交，重试仍用首次失败截止且不重升Grade");
                FinishDefeatRecovery(team, battle, actors, counts, failedAt);
                previousRun = instance.Id;
            }
        }
        void InjectArea20Coexistence(AntonRaidBattle targetBattle)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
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

        void MoveTeam(TcpPeer[] team, int target, int? from = null)
        {
            int origin = team[0].SavedTownPosition().Area;
            That(team.All(peer => peer.SavedTownPosition().Area == origin), "出发同区成员沿真实原生确认共同移动");
            var queue = new Queue<int>(); queue.Enqueue(origin);
            var previous = new Dictionary<int, int> { [origin] = -1 };
            while (queue.TryDequeue(out int current) && !previous.ContainsKey(target))
                foreach (int next in raid.Fiendwar!.Areas[current].Neighbours.Where(next => next == target ||
                    next is not (30 or 31) && !fieldEnemies.Contains(next) && !fieldMonsters.Contains(next)))
                    if (previous.TryAdd(next, current)) queue.Enqueue(next);
            if (!previous.ContainsKey(target))
            {
                queue = new Queue<int>(); queue.Enqueue(origin);
                previous = new Dictionary<int, int> { [origin] = -1 };
                while (queue.TryDequeue(out int current) && !previous.ContainsKey(target))
                    foreach (int next in raid.Fiendwar!.Areas[current].Neighbours.Where(next => next == target || next is not (30 or 31)))
                        if (previous.TryAdd(next, current)) queue.Enqueue(next);
            }
            That(previous.ContainsKey(target), "当前真实兵线存在可清理路线，空路封闭时沿真实遭遇继续");
            var path = new List<int>();
            for (int step = target; step != origin; step = previous[step]) path.Add(step);
            path.Reverse();
            foreach (int next in path)
            {
                CompletePriorCommands();
                var destination = new Location(57, checked((byte)next), 0, 0);
                // 黑白入口为单向门，目标图只声明一处回门；其它兵营入口使用真实可站落点。
                var arrival = resources.Towns.Entrance(new(57, checked((byte)origin), 0, 0), destination, new HashSet<int> { 8672 })
                    ?? resources.Towns.Spawn(destination, new HashSet<int> { 8672 })
                    ?? throw new InvalidDataException("Fiendwar destination has no valid landing");
                var moved = team.Select(_ => new List<WirePacket>()).ToArray();
                // 空区仍各自移动；遭遇的一次确认会同时移动出发地成员，不再让假客户端逐人挤进已开战区域。
                foreach (var member in team)
                {
                    if (moved.Any(rows => rows.Any(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode }))) break;
                    if (member.SavedTownPosition().Area == next) continue;
                    // 量子确认缺少反向门时原生写0,0，不能预补Spawn坐标掩盖正式旅行解析缺口。
                    member.Send(36, Area(57, checked((byte)next), next is 30 or 31 ? (ushort)0 : arrival.X,
                        next is 30 or 31 ? (ushort)0 : arrival.Y, 57, checked((ushort)origin)));
                    for (int index = 0; index < team.Length; index++) moved[index].AddRange(Drain(team[index]));
                }
                if (moved.Any(rows => rows.Any(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode })))
                {
                    That(team.All(peer => peer.SavedTownPosition().Area == origin),
                        "遇敌36整队仅展示目标，真实安全位置直到clear仍保留source");
                    AntonTcpProbe.CompleteFiendwarEntry(team, moved, Drain);
                    for (int index = 0; index < team.Length; index++) nativeEntries[team[index].Id] = moved[index];
                    if (next != target)
                    {
                        Clear(team, next, Enter(team, next));
                        if (battlePassProbeChecked) return;
                        var clearedBattle = Sessions(team)[0].CurrentRaidBattle(Sessions(team)[0].ReadLukeDisconnectActorHint()!)!;
                        var beforeReturn = clearedBattle.View;
                        foreach (var member in team) { member.Send(42); Drain(member); }
                        That(clearedBattle.View.FiendwarFailureCounts == beforeReturn.FiendwarFailureCounts &&
                            clearedBattle.View.FiendwarRecoveryEnds == beforeReturn.FiendwarRecoveryEnds,
                            "沿途真正Clear后的42退出不增加个人次数或重置禁闭截止");
                    }
                }
                else That(team.All(peer => peer.SavedTownPosition().Area == next), "空区域36即时提交并保存各成员位置");
                origin = next;
                foreach (var member in team) locations[member.Id] = next;
            }
            // 八人时另一线路仍持续接收全团战况，不能把数百个合法广播积到最后才读。
            foreach (var other in peers.Where(other => !team.Contains(other))) Drain(other);
        }
        GameSession[] Sessions(TcpPeer[] team)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var host = typeof(TcpTestFixture).GetField("runtimeHost", flags)!.GetValue(fixture)!;
            var protocol = host.GetType().GetFields(flags).Select(field => field.GetValue(host)).OfType<DfoServer.Network.Protocol.GameProtocolHandler>().Single();
            var directory = typeof(DfoServer.Network.Protocol.GameProtocolHandler).GetFields(flags).Select(field => field.GetValue(protocol))
                .OfType<OnlineSessionDirectory>().Single();
            return team.Select(peer => directory.Find("fiend" + count + "x" + peers.IndexOf(peer))!).ToArray();
        }
        List<WirePacket>[] Enter(TcpPeer[] team, int area, bool direct = false, bool takeover = false)
        {
            foreach (var peer in team) returned.Remove(peer.Id);
            int dungeon = raid.Fiendwar!.Areas[area].DungeonId;
            if (!takeover && !team.All(peer => nativeEntries.TryGetValue(peer.Id, out var frames) &&
                    frames.Any(row => row is { Kind: 0, Opcode: 28 } && U32(row.Body) == (uint)dungeon)) &&
                team.Any(peer => peer.SavedTownPosition().Area != area)) MoveTeam(team, area);
            bool natural = !takeover && team.All(peer => nativeEntries.TryGetValue(peer.Id, out var rows) &&
                rows.Any(row => row is { Kind: 0, Opcode: 28 } && U32(row.Body) == (uint)dungeon));
            List<WirePacket>[] rows;
            if (takeover)
                rows = team.Select(peer => AntonTcpProbe.TakeFiendwarEntry(peer, dungeon)).ToArray();
            else if (natural)
            {
                rows = team.Select(peer => { var frames = nativeEntries[peer.Id]; nativeEntries.Remove(peer.Id); return frames; }).ToArray();
            }
            else
            {
                That(!direct, "首次普通团队入口必须来自真实36确认，不能补发选图代替");
                // 原地撤退重进继续覆盖已有15/16兼容，不冒充原生首次遇敌请求。
                team[0].Send(15, BitConverter.GetBytes(dungeon));
                byte[] request = (byte[])AntonTcpProbe.LiveSelect210.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(request, dungeon); team[0].Send(16, request);
                rows = team.Select(Drain).ToArray();
                AntonTcpProbe.CompleteFiendwarEntry(team, rows, Drain);
                That(rows[0].Any(row => row is { Kind: 1, Opcode: 15, Body: [1] }), "原地撤退重进兼容既有连续15/16");
            }
            var map = rows[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body;
            var frozenScale = Sessions(team)[0].ReplayAntonLoading(dungeon)!.Entry.FiendwarScale!;
            foreach (var frames in rows)
            {
                That(frames.Count(row => row is { Kind: 0, Opcode: 27 }) == 1 &&
                    frames.FindIndex(row => row is { Kind: 0, Opcode: 27 }) < frames.FindIndex(row => row is { Kind: 0, Opcode: 28 }),
                    "团队完成握手后只建立一次原生选图场景，再完整加载");
                Bytes(frames.Single(row => row is { Kind: 0, Opcode: 29 }).Body, map, "同遭遇共用真实地图、种子和怪物键");
                int scaledCount = Math.Min(4, area is 30 or 31 ? count : team.Length);
                bool attackScaled = scaledCount < 4;
                var combat = frames.Single(row => row is { Kind: 0, Opcode: 32752 }).Body;
                int expectedLength = attackScaled ? 80 : frozenScale.Grade > 1 ? 72 : 56;
                uint expectedMagic = attackScaled ? 0x3349414Du : frozenScale.Grade > 1 ? 0x3249414Du : 0x3149414Du;
                That(frames.FindIndex(row => row is { Kind: 0, Opcode: 32752 }) <
                    frames.FindIndex(row => row is { Kind: 0, Opcode: 29 }) && combat.Length == expectedLength &&
                    U32(combat) == expectedMagic && U32(combat, 4) != 0 && U32(combat, 8) == (uint)dungeon &&
                    U32(combat, 12) == U32(map, 14) && U32(combat, 16) == U32(map, 3) &&
                    combat[20] == map[0] && combat[21] == map[1] && combat[22] == 0 && combat[23] == 0,
                    "真实遭遇按实际属性选择精确MAI1/2/3，在原生建图前发送完整房间身份及非零serial");
                if (attackScaled || frozenScale.Grade > 1)
                {
                    That(U32(combat, 56) == 2 && BinaryPrimitives.ReadSingleLittleEndian(combat.AsSpan(60)) == frozenScale.HpMultiplier &&
                        U32(combat, 64) == (frozenScale.Grade > 1 ? 2u : 0u) &&
                        BinaryPrimitives.ReadSingleLittleEndian(combat.AsSpan(68)) == (frozenScale.Grade > 1 ? frozenScale.GradeMultiplier : 0) &&
                        (!attackScaled || U32(combat, 72) == 2 &&
                            BinaryPrimitives.ReadSingleLittleEndian(combat.AsSpan(76)) == frozenScale.AttackPercent / 100f),
                        "真实MAI按原EntryScale冻结HP及双防Grade倍率，攻击仅沿人数倍率；四人MAI2不携带攻击覆盖字段");
                }
                else
                    That(combat.Skip(24).All(value => value == 0), "满倍率团队只发送中性房间身份，不修改原生属性");
            }
            foreach (var (peer, index) in team.Select((peer, index) => (peer, index)))
                counterRooms[peer.Id] = rows[index].Single(row => row is { Kind: 0, Opcode: 32752 }).Body;
            Load(team); return rows;
        }
        void CheckUser(TcpPeer requester, TcpPeer target, byte server, uint key, ushort captain, byte members)
        {
            requester.Send(891, [server, (byte)target.Id, (byte)(target.Id >> 8), 39]);
            var body = Drain(requester).Single(row => row is { Kind: 1, Opcode: 891 }).Body;
            Bytes(body, Build(writer => { writer.Write((byte)1); writer.Write(key); writer.Write(captain);
                writer.Write(members); writer.Write(new byte[3]); }), "自然申请前891回报真实团key/团长/人数，随后仍由10/11实际加入");
        }
        void Load(TcpPeer[] team)
        {
            foreach (var peer in team) peer.Send(37, new byte[8]);
            foreach (var peer in team)
            {
                bool ready = false;
                for (int budget = 0; budget < 256 && !ready; budget++)
                {
                    var frame = peer.Read(); Observe(peer, frame);
                    ready = frame is { Kind: 1, Opcode: 37, Body: [1] };
                }
                That(ready, "正式四人加载屏障全部释放");
                Drain(peer);
            }
        }
        List<WirePacket>[] Clear(TcpPeer[] team, int area, List<WirePacket>[] rows, bool terminal = true)
        {
            int dungeon = raid.Fiendwar!.Areas[area].DungeonId;
            var sessions = Sessions(team);
            var originalRuns = sessions.Select(session => session.PartyDungeon).ToArray();
            var sourcePending = sessions.Select(session => session.CurrentFiendwarPending()).ToArray();
            var sourceFormal = sessions.Select(FormalRun).ToArray();
            var sourcePositions = team.Select(peer => peer.SavedTownPosition()).ToArray();
            var beforeClearFrames = team.Select(peer => clearFrames.GetValueOrDefault(peer.Id)).ToArray();
            var originalActors = sessions.Select(session => session.ReadLukeDisconnectActorHint()!).ToArray();
            var originalBattles = originalActors.Select(actor => actor.Session.CurrentRaidBattle(actor)).ToArray();
            bool counterContextRebound = false;
            bool followTakeover = false;
            bool handedOff = false;
            var capturedTransfers = new AntonRaidBattle.FiendwarTakeover?[team.Length];
            do
            {
                followTakeover = false;
                var info = rows[0].Single(row => row is { Kind: 0, Opcode: 28 }).Body;
                var map = rows[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body;
                var path = AntonTcpProbe.Route(raid.EntryCatalog!, dungeon, info[7], map[0], map[1], info[8], info[9]);
                for (int index = 0; index < path.Length; index++)
                {
                    if (index != 0)
                    {
                        var move = new byte[100]; move[0] = checked((byte)path[index].X); move[1] = checked((byte)path[index].Y);
                        team[0].Send(45, move); rows = team.Select(Drain).ToArray();
                        map = rows[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body; Load(team);
                        foreach (var (peer, ordinal) in team.Select((peer, ordinal) => (peer, ordinal)))
                            counterRooms[peer.Id] = rows[ordinal].Single(row => row is { Kind: 0, Opcode: 32752 }).Body;
                    }
                    if (!terminal && index + 1 == path.Length) break;
                    ClearMap(team, map, index + 1 == path.Length, () =>
                    {
                        var resumed = Sessions(team);
                        That(!counterContextRebound && resumed.Select((session, member) =>
                            !ReferenceEquals(session, sessions[member]) && !originalActors[member].IsCurrent &&
                            session.ReadLukeDisconnectActorHint() is { IsCurrent: true } actor && actor.Character == originalActors[member].Character &&
                            ReferenceEquals(session.CurrentRaidBattle(actor), originalBattles[member]) &&
                            session.PartyDungeon is { } fresh && fresh != originalRuns[member] && session.Phase == SessionPhase.Dungeon &&
                            session.CurrentFormalDungeonScene()?.Snapshot.Identity.InstanceId == fresh.Id).All(value => value),
                            "仅在真实新入场及终房MAI/对象键已证且尚未终杀时，按同角色同Battle和新current owner重绑一次成功上下文");
                        sessions = resumed;
                        originalRuns = sessions.Select(session => session.PartyDungeon).ToArray();
                        sourcePending = sessions.Select(session => session.CurrentFiendwarPending()).ToArray();
                        sourceFormal = sessions.Select(FormalRun).ToArray();
                        sourcePositions = team.Select(peer => peer.SavedTownPosition()).ToArray();
                        beforeClearFrames = team.Select(peer => clearFrames.GetValueOrDefault(peer.Id)).ToArray();
                        counterContextRebound = true;
                    });
                    if (battlePassProbeChecked) return rows;
                }
                if (terminal && area is not (30 or 31) && !handedOff && IsBoundNeutralHandoff())
                {
                    AssertNeutralSegment();
                    rows = FinishEnemySegment();
                    handedOff = true;
                    followTakeover = true;
                }
            }
            while (followTakeover);
            if (terminal && area is not (30 or 31))
                for (int index = 0; index < team.Length; index++)
                {
                    var session = sessions[index];
                    var actor = session.ReadLukeDisconnectActorHint();
                    var battle = actor is null ? null : session.CurrentRaidBattle(actor);
                    var receipt = session.RaidDungeonResultFocus();
                    var original = originalRuns[index];
                    var phase = session.Phase;
                    // 诊断只附既有条件的当前状态。具体失败条件尚未证明，不放宽原断言。
                    static string Flag(bool value) => value ? "true" : "false";
                    bool sameRun = original is { } keptRun && ReferenceEquals(session.PartyDungeon, keptRun);
                    bool receiptEmpty = receipt is null;
                    bool receiptInstance = receipt is { } instanceReceipt && original is { } instanceRun &&
                        instanceReceipt.Snapshot.Identity.InstanceId == instanceRun.Id;
                    bool receiptDungeon = receipt is { } dungeonReceipt && dungeonReceipt.Entry.DungeonId == dungeon;
                    bool hasActor = actor is not null;
                    bool hasBattle = battle is not null;
                    bool contributed = actor is { } contributionActor && battle is { } contributionBattle &&
                        original is { } contributionRun &&
                        contributionBattle.HasDungeonContribution(contributionActor, contributionRun.Id);
                    bool expired = battle is { } expiredBattle && original is { } expiredRun &&
                        expiredBattle.View.FiendwarExpiredRuns.Contains(expiredRun.Id);
                    var captured = capturedTransfers[index];
                    var liveTakeover = session.CurrentFiendwarPending()?.Takeover;
                    bool liveSourceMatch = liveTakeover is not null && sourcePending[index] is not null &&
                        ReferenceEquals(liveTakeover.Source, sourcePending[index]);
                    That(sameRun && phase == SessionPhase.Settlement && !receiptEmpty && receiptInstance &&
                        receiptDungeon && hasActor && hasBattle && contributed && !expired,
                        "普通目标真实Clear后原Run、ClearFact与贡献保留结算场景，不被自身成功候选标为Expired；" +
                        $"原Run引用相等={Flag(sameRun)} Phase={phase} receipt空={Flag(receiptEmpty)} " +
                        $"instance匹配={(receiptEmpty || original is null ? "未判定" : Flag(receiptInstance))} " +
                        $"dungeon匹配={(receiptEmpty ? "未判定" : Flag(receiptDungeon))} " +
                        $"actor有={Flag(hasActor)} battle有={Flag(hasBattle)} " +
                        $"HasDungeonContribution={(hasActor && hasBattle && original is not null ? Flag(contributed) : "未判定")} " +
                        $"Expired={(hasBattle && original is not null ? Flag(expired) : "未判定")} " +
                        $"sourceSuperseded={Flag(sourcePending[index]?.Superseded == true)} " +
                        $"captured={(captured is null ? "none" : captured.Stage.ToString())} capturedCurrent={Flag(captured?.Current == true)} " +
                        $"liveSourceMatch={Flag(liveSourceMatch)} liveStage={(liveTakeover is null ? "none" : liveTakeover.Stage.ToString())}");
                    var seen = clearFrames.GetValueOrDefault(team[index].Id);
                    That(seen.Clear == beforeClearFrames[index].Clear + 1 && seen.Town == beforeClearFrames[index].Town,
                        "普通目标成功只发一次31，原生报告及合法退出之前不自动发送24回城");
                }
            return rows;

            bool IsBoundNeutralHandoff()
            {
                for (int budget = 0; budget < 8; budget++)
                {
                    if (MembersBound())
                    {
                        for (int index = 0; index < team.Length; index++) capturedTransfers[index] = BoundTransfer(index);
                        return capturedTransfers.All(transfer => ReferenceEquals(transfer, capturedTransfers[0]));
                    }
                    bool switching = false;
                    for (int index = 0; index < team.Length && !switching; index++)
                    {
                        var origin = sourcePending[index];
                        var live = Sessions(team)[index].CurrentFiendwarPending();
                        switching = origin is { Superseded: true } || (live is not null && !ReferenceEquals(live, origin));
                    }
                    if (!switching || budget == 7) return false;
                    foreach (var peer in team) Drain(peer);
                }
                return false;
            }

            AntonRaidBattle.FiendwarTakeover? BoundTransfer(int index)
            {
                var origin = sourcePending[index];
                var run = originalRuns[index];
                if (origin is null || run is null) return null;
                var live = Sessions(team)[index].CurrentFiendwarPending()?.Takeover;
                var transfer = live is not null && ReferenceEquals(live.Source, origin) ? live : capturedTransfers[index];
                if (transfer is not { Restart: false, Current: true } || transfer.SourceRun != run.Id ||
                    !ReferenceEquals(transfer.Source, origin) || transfer.Target.Area != area || transfer.Target.Dungeon != dungeon ||
                    transfer.Stage is not (AntonRaidBattle.FiendwarTakeoverStage.Intent
                        or AntonRaidBattle.FiendwarTakeoverStage.Retired
                        or AntonRaidBattle.FiendwarTakeoverStage.Preparing
                        or AntonRaidBattle.FiendwarTakeoverStage.Installed)) return null;
                return transfer;
            }

            bool MembersBound()
            {
                Guid? installedRun = null;
                for (int index = 0; index < team.Length; index++)
                {
                    var pending = sourcePending[index];
                    var run = originalRuns[index];
                    var battle = originalBattles[index];
                    var transfer = BoundTransfer(index);
                    var session = Sessions(team)[index];
                    var actor = session.ReadLukeDisconnectActorHint();
                    bool preparing = transfer is not null && transfer.Stage is not AntonRaidBattle.FiendwarTakeoverStage.Installed &&
                        ReferenceEquals(session.PartyDungeon, run);
                    bool installed = transfer is { Stage: AntonRaidBattle.FiendwarTakeoverStage.Installed } &&
                        session.PartyDungeon is { } fresh && fresh.Id != run!.Id;
                    if (installed)
                    {
                        if (installedRun is null) installedRun = session.PartyDungeon!.Id;
                        else if (session.PartyDungeon!.Id != installedRun) return false;
                    }
                    if (pending is null || run is null || battle is null || actor is not { IsCurrent: true } ||
                        actor.Character != originalActors[index].Character || !ReferenceEquals(session.CurrentRaidBattle(actor), battle) ||
                        !(preparing || installed)) return false;
                }
                return true;
            }

            void AssertNeutralSegment()
            {
                for (int index = 0; index < team.Length; index++)
                {
                    var run = originalRuns[index]!;
                    var pending = sourcePending[index]!;
                    var transfer = capturedTransfers[index]!;
                    var fact = sourceFormal[index]?.ClearFact;
                    var session = Sessions(team)[index];
                    var actor = session.ReadLukeDisconnectActorHint();
                    That(fact is not null && fact.Identity.InstanceId == run.Id,
                        "中立首段终杀已在源Run留下ClearFact，实例与捕获的源Run相同");
                    That(actor is { IsCurrent: true } && actor.Character == originalActors[index].Character &&
                        ReferenceEquals(session.CurrentRaidBattle(actor), originalBattles[index]),
                        "中立交接后原actor仍为current，且仍是捕获时的同一Battle");
                    That(team[index].SavedTownPosition() == sourcePositions[index],
                        "中立首段不提交源安全位置");
                    That(actor is { IsCurrent: true } current && originalBattles[index]!.HasDungeonContribution(current, run.Id) == false,
                        "中立首段源Run不授予副本贡献");
                    That(!transfer.Restart && transfer.Current && transfer.SourceRun == run.Id && ReferenceEquals(transfer.Source, pending) &&
                        transfer.Target.Area == area && transfer.Target.Dungeon == dungeon &&
                        transfer.Stage is AntonRaidBattle.FiendwarTakeoverStage.Intent
                            or AntonRaidBattle.FiendwarTakeoverStage.Retired
                            or AntonRaidBattle.FiendwarTakeoverStage.Preparing
                            or AntonRaidBattle.FiendwarTakeoverStage.Installed,
                        "交接凭证绑定Clear开始时的pending、源Run与当前区域目标；" +
                        $"Stage={transfer.Stage} Current={transfer.Current} Restart={transfer.Restart}");
                }
            }

            List<WirePacket>[] FinishEnemySegment()
            {
                var sourceIds = originalRuns.Select(run => run!.Id).ToArray();
                // 命令屏障不等待异步退场发送泵；按时间持续消费真实Cancel/Offer/Ready，不能用快速轮数判交接失败。
                for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(5) && !Installed();)
                {
                    foreach (var peer in team) Drain(peer);
                    if (!Installed()) Thread.Sleep(1);
                }
                That(Installed(), "有界Drain完成真实Cancel/Offer/Ready后，全员新Run已安装且Takeover为Installed；不补发36/15/42；" +
                    string.Join(" ", Enumerable.Range(0, team.Length).Select(index =>
                    {
                        var held = capturedTransfers[index];
                        var party = Sessions(team)[index].PartyDungeon;
                        return $"m{index}:stage={(held is null ? "none" : held.Stage.ToString())} current={held?.Current == true} " +
                            $"run={(party is null ? "none" : party.Id == sourceIds[index] ? "source" : "fresh")}";
                    })));
                // Installed可先于ready处理的场景发送结束。同连接再走一轮1278屏障，收完实际27/28/MAI/29后再取TakeFiendwarEntry缓存。
                foreach (var peer in team) Drain(peer);
                var entered = Enter(team, area, takeover: true);
                sessions = Sessions(team);
                That(Enumerable.Range(0, team.Length).All(index =>
                {
                    var session = sessions[index];
                    var actor = session.ReadLukeDisconnectActorHint();
                    var transfer = Track(index);
                    return session.PartyDungeon is { } fresh && fresh.Id != sourceIds[index] &&
                        fresh.Id == sessions[0].PartyDungeon!.Id &&
                        actor is { IsCurrent: true } && actor.Character == originalActors[index].Character &&
                        ReferenceEquals(session.CurrentRaidBattle(actor), originalBattles[index]) &&
                        transfer is { Restart: false, Current: true, Stage: AntonRaidBattle.FiendwarTakeoverStage.Installed } &&
                        transfer.SourceRun == sourceIds[index] && ReferenceEquals(transfer.Source, sourcePending[index]);
                }), "第二段使用已安装的新Run，actor与Battle不变，Takeover仍指向原pending和源Run");
                originalRuns = sessions.Select(session => session.PartyDungeon).ToArray();
                beforeClearFrames = team.Select(peer => clearFrames.GetValueOrDefault(peer.Id)).ToArray();
                neutralHandoffs++;
                return entered;

                bool Installed()
                {
                    var now = Sessions(team);
                    Guid? freshId = null;
                    return Enumerable.Range(0, team.Length).All(index =>
                    {
                        var transfer = Track(index);
                        if (now[index].PartyDungeon is not { } fresh || fresh.Id == sourceIds[index] ||
                            transfer is not { Restart: false, Current: true, Stage: AntonRaidBattle.FiendwarTakeoverStage.Installed } ||
                            transfer.SourceRun != sourceIds[index] || !ReferenceEquals(transfer.Source, sourcePending[index])) return false;
                        if (freshId is null) freshId = fresh.Id;
                        return fresh.Id == freshId;
                    });
                }

                AntonRaidBattle.FiendwarTakeover? Track(int index)
                {
                    var origin = sourcePending[index];
                    var held = capturedTransfers[index];
                    if (held is not null && ReferenceEquals(held.Source, origin)) return held;
                    var live = Sessions(team)[index].CurrentFiendwarPending()?.Takeover;
                    return live is not null && ReferenceEquals(live.Source, origin) ? live : null;
                }
            }

            static SinglePlayerDungeonRun? FormalRun(GameSession session)
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var dungeon = typeof(GameSession).GetProperty("formalDungeon", flags)!.GetValue(session);
                return dungeon is null ? null : (SinglePlayerDungeonRun)dungeon.GetType().GetProperty("Run")!.GetValue(dungeon)!;
            }
        }
        void ClearMap(TcpPeer[] team, byte[] map, bool bossRoom, Action? afterCounterRecovery = null)
        {
            bool probeRollback = count == 1 && bossRoom && !counterRollbackChecked;
            var counterSession = probeRollback ? Sessions(team)[0] : null;
            var counterActor = counterSession?.ReadLukeDisconnectActorHint();
            var counterBattle = counterActor is null ? null : counterSession!.CurrentRaidBattle(counterActor);
            var counterBefore = counterBattle?.View;
            var counterAt = clock.GetUtcNow();
            long counterStamp = clock.GetTimestamp();
            map = VerifyCounterReports(fixture, team, map, counterRooms, previousCounters,
                probeRollback ? failed =>
                {
                    counterRollbackChecked = true;
                    int area = locations[failed.Id];
                    int index = peers.FindIndex(peer => ReferenceEquals(peer, failed));
                    That(index >= 0, "晚SQL失败只重连原成员，不新建角色或攻坚队");
                    team[0] = Reconnect(index, advanceToDeadline: false);
                    That(counterBefore is not null && !counterActor!.IsCurrent &&
                        counterBattle!.View.FiendwarFailureCounts == counterBefore.FiendwarFailureCounts &&
                        counterBattle.View.FiendwarRecoveryEnds == counterBefore.FiendwarRecoveryEnds &&
                        counterBattle.View.FiendwarFacilities == counterBefore.FiendwarFacilities &&
                        counterBattle.View.Fiendwar!.FailedTargets == counterBefore.Fiendwar!.FailedTargets &&
                        counterBattle.View.Fiendwar.FailedTargetTimes == counterBefore.Fiendwar.FailedTargetTimes &&
                        clock.GetUtcNow() == counterAt && clock.GetTimestamp() == counterStamp,
                        "Counter普通SQL断线及668不新造失败/Grade/次数/截止，恢复不推进手动时钟掩盖禁闭");
                    var resumed = Clear(team, area, Enter(team, area), terminal: false);
                    var freshMap = resumed[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body;
                    That(counterRooms[team[0].Id] is { Length: 56 or 80 } &&
                        Enumerable.Range(0, freshMap[18]).Any(actor => U32(freshMap, 19 + actor * 22 + 8) is 107013148 or 107013178),
                        "重连按原区域重新进图并自然走到含真实Counter来源的终房，取得新MAI和对象键再继续击杀");
                    afterCounterRecovery?.Invoke();
                    return freshMap;
                } : null);
            if (VerifyDynamicSpawns(fixture, team, map, counterRooms)) dynamicSpawnRooms++;
            int actorCount = map[18];
            That(map.Length >= 19 + actorCount * 22, "真实演员表完整");
            bool killed = false;
            foreach (int index in Enumerable.Range(0, actorCount).OrderBy(index => map[19 + index * 22 + 13] == 3))
            {
                int offset = 19 + index * 22;
                if (map[offset + 21] == 1 || map[offset + 13] == 9) continue;
                if (battlePassProbe is not null && battlePassCase != 0 && !battlePassProbeChecked)
                {
                    VerifyBattlePassTeamBoundary(team, map, offset);
                    battlePassProbeChecked = true;
                    return;
                }
                team[0].Send(39, FormalDungeonTcpTests.Death(U16(map, offset + 6), team[0].Id, map[offset + 12]));
                // 统一经本测试的收包入口观察战场符号，避免公共清图探针先消费1530。
                That(Drain(team[0]).Any(row => row is { Kind: 0, Opcode: 38 }), "正式实例接受实际怪物死亡");
                foreach (var peer in team.Skip(1)) Drain(peer);
                VerifyDeadCounterBody(fixture, team, U32(map, offset + 8), U16(map, offset + 6), previousCounters);
                if (!titleReplayChecked)
                {
                    titleReplayChecked = true;
                    foreach (var peer in team)
                        That(fixture.Query("SELECT total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7007", peer.Id) is [[1L, 1L]] &&
                            fixture.Query("SELECT remaining1 FROM character_title_progress WHERE character_id=$p0 AND quest_id=7007", peer.Id) is [[99L]],
                            "一人和多人团队的首次真实击杀均提交事实并发布进度");
                    team[0].Send(39, FormalDungeonTcpTests.Death(U16(map, offset + 6), team[0].Id, map[offset + 12]));
                    foreach (var peer in team) Drain(peer);
                    That(team.All(peer => fixture.Query("SELECT total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7007", peer.Id) is [[1L, 1L]]),
                        "同一原死亡重放不重复累计称号事实或进度");
                    if (battlePassProbe is not null)
                    {
                        bool allBattlePassDeaths = true;
                        foreach (var (peer, member) in team.Select((peer, member) => (peer, member)))
                        {
                            string account = "fiend" + count + "x" + member;
                            var growth = fixture.Query("SELECT event_id,instance_id,quest_id,task_attempt,epoch,map_id,monster_key,combat_sequence,generation,amount,monster_id FROM character_dungeon_growth_receipts WHERE character_id=$p0", peer.Id);
                            long sources = Convert.ToInt64(fixture.Query("SELECT count(*) FROM account_battle_pass_source_events WHERE account=$p0 AND source_kind LIKE '%monster_death'", account)[0][0]);
                            long progress = Convert.ToInt64(fixture.Query("SELECT coalesce(sum(current_count),0) FROM account_battle_pass_mission_progress WHERE account=$p0 AND category=0 AND mission_id=1", account)[0][0]);
                            Console.WriteLine($"TEAM_DEATH_OBS member={member} character={peer.Id} growth={growth.Length} title=1 sources={sources} daily1={progress} identity={System.Text.Json.JsonSerializer.Serialize(growth)}");
                            That(growth.Length == 1 && Convert.ToInt64(growth[0][9]) == 0,
                                "团队原首次死亡和39重放每名实际参与者只提交一次真实Growth收据，满级经验零");
                            allBattlePassDeaths &= sources == 1 && progress == 1;
                        }
                        That(allBattlePassDeaths, "团队漩涡原首次死亡和39重放为每名实际参与者只记一次战令来源与每日击杀1");
                        battlePassProbeChecked = true;
                        return;
                    }
                }
                killed = true;
            }
            That(!bossRoom || killed, "终房存在实际可击杀对象");
            foreach (var other in peers.Where(other => !team.Contains(other))) Drain(other);
        }
    }
}
