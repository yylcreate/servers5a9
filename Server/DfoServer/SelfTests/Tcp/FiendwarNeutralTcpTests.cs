using System.Collections.Immutable;
using System.Reflection;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Protocol;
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
                new InventoryService(items.Items, items.GoldLimits, items.EpicPieces).Grant(role, [new(10306760, 2)]));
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
        var firstMonsters = EnterAndClearCurrentArea(20);
        That(firstMonsters.Contains(107013152u) && !firstMonsters.Contains(107013145u),
            "区域 20 enemy_monster 并存时首次进图优先出战 Enemy(Kind 4 -> 107013152 超合金恶魔)");
        Read("after coexistence first clear");
        That(!fieldEnemies.Contains(20) && fieldMonsters.Contains(20) && battle.AllowsFiendwarEntry(291100354),
            "并存区域首战击败 Enemy 后只清除 1527 敌军，1526 中立怪仍在且区域 20 保持可再入场");

        // 同格剩余中立怪：从邻格再次走入区域 20 验证第二次进图命中兽人队长(107013145)。
        int adjacent = raid.Fiendwar!.Areas[20].Neighbours
            .FirstOrDefault(next => !fieldEnemies.Contains(next) && !fieldMonsters.Contains(next));
        if (adjacent == 0) adjacent = raid.Fiendwar!.Areas[20].Neighbours[0];
        TravelTo(adjacent, clearTarget: true);
        TravelTo(20, clearTarget: false);
        var secondMonsters = EnterAndClearCurrentArea(20);
        That(secondMonsters.Contains(107013145u) && !secondMonsters.Contains(107013152u),
            "区域 20 残留中立怪再次进图必须命中兽人队长(107013145)");
        Read("after coexistence second clear");
        That(!fieldMonsters.Contains(20) &&
            battle.View.Dungeons[291100354] == RaidDungeonState.Open &&
            !battle.AllowsFiendwarEntry(291100354),
            "击败残留中立怪后 1526 清除中立怪，区域 20 恢复 Open 且无残留怪可进图");

        Console.WriteLine($"PASS {Count - before} 漩涡中立怪与并存区域 TCP 端到端断言");

        AntonRaidBattle ProbeBattle()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var host = typeof(TcpTestFixture).GetField("runtimeHost", flags)!.GetValue(fixture)!;
            var protocol = host.GetType().GetFields(flags).Select(field => field.GetValue(host)).OfType<GameProtocolHandler>().Single();
            var directory = typeof(GameProtocolHandler).GetFields(flags).Select(field => field.GetValue(protocol)).OfType<OnlineSessionDirectory>().Single();
            var session = directory.Find("fiendneutral")!;
            var binding = typeof(GameSession).GetField("raidCombat", flags)!.GetValue(session)!;
            return (AntonRaidBattle)binding.GetType().GetProperty("Battle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(binding)!;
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

        HashSet<uint> EnterAndClearCurrentArea(int area)
        {
            int dungeon = raid.Fiendwar!.Areas[area].DungeonId;
            var monsters = new HashSet<uint>();
            var report = new AntonTcpProbe.AntonProbeReport { Observe = packet => Observe([packet]) };
            AntonTcpProbe.Enter(peer, raid.EntryCatalog!, dungeon, report, clear: true, requireClearNotice: false,
                beforeRoomClear: map =>
                {
                    for (int i = 0; i < map[18]; i++)
                        monsters.Add(U32(map, 19 + i * 22 + 8));
                });
            That(peer.SavedTownPosition().Area == area, "清图退场返回原区域 " + area);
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
