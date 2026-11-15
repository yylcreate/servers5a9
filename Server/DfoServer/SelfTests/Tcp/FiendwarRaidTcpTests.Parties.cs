using System.Buffers.Binary;
using System.Diagnostics;
using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Events;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Game.Raids;
using DfoServer.Network.Protocol;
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
            foreach (var peer in first) { peer.Send(42); Drain(peer); }
            // 取消罚站后立即原地重进；先前死亡与用币不能污染新Run。
            entry = Enter(first, 15);
            // 四人场保留雷达，走真实终局正例；其余人数继续覆盖拆过设施的负例。
            if (count != 4) Clear(first, 15, entry);
            if (count is 1 or 8)
                ReturnFromClearedMenu(first, count == 1 ? (byte)0 : (byte)1);
            else
                foreach (var peer in first) { peer.Send(42); Drain(peer); }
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
                clock.Advance(raid.Fiendwar!.Areas[17].LimitSeconds * 2);
                foreach (var peer in timed)
                {
                    // 时钟回调异步取得原命令门禁，等待真实退场包；不由测试代替发送42。
                    bool exitSeen = false;
                    for (int budget = 0; budget < 256 && !exitSeen; budget++)
                    {
                        var frame = peer.Read();
                        exitSeen = frame is { Kind: 0, Opcode: 24, Body.Length: >= 4 } && frame.Body[0] == 57 && frame.Body[1] == 17;
                    }
                    That(exitSeen, "局部超时自动返回原战场区域，不要求客户端主动撤退"); Drain(peer);
                }
                Enter(timed, 17);
            }
            foreach (var peer in timed) { peer.Send(42); Drain(peer); }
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
                foreach (var peer in first) { peer.Send(42); Drain(peer); }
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
            var blackRoom = Clear(first, firstWorld, Enter(first, firstWorld), terminal: false);
            if (count == 8)
            {
                uint elementBeforeDeath = symbols[(first[0].Id, 92)];
                ClearMap(first, blackRoom[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body, true);
                WaitReturn(first);
                That(first.All(peer => locations[peer.Id] == firstWorld), "机制未完成的提前击杀保留原桥，不冒充跨侧完成");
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
            ClearMap(white, bossMap, true);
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
            foreach (var peer in peers)
            {
                // 已返场的另一分队沿原生417消费持久事实；客户端任意Delta不能多记或补造。
                peer.Send(417, Build(writer => { writer.Write(7004); writer.Write(ushort.MaxValue);
                    writer.Write(ushort.MaxValue); writer.Write(ushort.MaxValue); }));
                Drain(peer);
            }
            That(peers.All(peer => fixture.Query("SELECT total,applied FROM character_fiendwar_title_facts WHERE character_id=$p0 AND quest_id=7004", peer.Id)
                    is var safetyFacts && (count == 1 ? safetyFacts.Length == 0 : safetyFacts is [[1L, 1L]])),
                "真实安全通关只记一次，单人长断线曾到基地前线不记；417最大自报不补造或放大事实");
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
                peer.Send(660, [1, 3]);
                That(!Drain(peer).Any(row => row is { Kind: 1, Opcode: 660, Body: [1] }) && beforeSkip ==
                    fixture.Snapshot("SELECT * FROM character_raid_reward_receipts WHERE character_id=$p0 ORDER BY kind", peer.Id),
                    "659零值不解除演出屏障，提前660不提交资产");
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
                peer.Send(659, [1]);
                That(Drain(peer).Any(row => row is { Kind: 1, Opcode: 659, Body: [1] }),
                    "每个真实Present成员沿659一确认演出结束");
                That(movieCards.Contains(peer.Id) && movieChoices.Contains((peer.Id, 1)) && movieChoices.Contains((peer.Id, 0)),
                    "本人真实电影结束立即收到两类牌面，不等待其余成员或20秒备用期限");
                if (count == 4 && peer == peers[0])
                    That(peers.Skip(1).All(other => !movieCards.Contains(other.Id)),
                        "首名成员开牌不会冒充其他三名成员的电影确认");
            }
            foreach (var peer in peers) Drain(peer);
            That(peers.All(peer => movieCards.Contains(peer.Id) && movieChoices.Contains((peer.Id, 1)) && movieChoices.Contains((peer.Id, 0))),
                "全员真实电影确认后1523四和两种600空选择表到达原角色");
            foreach (var peer in peers)
                foreach (byte kind in new byte[] { 1, 0 })
                {
                    peer.Send(660, [kind, 3]);
                    var claimed = Drain(peer);
                    int ack = claimed.FindIndex(row => row is { Kind: 1, Opcode: 660, Body: [1] });
                    var display = claimed.SingleOrDefault(row => row is { Kind: 0, Opcode: 600 });
                    That(ack >= 0 && display is not null && claimed.IndexOf(display) < ack &&
                        display.Body[0] == kind && display.Body[1] == 1 && U16(display.Body, 2) == peer.Id &&
                        display.Body[4] == 3 && display.Body[5] > 0 && display.Body.Length == 6 + 16 * display.Body[5],
                        "真实产物先提交与展示，再回复660成功，通用16B行属于本人");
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
                }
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
        void MoveTeam(TcpPeer[] team, int target, int? from = null)
        {
            int origin = from ?? locations[team[0].Id];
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
                    if (member.SavedTownPosition().Area == next) continue;
                    // 量子确认缺少反向门时原生写0,0，不能预补Spawn坐标掩盖正式旅行解析缺口。
                    member.Send(36, Area(57, checked((byte)next), next is 30 or 31 ? (ushort)0 : arrival.X,
                        next is 30 or 31 ? (ushort)0 : arrival.Y, 57, checked((ushort)origin)));
                    for (int index = 0; index < team.Length; index++) moved[index].AddRange(Drain(team[index]));
                }
                That(team.All(peer => peer.SavedTownPosition().Area == next), "真实36提交并保存全部本次同区成员位置");
                if (moved.Any(rows => rows.Any(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode })))
                {
                    AntonTcpProbe.CompleteFiendwarEntry(team, moved, Drain);
                    for (int index = 0; index < team.Length; index++) nativeEntries[team[index].Id] = moved[index];
                    if (next != target)
                    {
                        Clear(team, next, Enter(team, next));
                        if (battlePassProbeChecked) return;
                        foreach (var member in team) { member.Send(42); Drain(member); }
                    }
                }
                origin = next;
                foreach (var member in team) locations[member.Id] = next;
            }
            // 八人时另一线路仍持续接收全团战况，不能把数百个合法广播积到最后才读。
            foreach (var other in peers.Where(other => !team.Contains(other))) Drain(other);
        }
        List<WirePacket>[] Enter(TcpPeer[] team, int area, bool direct = false)
        {
            foreach (var peer in team) returned.Remove(peer.Id);
            int dungeon = raid.Fiendwar!.Areas[area].DungeonId;
            bool natural = team.All(peer => nativeEntries.TryGetValue(peer.Id, out var rows) &&
                rows.Any(row => row is { Kind: 0, Opcode: 28 } && U32(row.Body) == (uint)dungeon));
            List<WirePacket>[] rows;
            if (natural)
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
            foreach (var frames in rows)
            {
                That(frames.Count(row => row is { Kind: 0, Opcode: 27 }) == 1 &&
                    frames.FindIndex(row => row is { Kind: 0, Opcode: 27 }) < frames.FindIndex(row => row is { Kind: 0, Opcode: 28 }),
                    "团队完成握手后只建立一次原生选图场景，再完整加载");
                Bytes(frames.Single(row => row is { Kind: 0, Opcode: 29 }).Body, map, "同遭遇共用真实地图、种子和怪物键");
                int scaledCount = Math.Min(4, area is 30 or 31 ? count : team.Length);
                if (scaledCount < 4)
                {
                    var combat = frames.Single(row => row is { Kind: 0, Opcode: 32752 }).Body;
                    That(frames.FindIndex(row => row is { Kind: 0, Opcode: 32752 }) <
                        frames.FindIndex(row => row is { Kind: 0, Opcode: 29 }) && combat.Length == 80 &&
                        U32(combat) == 0x3349414D && U32(combat, 8) == (uint)dungeon &&
                        U32(combat, 12) == U32(map, 14) && combat[20] == map[0] && combat[21] == map[1],
                        "真实遭遇在原生建图前发送匹配房间身份的MAI3，不以领域公式代替上线参数");
                    That(U32(combat, 56) == 2 && BinaryPrimitives.ReadSingleLittleEndian(combat.AsSpan(60)) == scaledCount * .25f &&
                        U32(combat, 72) == 2 && BinaryPrimitives.ReadSingleLittleEndian(combat.AsSpan(76)) == (40 + scaledCount * 15) / 100f,
                        "真实网络包同时携带冻结HP及物魔攻击倍率，双世界按整团冻结人数");
                }
                else
                    That(frames.Single(row => row is { Kind: 0, Opcode: 32752 }).Body is { Length: 56 } native &&
                        native.Skip(24).All(value => value == 0), "满倍率团队只发送中性房间身份，不修改原生属性");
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
                ClearMap(team, map, index + 1 == path.Length);
                if (battlePassProbeChecked) return rows;
            }
            return rows;
        }
        void ClearMap(TcpPeer[] team, byte[] map, bool bossRoom)
        {
            map = VerifyCounterReports(fixture, team, map, counterRooms, previousCounters,
                count == 1 && bossRoom && !counterRollbackChecked ? failed =>
                {
                    counterRollbackChecked = true;
                    int area = locations[failed.Id];
                    int index = peers.FindIndex(peer => ReferenceEquals(peer, failed));
                    That(index >= 0, "晚SQL失败只重连原成员，不新建角色或攻坚队");
                    team[0] = Reconnect(index, advanceToDeadline: false);
                    var resumed = Clear(team, area, Enter(team, area), terminal: false);
                    var freshMap = resumed[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body;
                    That(counterRooms[team[0].Id] is { Length: 56 or 80 } &&
                        Enumerable.Range(0, freshMap[18]).Any(actor => U32(freshMap, 19 + actor * 22 + 8) is 107013148 or 107013178),
                        "重连按原区域重新进图并自然走到本体终房，取得新MAI和真实对象键再继续击杀");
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
