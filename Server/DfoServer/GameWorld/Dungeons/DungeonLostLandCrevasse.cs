using PvfLib;
using static DfoServer.GameWorld.Dungeons.DungeonLostLandWarpRules;

namespace DfoServer.GameWorld.Dungeons;

// 只承认52915已核对的雪山裂缝生成链。昼夜、距离、Z轴和物件生成仍由客户端ACT执行。
// 服务端不执行这些ACT，不授予战斗或奖励资格，也不因此放开其他传送。
internal static class DungeonLostLandCrevasse
{
    const string DayNight = "day night : is day";

    public static DungeonLostLandWarp? Read(int ordinal, DungeonRoomPassiveObject source,
        IReadOnlyDictionary<int,string> objects, Func<string,IReadOnlyList<PvfToken>> read, Func<int,string> resolve)
    {
        if (source.ObjectId != 52915 || source.RawValues.Count != 4 ||
            source.Path is not { Length: > 0 } root || objects.GetValueOrDefault(52915) != root ||
            !objects.TryGetValue(52886, out string? crevassePath) || crevassePath.Length == 0 ||
            !objects.TryGetValue(52914, out string? icePath) || icePath.Length == 0 ||
            icePath == root || crevassePath == root || icePath == crevassePath) return null;
        var chain = new List<string>();
        var generator = Load(root);
        string? generated = Action(root, DungeonCinematicLayerReturnRules.BasicAction(generator, resolve));
        if (generated is null || DungeonScriptedLayerReturnRules.OtherActions(generator, resolve) is not null ||
            !Generated(Load(generated), resolve) || Load(icePath).Count == 0) return null;
        var crevasse = Load(crevassePath);
        string? basic = Action(crevassePath, DungeonCinematicLayerReturnRules.BasicAction(crevasse, resolve));
        if (DungeonScriptedLayerReturnRules.OtherActions(crevasse, resolve) is not
            [var dayMove, var dayApproach, var nightMove, var nightApproach]) return null;
        string? dayMovePath = Action(crevassePath, dayMove), dayApproachPath = Action(crevassePath, dayApproach);
        string? nightMovePath = Action(crevassePath, nightMove), nightApproachPath = Action(crevassePath, nightApproach);
        string?[] files = [generated, basic, dayMovePath, dayApproachPath, nightMovePath, nightApproachPath];
        if (files.Any(path => string.IsNullOrWhiteSpace(path)) ||
            files.Distinct(StringComparer.Ordinal).Count() != files.Length) return null;
        // etc顺序即custom 0..3：昼落点、昼接近、夜落点、夜接近。两条MOVE必须落到同一格。
        if (!Entry(Load(basic!), resolve) || !Approach(Load(dayApproachPath!), resolve, 0) ||
            !Approach(Load(nightApproachPath!), resolve, 2) ||
            Move(Load(dayMovePath!), resolve, 10000, 1000) is not { } day ||
            Move(Load(nightMovePath!), resolve, 1000, 10000) is not { } night || day != night) return null;
        return new(ordinal, source.ObjectId, root, dayMovePath!, day.Destination, day.PlayerX, day.PlayerY)
        {
            MoveParameter = 0,
            SourceChain = Array.AsReadOnly(chain.Distinct(StringComparer.Ordinal).ToArray())
        };

        IReadOnlyList<PvfToken> Load(string path)
        {
            chain.Add(path);
            return read(path);
        }
    }

    static bool Generated(IReadOnlyList<PvfToken> tokens, Func<int,string> resolve)
    {
        (int X, int Y)[] spots = [(362, 470), (543, 580), (774, 704), (788, 548)];
        List<object?> shape =
        [
            "[motion]", "[base ani]", null, "[/motion]", "[trigger]", "[limit]", 1, "[frame]", 0, 0,
            "[do behavior]", "[me]", "[random select]", 0, 1, 2, 3, "[/random select]", "[/trigger]"
        ];
        for (int crevasse = spots.Length - 1; crevasse >= 0; crevasse--)
        {
            shape.Add("[behavior]");
            for (int at = 0; at < spots.Length; at++)
                shape.AddRange(Spawn(at == crevasse ? 52886 : 52914, spots[at].X, spots[at].Y));
            shape.Add("[destroy]");
            shape.Add("[/behavior]");
        }
        return shape.Count == 239 && Match(tokens, resolve, [..shape]);
    }

    static object?[] Spawn(int id, int x, int y) =>
    [
        "[create passiveobject]", "[index]", id, "[particle filename]", "", "[level]", 1,
        "[pos]", x, y, 0, "[no effect]", "[/create passiveobject]"
    ];

    static bool Entry(IReadOnlyList<PvfToken> tokens, Func<int,string> resolve) => Match(tokens, resolve,
        "[motion]", "[base ani]", null, "[/motion]",
        "[trigger]", "[check time]", 100, "[dungeon symbol compare]", DayNight, "[=]", 1,
        "[do behavior]", "[me]", 0, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 1, "[now]", "[/behavior]",
        "[trigger]", "[check time]", 100, "[dungeon symbol compare]", DayNight, "[=]", 2,
        "[do behavior]", "[me]", 1, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 3, "[now]", "[/behavior]");

    static bool Approach(IReadOnlyList<PvfToken> tokens, Func<int,string> resolve, int hole) => Match(tokens, resolve,
        "[motion]", "[base ani]", null, "[/motion]",
        "[trigger]", "[which]", "[character]", "[checkup]", "[is object type]", "[character only]", "[/is object type]",
        "[distance]", "[<=]", 65, "[zpos]", "[<=]", 50, "[/checkup]", "[do behavior]", "[me]", 0, "[/trigger]",
        "[behavior]", "[play sound]", null, "[shaking]", 1, 3000, "[set action]", "[custom]", hole, "[now]", "[/behavior]",
        "[trigger]", "[frame]", 8, 8, "[dungeon symbol compare]", DayNight, "[=]", 1,
        "[do behavior]", "[me]", 1, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 1, "[now]", "[/behavior]",
        "[trigger]", "[frame]", 8, 8, "[dungeon symbol compare]", DayNight, "[=]", 2,
        "[do behavior]", "[me]", 2, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 3, "[now]", "[/behavior]");

    static (DungeonPoint Destination, int PlayerX, int PlayerY)? Move(
        IReadOnlyList<PvfToken> tokens, Func<int,string> resolve, int dayReset, int nightReset)
    {
        if (tokens.Count != 167 || tokens[114] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } ||
            tokens[115] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } ||
            tokens[116] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue } ||
            tokens[117] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue }) return null;
        int mapX = tokens[114].Value, mapY = tokens[115].Value, playerX = tokens[116].Value, playerY = tokens[117].Value;
        if (!Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[sub ani]", null, 0, 1, "[/sub ani]", "[/motion]",
            "[trigger]", "[frame]", 1, 1, "[which]", "[character]", "[checkup]",
            "[distance]", "[>]", 65, "[zpos]", "[>]", 20, "[/checkup]", "[do behavior]", "[me]", 0, "[/trigger]",
            "[behavior]", "[set frame]", 0, "[/behavior]",
            "[trigger]", "[frame]", 0, 0, "[do behavior]", "[me]", 1, "[/trigger]",
            "[behavior]", "[set frame]", 1, "[trigger]", 2, "[on]", "[/behavior]",
            "[trigger]", "[frame]", 1, 1, "[which]", "[character]", "[checkup]",
            "[is object type]", "[character only]", "[/is object type]",
            "[distance]", "[<=]", 65, "[zpos]", "[<=]", 20, "[/checkup]",
            "[do behavior]", "[checkup object]", 2, "[/trigger]",
            "[behavior]", "[trigger]", 0, "[off]", "[straight move]", "[axis]", "[z]", "[moving motion]", "[jump]",
            "[time]", 800, "[damage hp]", 0, "[accelerate]", 0, "[z clipping]", 1, 0, 5, 0, "[/straight move]",
            "[trigger]", 3, "[on]", "[trigger]", 2, "[off]", "[set frame]", 2, "[/behavior]",
            "[trigger]", "[which]", "[character]", "[checkup]", "[zpos]", "[<=]", -120, "[/checkup]",
            "[do behavior]", "[me]", 3, "[/trigger]",
            "[behavior]", "[trigger]", 3, "[off]", "[move map]", mapX, mapY, playerX, playerY, 0,
            "[is state check]", 0, "[/move map]", "[/behavior]",
            "[behavior]", "[trigger]", 3, "[off]", "[trigger]", 0, "[on]", "[set frame]", 0, "[/behavior]",
            "[trigger]", "[check time]", dayReset, "[dungeon symbol compare]", DayNight, "[=]", 1,
            "[do behavior]", "[me]", 5, "[/trigger]",
            "[behavior]", "[set action]", "[custom]", 0, "[now]", "[/behavior]",
            "[trigger]", "[check time]", nightReset, "[dungeon symbol compare]", DayNight, "[=]", 2,
            "[do behavior]", "[me]", 6, "[/trigger]",
            "[behavior]", "[set action]", "[custom]", 2, "[now]", "[/behavior]")) return null;
        return (new(mapX, mapY), playerX, playerY);
    }
}
