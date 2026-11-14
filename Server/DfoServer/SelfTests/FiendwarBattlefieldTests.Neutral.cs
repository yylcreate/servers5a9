using System.Collections.Immutable;
using System.Reflection;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using DfoServer.Infrastructure;
using DfoServer.Testing;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    static readonly int[] NormalBattlefieldBosses = [107013149, 107013147, 107013157, 107013152, 107013183, 107013145];

    internal static void RunNeutralRules(PvfArchive pvf)
    {
        int before = Count;
        var definition = RaidCatalog.Load(pvf).Find(2)!;
        var resources = RaidResourceLoader.Load(pvf, definition, SelfTestCatalogs.Dungeons(pvf), new ItemResources(pvf).Items);
        var script = resources.Fiendwar!;
        var entryCatalog = resources.EntryCatalog!;
        var rooms = SelfTestCatalogs.Rooms(pvf);

        // 全部 16 个团队普通 6 迷宫战场 DGN(含 [ally area] 6/7/8 与空角色战场格 9..14,16,18,20,22,24..26) 均按 0..3 军团、4 测试木桩(面霸1号)、5 兽人队长排列。
        var normalAreas = script.Areas.Values
            .Where(area => area.DungeonId > 0 && !area.Roles.Any(static role => role != "[ally area]"))
            .OrderBy(area => area.Id)
            .ToArray();
        That(normalAreas.Length == 16, $"团队漩涡应存在 16 个普通战场 DGN 区域，实际={normalAreas.Length}");
        foreach (var area in normalAreas)
        {
            var dungeon = entryCatalog.Find(area.DungeonId)!;
            That(dungeon.Mazes.Count == 6, $"区域 {area.Id} DGN {area.DungeonId} 必须包含 6 个迷宫");
            var bosses = dungeon.Mazes.Select(maze =>
            {
                var maps = maze.MapSpecification?.Where(map => maze.Bosses.Contains(map.Position)).ToArray() ?? [];
                That(maps.Length == 1 && maps[0].CandidateIds.Count == 1,
                    $"区域 {area.Id} DGN {area.DungeonId} 迷宫 {maze.SourceOrdinal} 须有唯一 Boss 房候选");
                return rooms.Get(maps[0], requirePassiveDefinitions: false).Monsters
                    .Where(monster => monster.RankKind == "[boss]")
                    .Select(monster => monster.MonsterId)
                    .Distinct()
                    .Single();
            }).ToArray();
            That(bosses.SequenceEqual(NormalBattlefieldBosses),
                $"区域 {area.Id} DGN {area.DungeonId} 必须保持 6 迷宫真实 Boss 顺序");
        }

        const int area20Dungeon = 291100354;
        int[] allCandidates = [0, 1, 2, 3, 4, 5];
        var now = DateTimeOffset.FromUnixTimeSeconds(1793410200);

        for (int kind = 1; kind <= 4; kind++)
        {
            var battle = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar,
                clock: new LukeRaidClockTests.Clock(now), fiendwar: script);
            var seeded = battle.View.Fiendwar! with
            {
                Areas = battle.View.Fiendwar.Areas.SetItem(20, new(Enemy: new(600 + kind, kind)))
            };
            SetFiendwarState(battle, seeded);
            int? chosen = battle.FiendwarMaze(area20Dungeon, allCandidates);
            That(chosen == kind - 1, $"Enemy Kind {kind} 应映射到迷宫 ordinal {kind - 1}，实际={chosen}");
        }

        foreach (int monsterKind in new[] { 1, 2 })
        {
            var battle = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar,
                clock: new LukeRaidClockTests.Clock(now), fiendwar: script);
            var seeded = battle.View.Fiendwar! with
            {
                Areas = battle.View.Fiendwar.Areas.SetItem(20, new(Monster: new(700 + monsterKind, monsterKind)))
            };
            SetFiendwarState(battle, seeded);
            int? chosen = battle.FiendwarMaze(area20Dungeon, allCandidates);
            That(chosen == 5, $"中立怪 Kind {monsterKind} 应映射到 ordinal 5(兽人队长)，不得抽到 3(超合金) 或 4(面霸1号)，实际={chosen}");
        }

        // 验证同格 enemy_monster 并存优先级及单侧清除/普通区域复用。
        var coexistEngine = new FiendwarBattlefield(script, new());
        var coexistInitial = coexistEngine.Create(Guid.NewGuid(), now, 1267).State;
        var area20WithBoth = coexistInitial with
        {
            Revision = coexistInitial.Revision + 1,
            Areas = coexistInitial.Areas.SetItem(20, new(Enemy: new(101, 4), Monster: new(201, 1), Occupied: true, Warning: true)),
            Timers = coexistInitial.Timers
                .SetItem(new("move_enemy", 20), new(now, now.AddSeconds(60)))
                .SetItem(new("warning_enemy", 20), new(now, now.AddSeconds(6)))
        };

        var battleCoexist = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar,
            clock: new LukeRaidClockTests.Clock(now), fiendwar: script);
        SetFiendwarState(battleCoexist, area20WithBoth);

        That(battleCoexist.AllowsFiendwarEntry(area20Dungeon) &&
            battleCoexist.FiendwarMaze(area20Dungeon, allCandidates) == 3,
            "enemy_monster 并存时优先进入 Enemy 对应迷宫(Kind 4 -> ordinal 3 超合金恶魔)");

        var afterEnemyCleared = coexistEngine.CompleteArea(area20WithBoth, 20, now.AddSeconds(5)).State;
        That(afterEnemyCleared.Areas[20].Enemy is null &&
            !afterEnemyCleared.Areas[20].Warning &&
            afterEnemyCleared.Areas[20].Monster == new FiendwarUnit(201, 1) &&
            afterEnemyCleared.Areas[20].Occupied &&
            !afterEnemyCleared.Timers.ContainsKey(new("move_enemy", 20)) &&
            !afterEnemyCleared.Timers.ContainsKey(new("warning_enemy", 20)) &&
            afterEnemyCleared.Dungeons[area20Dungeon] == "open",
            "击败并存格敌军仅清除 Enemy、Warning 与敌军移动/预警计时，保留原中立怪、占领与 open 状态");

        SetFiendwarState(battleCoexist, afterEnemyCleared);
        That(battleCoexist.AllowsFiendwarEntry(area20Dungeon) &&
            battleCoexist.FiendwarMaze(area20Dungeon, allCandidates) == 5,
            "清除敌军后剩余中立怪仍可进图，且命中 ordinal 5(兽人队长)");

        var afterMonsterCleared = coexistEngine.CompleteArea(afterEnemyCleared, 20, now.AddSeconds(10)).State;
        That(afterMonsterCleared.Areas[20].Monster is null &&
            afterMonsterCleared.Areas[20].Occupied &&
            afterMonsterCleared.Dungeons[area20Dungeon] == "open",
            "清除中立怪后普通战场区域保持 open 与 Occupied，允许后续刷怪或移动再次进图");

        var facilityCleared = coexistEngine.CompleteArea(afterMonsterCleared, 15, now.AddSeconds(12)).State;
        That(facilityCleared.Dungeons[script.Areas[15].DungeonId] == "clear",
            "设施、营地等固定区域通关后仍正常转为 clear");

        Console.WriteLine($"PASS {Count - before} 漩涡中立怪与并存区域映射断言");
    }

    static void SetFiendwarState(AntonRaidBattle battle, FiendwarFieldState field)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var projected = typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!
            .Invoke(battle, [battle.View, field])!;
        typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, projected);
    }
}
