using System.Buffers.Binary;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Network.Builders;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class SinglePlayerDungeonRunTests
{
    static void VerifyHelperLanding()
    {
        byte[] grid = new byte[30 * 30];
        That(HelperHellLanding.PickDoor(-3, 248, 1, 0, 30, 30, grid) == new DungeonLanding(88, 248) &&
            HelperHellLanding.PickDoor(480, 248, -1, 0, 30, 30, grid) == new DungeonLanding(392, 248) &&
            HelperHellLanding.PickDoor(248, -3, 0, 1, 30, 30, grid) == new DungeonLanding(248, 88) &&
            HelperHellLanding.PickDoor(248, 480, 0, -1, 30, 30, grid) == new DungeonLanding(248, 392),
            "四方向门口向房内退让，不落入触门区或地图外");
        var selected = HelperHellLanding.Pick(248, 248, 30, 30, grid);
        That(selected == new DungeonLanding(152, 248), "柱旁优先固定水平安全格，距离柱子96像素");
        grid[15 * 30 + 9] = 2;
        That(HelperHellLanding.Pick(248, 248, 30, 30, grid) == new DungeonLanding(344, 248), "阻挡左侧时选择右侧，不落入非零通行格");
        Array.Fill(grid, (byte)2);
        That(HelperHellLanding.PickDoor(-3, 248, 1, 0, 30, 30, grid) is null,
            "门旁没有九格通行区时不发布墙内坐标");
        That(HelperHellLanding.Pick(248, 248, 30, 30, grid) is null &&
            HelperHellLanding.Pick(0, 0, 1, 1, [0]) is null, "没有九格安全区或超出地图时保留原生落点");

        var names = new[] { "[tile]", "../tile/base.til", "[pass type]", "[tile files]", "[tile map]",
            "[virtual movable area]", "[/virtual movable area]", "[force map width]", "", "tile/extended.til", "[pathgate pos]" };
        string Resolve(int value) => names[value];
        var map = new DungeonMap("map", new(0, 0), 1, "map/test/hell.map");
        var room = new DungeonRoomDefinition(map, [], [], []) { SpecialObjects = [new(0, 99, [99, 152, 152, 0, 1],
            "passiveobject/pillar.obj", [new(0, "[hellparty]", [], null)])] };
        PvfToken[] mapTokens = [new(3, 0), new(6, 1), new(3, 3), new(3, 4)];
        PvfToken[] Read(string path) => path == "map/tile/base.til"
            ? [new(3, 2), .. Enumerable.Repeat(new PvfToken(0, 0), 14 * 20)] : [];
        That(HelperHellLanding.Read(room, mapTokens, Resolve, Read, null) == new DungeonLanding(56, 152),
            "从真实相对tile引用和pass type构造几何，不用默认门口坐标");
        PvfToken[] gateTokens = [.. mapTokens, new(3, 10), new(0, -3), new(0, 152), new(0, 224), new(0, 152),
            new(0, 112), new(0, -3), new(0, 112), new(0, 320)];
        var doors = new List<DungeonDoorLanding>();
        var fallback = HelperHellLanding.Read(room, gateTokens, Resolve, Read, null, doors);
        That(doors.Select(door => door.Exit).SequenceEqual(new byte[] { 4, 1, 2, 8 }) &&
            doors[0].Point == new DungeonLanding(88, 152) && doors[1].Point == new DungeonLanding(136, 152),
            "从完整八整数门坐标生成方向各异的安全落点");
        var habitatRoom = room with { Map = map with { Id = 60085 } };
        var habitatDoors = new List<DungeonDoorLanding>();
        var habitatFallback = HelperHellLanding.Read(habitatRoom, gateTokens, Resolve, Read, null, habitatDoors);
        That(habitatDoors.Count == 4 && habitatDoors[0] == new DungeonDoorLanding(4, new(104, 152)) &&
            habitatDoors.Skip(1).SequenceEqual(doors.Skip(1)) && habitatFallback == fallback,
            "恐怖栖息地仅左门向右多退一格，其余方向、普通地图和柱旁回退保持");
        PvfToken[] BlockedHabitat(string path) => path == "map/tile/base.til"
            ? [new(3, 2), .. Enumerable.Range(0, 14 * 20).Select(index => new PvfToken(0, index % 14 == 7 ? 2 : 0))] : [];
        habitatDoors.Clear();
        HelperHellLanding.Read(habitatRoom, gateTokens, Resolve, BlockedHabitat, null, habitatDoors);
        That(habitatDoors.Single(door => door.Exit == 4).Point == new DungeonLanding(152, 152),
            "右移候选的相邻格阻挡时继续寻找九格安全点，不直接平移或退回旧点");
        habitatDoors.Clear();
        HelperHellLanding.Read(habitatRoom, gateTokens, Resolve,
            _ => [new(3, 2), .. Enumerable.Repeat(new PvfToken(0, 2), 14 * 20)], null, habitatDoors);
        That(habitatDoors.Count == 0, "恐怖栖息地没有九格安全区时不发布门口坐标");
        var doorwayRoom = room with { HelperLanding = fallback, HelperDoorLandings = doors };
        var gateMaze = new DungeonMaze(0, 2, 1, "BB EE", [new(0, 0)], [new(1, 0)], [], []);
        That(HelperHellLanding.Select(doorwayRoom, gateMaze) == doors[1].Point,
            "仅右侧真实连通时不能选择优先级更高的左侧墙面");
        doorwayRoom = doorwayRoom with { HelperDoorLandings = doors.AsEnumerable().Reverse().ToArray() };
        That(HelperHellLanding.Select(doorwayRoom, gateMaze with { Greed = "PP AA" }) == doors[0].Point &&
            HelperHellLanding.Select(doorwayRoom, gateMaze with { Greed = "LL AA" }) == doors[1].Point &&
            HelperHellLanding.Select(doorwayRoom, gateMaze with { Greed = "KK AA" }) == doors[2].Point &&
            HelperHellLanding.Select(doorwayRoom, gateMaze with { Greed = "II AA" }) == doors[3].Point,
            "候选顺序打乱后仍严格按左、右、上、下选择现存门口");
        That(HelperHellLanding.Select(doorwayRoom, gateMaze with { Greed = "AA AA" }) == fallback &&
            HelperHellLanding.Select(doorwayRoom, gateMaze with { Greed = "invalid" }) == fallback,
            "没有可用出口或迷宫无效时保留经过通行校验的柱旁点，不猜门");
        doors.Clear();
        HelperHellLanding.Read(room, gateTokens[..^1], Resolve, Read, null, doors);
        That(doors.Count == 0, "不完整门坐标不能发布部分方向");
        That(HelperHellLanding.Read(room with { SpecialObjects = [] }, mapTokens, Resolve, Read, null) is null &&
            HelperHellLanding.Read(room, mapTokens, Resolve, _ => [], null) is null,
            "无柱子或缺失tile时不猜落点");
        PvfToken[] rectangles = [.. mapTokens, new(3, 7), new(0, 448), new(3, 5),
            new(0, 0), new(0, 0), new(0, 448), new(0, 320), new(3, 6)];
        That(HelperHellLanding.Read(room, rectangles, Resolve, _ => [], null) == new DungeonLanding(56, 152),
            "静态虚拟活动矩形沿原生覆盖通行语义，不受旧tile阻挡值误拦");
        That(HelperHellLanding.Read(room, rectangles[..^1], Resolve, Read, null) is null &&
            HelperHellLanding.Read(room, [.. rectangles, new(3, 5), new(0, 1)], Resolve, Read, null) is null,
            "虚拟矩形缺闭合或重复声明不能授权安全落点");
        PvfToken[] blankExtended = [new(3, 0), new(6, 1), new(6, 8), new(3, 3), new(0, 0), new(6, 9),
            new(3, 4), new(0, 0), new(0, -1)];
        var lowerPillar = room with { SpecialObjects = [room.SpecialObjects[0] with { RawValues = [99, 152, 380, 0, 1] }] };
        PvfToken[] Extended(string path) => path == "map/test/tile/extended.til"
            ? [new(3, 2), .. Enumerable.Repeat(new PvfToken(0, 2), 140), .. Enumerable.Repeat(new PvfToken(0, 0), 280)] : Read(path);
        That(HelperHellLanding.Read(lowerPillar, blankExtended, Resolve, Extended, null) == new DungeonLanding(152, 280),
            "空地板槽与扩展-1仍阻挡，420值扩展地板仅取首140，不误用尾部可行值");

        var body = MonsterAiPackets.Encode(7, 8, 9, 10, new(2, 3), MonsterAiProfile.Native, new(152, 248));
        That(body.Length == 96 && body.AsSpan(0, 4).SequenceEqual("MAI4"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(80)) == 1 &&
            BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(84)) == 152 &&
            BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(88)) == 248 &&
            BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(92)) == 0 && body.AsSpan(24, 56).IndexOfAnyExcept((byte)0) < 0,
            "MAI4独立字节合同：七项原生参数、单次标记、地面XYZ无随机范围");
        Reject<ArgumentOutOfRangeException>(() => MonsterAiPackets.Encode(7, 8, 9, 10, new(2, 3),
            MonsterAiProfile.Native, new(-1, 0)), "拒绝越界落点");
        That(MonsterAiPackets.Encode(7, 8, 9, 10, new(2, 3), MonsterAiProfile.Native).Length == 56,
            "无落点时旧版包体和普通加载合同保持");
    }
}
