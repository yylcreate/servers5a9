using System.Reflection;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    sealed class FacilityAllocationDraw(int first, int second) : Random
    {
        internal int Draws { get; private set; }
        internal bool Last { get; set; }
        public override int Next(int maxValue)
        {
            Draws++;
            return Last ? maxValue - 1 : maxValue switch { 3 => first, 2 => second, _ => 0 };
        }
    }

    static void VerifyFacilityAllocations(FiendwarScript script, FiendwarFacilityCatalog catalog)
    {
        int[][] groups = [[19, 21, 23], [27, 28, 29]];
        int[][] bosses = [[107013151, 107013154, 107013177], [107013178, 107013148, 107013162]];
        var permutations = new[] { new HashSet<string>(), new HashSet<string>() };
        for (int first = 0; first < 3; first++)
            for (int second = 0; second < 2; second++)
            {
                // 包含恒0随机；只控制抽取结果，不在测试中重写生产过滤算法。
                var random = new FacilityAllocationDraw(first, second);
                var battle = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar, fiendwar: script,
                    fiendwarFacilities: catalog, fiendwarMazeRandom: random);
                var initial = battle.View;
                That(random.Draws == 8, "六种排列均保持首次八处设施各一次随机调用");
                for (int group = 0; group < groups.Length; group++)
                {
                    int[] allocated = groups[group].Select(area => initial.FiendwarFacilities[area].Boss).ToArray();
                    That(allocated.Order().SequenceEqual(bosses[group].Order()), "每组恰有三种真实Boss，恒0随机也不重复");
                    permutations[group].Add(string.Join(',', allocated));
                }
                int draws = random.Draws;
                var replay = Project(battle, initial, initial.Fiendwar!);
                That(random.Draws == draws && replay.FiendwarFacilities.SequenceEqual(initial.FiendwarFacilities) &&
                    replay.Fiendwar!.RandomState == initial.Fiendwar!.RandomState && replay.Fiendwar.NextUnit == initial.Fiendwar.NextUnit,
                    "同代完整投影保持全部target、serial及两个随机流，不补抽");
            }
        That(permutations.All(set => set.Count == 6), "两组真实Boss各自六种不同排列全部可达");

        foreach (int[] group in groups)
        {
            int low = group[0], middle = group[1], high = group[2];
            foreach (var scenario in new (int[] Replaced, int[] Closed)[]
                { ([low], []), ([low, high], []), ([low, middle, high], []), ([low], [high]) })
            {
                var random = new FacilityAllocationDraw(0, 0);
                var battle = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar, fiendwar: script,
                    fiendwarFacilities: catalog, fiendwarMazeRandom: random);
                var initial = battle.View;
                // 直接给同一次投影提供旧代/关闭候选，隔离分配风险；恢复脚本及正式Run沿原设施/TCP用例覆盖。
                var generations = initial.DungeonGenerations;
                foreach (int area in scenario.Replaced)
                {
                    int dungeon = catalog.Areas[area].Dungeon;
                    generations = generations.SetItem(dungeon, checked(generations[dungeon] + 1));
                }
                var before = initial with { DungeonGenerations = generations };
                var field = initial.Fiendwar!;
                foreach (int area in scenario.Closed)
                    field = field with { Dungeons = field.Dungeons.SetItem(catalog.Areas[area].Dungeon, "clear") };
                random.Last = scenario.Closed.Length != 0;
                int draws = random.Draws;
                var projected = Project(battle, before, field);
                var affected = scenario.Replaced.Concat(scenario.Closed).ToHashSet();
                That(initial.FiendwarFacilities.Where(row => !affected.Contains(row.Key))
                    .All(row => projected.FiendwarFacilities.GetValueOrDefault(row.Key) == row.Value),
                    "先收齐完整保留集，高区域及另一组同代target完全不变");
                That(scenario.Closed.All(area => !projected.FiendwarFacilities.ContainsKey(area)) &&
                    projected.FiendwarFacilities.Count == initial.FiendwarFacilities.Count - scenario.Closed.Length,
                    "同次关闭项先移除，不占后续恢复的Boss池");
                That(group.Where(projected.FiendwarFacilities.ContainsKey).Select(area => projected.FiendwarFacilities[area].Boss)
                    .Distinct().Count() == group.Count(projected.FiendwarFacilities.ContainsKey),
                    "单处、多处及整组旧代更换都与保留遭遇互异");
                That(random.Draws == draws + scenario.Replaced.Length &&
                    projected.Fiendwar!.NextUnit == initial.Fiendwar!.NextUnit + scenario.Replaced.Length &&
                    projected.Fiendwar.RandomState == initial.Fiendwar.RandomState,
                    "每个新代一次draw和serial，不推进兵线与商人RandomState");
                foreach (int area in scenario.Replaced)
                {
                    var allocated = projected.FiendwarFacilities[area];
                    var previous = initial.FiendwarFacilities[area].Target;
                    That(allocated.Target.Generation == previous.Generation + 1 &&
                        allocated.Target.FacilitySerial > previous.FacilitySerial &&
                        allocated.Target.EnemySerial == allocated.Target.FacilitySerial &&
                        catalog.Areas[area].Mazes.Any(maze => maze.Ordinal == allocated.Target.MazeOrdinal &&
                            maze.Boss == allocated.Boss && maze.Kind == allocated.Kind),
                        "新代target、真实Boss、合法maze及头像来自同一区域资源");
                }
                if (scenario.Closed.Length != 0)
                    That(projected.FiendwarFacilities[low].Boss == initial.FiendwarFacilities[high].Boss,
                        "同次关闭的高区域Boss确实可被低区域恢复重新抽中");
                else if (scenario.Replaced.Length == 1)
                    That(projected.FiendwarFacilities[low].Boss == initial.FiendwarFacilities[low].Boss,
                        "另两处仍有效时恢复只补缺失Boss，不重排有效遭遇");
            }
        }

        var rejectedRandom = new FacilityAllocationDraw(0, 0);
        bool rejected = false;
        try
        {
            _ = new AntonRaidBattle(script.Script, kind: RaidKind.Fiendwar, fiendwar: script with { Guide = true },
                fiendwarFacilities: catalog, fiendwarMazeRandom: rejectedRandom);
        }
        catch (InvalidDataException) { rejected = true; }
        That(rejected && rejectedRandom.Draws == 0, "引导不能装入团队设施分配合同，也不消费其随机源");

        static AntonRaidBattleView Project(AntonRaidBattle battle, AntonRaidBattleView before, FiendwarFieldState field) =>
            (AntonRaidBattleView)typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(battle, [before, field])!;
    }
}
