using PvfLib;
using static DfoServer.GameWorld.Dungeons.DungeonLostLandWarpRules;

namespace DfoServer.GameWorld.Dungeons;

// 消失的村庄实验室密码门(37066)与Boss房密室门(37250)：转轮、密码开关和隐身切换由客户端ACT执行，
// 服务端冻结完整来源链；37250额外要求目标Boss(69660)在本房已确认死亡后才允许进入隐藏房。
internal static class DungeonLostLandLabGate
{
    const string LabDoorClose = "lab_door_close";
    const string HitPasswordTrap = "hit password trap";
    const int DrMoreauMonsterId = 69660;

    public static DungeonLostLandWarp? Read(int ordinal, DungeonRoomDefinition room,
        IReadOnlyDictionary<int, string> objects, Func<string, IReadOnlyList<PvfToken>> read, Func<int, string> resolve)
    {
        if ((uint)ordinal >= room.PassiveObjects.Count) return null;
        var source = room.PassiveObjects[ordinal];
        if (source.RawValues.Count != 4 || source.Path is not { Length: > 0 } root ||
            objects.GetValueOrDefault(source.ObjectId) != root ||
            room.PassiveObjects.Count(candidate => candidate.ObjectId == source.ObjectId) != 1)
            return null;
        return source.ObjectId switch
        {
            37066 => ReadPasswordGate(ordinal, source, root, room, objects, read, resolve),
            37250 => ReadBossSecretGate(ordinal, source, root, room, read, resolve),
            _ => null
        };
    }

    static DungeonLostLandWarp? ReadPasswordGate(int ordinal, DungeonRoomPassiveObject source, string root,
        DungeonRoomDefinition room, IReadOnlyDictionary<int, string> objects,
        Func<string, IReadOnlyList<PvfToken>> read, Func<int, string> resolve)
    {
        if (!TryUniqueObject(37207, out var gatePath) ||
            !TryUniqueObject(37208, out var dial1Path) ||
            !TryUniqueObject(37209, out var dial2Path) ||
            !TryUniqueObject(37210, out var dial3Path))
            return null;
        string?[] objPaths = [root, gatePath, dial1Path, dial2Path, dial3Path];
        if (objPaths.Distinct(StringComparer.Ordinal).Count() != objPaths.Length) return null;

        var chain = new List<string>();
        var doorObject = Load(root);
        string? basicPath = Action(root, DungeonCinematicLayerReturnRules.BasicAction(doorObject, resolve));
        if (basicPath is null || LabDoorMove(Load(basicPath), resolve) is not { } move) return null;
        if (Load(dial1Path!).Count == 0 || Load(dial2Path!).Count == 0 || Load(dial3Path!).Count == 0) return null;

        var gateObject = Load(gatePath!);
        string? gateBasic = Action(gatePath!, DungeonCinematicLayerReturnRules.BasicAction(gateObject, resolve));
        if (DungeonScriptedLayerReturnRules.OtherActions(gateObject, resolve) is not [var openAction, var closeAction, var openedAction])
            return null;
        string? gateOpen = Action(gatePath!, openAction);
        string? gateClose = Action(gatePath!, closeAction);
        string? gateOpened = Action(gatePath!, openedAction);
        string?[] actPaths = [basicPath, gateBasic, gateOpen, gateClose, gateOpened];
        if (actPaths.Any(path => string.IsNullOrWhiteSpace(path)) ||
            actPaths.Distinct(StringComparer.Ordinal).Count() != actPaths.Length)
            return null;

        if (!MatchGateBasic(Load(gateBasic!), resolve) ||
            !MatchGateOpen(Load(gateOpen!), resolve) ||
            !MatchGateClose(Load(gateClose!), resolve) ||
            !MatchGateOpened(Load(gateOpened!), resolve))
            return null;

        return new(ordinal, source.ObjectId, root, basicPath, move.Destination, move.PlayerX, move.PlayerY)
        {
            MoveParameter = 0,
            SourceChain = Array.AsReadOnly(chain.Distinct(StringComparer.Ordinal).ToArray())
        };

        bool TryUniqueObject(int id, out string? path)
        {
            path = null;
            var matches = room.PassiveObjects.Where(candidate => candidate.ObjectId == id).ToArray();
            if (matches is not [var candidate] || candidate.RawValues.Count != 4 ||
                candidate.Path is not { Length: > 0 } candidatePath ||
                objects.GetValueOrDefault(id) != candidatePath)
                return false;
            path = candidatePath;
            return true;
        }

        IReadOnlyList<PvfToken> Load(string path)
        {
            chain.Add(path);
            return read(path);
        }
    }

    static DungeonLostLandWarp? ReadBossSecretGate(int ordinal, DungeonRoomPassiveObject source, string root,
        DungeonRoomDefinition room, Func<string, IReadOnlyList<PvfToken>> read, Func<int, string> resolve)
    {
        var chain = new List<string>();
        var gateObject = Load(root);
        string? basicPath = Action(root, DungeonCinematicLayerReturnRules.BasicAction(gateObject, resolve));
        if (basicPath is null || basicPath == root ||
            LabSecretMove(Load(basicPath), resolve) is not { } move ||
            !room.Monsters.Any(monster => monster.MonsterId == move.MonsterId))
            return null;
        return new(ordinal, source.ObjectId, root, basicPath, move.Destination, move.PlayerX, move.PlayerY)
        {
            MoveParameter = 0,
            RequiredDeadMonsterId = move.MonsterId,
            SourceChain = Array.AsReadOnly(chain.Distinct(StringComparer.Ordinal).ToArray())
        };

        IReadOnlyList<PvfToken> Load(string path)
        {
            chain.Add(path);
            return read(path);
        }
    }

    internal static (DungeonPoint Destination, int PlayerX, int PlayerY)? LabDoorMove(
        IReadOnlyList<PvfToken> tokens, Func<int, string> resolve)
    {
        if (tokens.Count != 66 ||
            tokens[27] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } ||
            tokens[28] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } ||
            tokens[29] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue } ||
            tokens[30] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue })
            return null;
        int mapX = tokens[27].Value, mapY = tokens[28].Value, playerX = tokens[29].Value, playerY = tokens[30].Value;
        if (!Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[/motion]",
            "[trigger]", "[which]", "[player]", "[checkup]", "[is in area]", "[pos]", 0, 0, 0,
            "[range]", 40, 40, 0, "[coordinate]", "RELATIVE", "[/is in area]", "[/checkup]",
            "[do behavior]", "[me]", 0, "[/trigger]",
            "[behavior]", "[move map]", mapX, mapY, playerX, playerY, 0, "[/move map]", "[/behavior]",
            "[trigger]", "[check time]", 500, "[dungeon symbol compare]", LabDoorClose, "[=]", 0,
            "[do behavior]", "[me]", 1, "[/trigger]",
            "[behavior]", "[trigger]", 0, "[on]", "[/behavior]",
            "[trigger]", "[check time]", 500, "[dungeon symbol compare]", LabDoorClose, "[=]", 1,
            "[do behavior]", "[me]", 2, "[/trigger]",
            "[behavior]", "[trigger]", 0, "[off]", "[/behavior]"))
            return null;
        return (new(mapX, mapY), playerX, playerY);
    }

    internal static (DungeonPoint Destination, int PlayerX, int PlayerY, int MonsterId)? LabSecretMove(
        IReadOnlyList<PvfToken> tokens, Func<int, string> resolve)
    {
        if (tokens.Count != 87 ||
            tokens[32] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } ||
            tokens[33] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } ||
            tokens[34] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue } ||
            tokens[35] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue } ||
            tokens[46] is not { Type: 0, Value: DrMoreauMonsterId } ||
            tokens[70] is not { Type: 0 } secondMonster || secondMonster.Value != tokens[46].Value)
            return null;
        int mapX = tokens[32].Value, mapY = tokens[33].Value, playerX = tokens[34].Value, playerY = tokens[35].Value;
        int monsterId = tokens[46].Value;
        if (!Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[sub ani]", null, 0, 1, "[/sub ani]", "[/motion]",
            "[trigger]", "[which]", "[player]", "[checkup]", "[is in area]", "[pos]", 0, 0, 0,
            "[range]", 40, 40, 0, "[coordinate]", "RELATIVE", "[/is in area]", "[/checkup]",
            "[do behavior]", "[me]", 0, "[/trigger]",
            "[behavior]", "[move map]", mapX, mapY, playerX, playerY, 0, "[/move map]", "[/behavior]",
            "[trigger]", "[check time]", 100, "[which]", "[monster]", "[checkup]", "[is index]", monsterId, "[/is index]",
            "[checked no]", "[>]", 0, "[/checkup]", "[do behavior]", "[me]", 1, "[/trigger]",
            "[behavior]", "[set visiblity]", 0, "[trigger]", 0, "[off]", "[/behavior]",
            "[trigger]", "[check time]", 100, "[which]", "[monster]", "[checkup]", "[is index]", monsterId, "[/is index]",
            "[checked no]", "[=]", 0, "[/checkup]", "[do behavior]", "[me]", 2, "[/trigger]",
            "[behavior]", "[set visiblity]", 1, "[trigger]", 0, "[on]", "[/behavior]"))
            return null;
        return (new(mapX, mapY), playerX, playerY, monsterId);
    }

    static bool MatchGateBasic(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) => Match(tokens, resolve,
        "[motion]", "[base ani]", null, "[/motion]",
        "[trigger]", "[check time]", 100,
        "[dungeon symbol compare]", "password trap1", "[=]", "password1",
        "[dungeon symbol compare]", "password trap2", "[=]", "password2",
        "[dungeon symbol compare]", "password trap3", "[=]", "password3",
        "[do behavior]", "[me]", 0, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 0, "[now]",
        "[notice]", null, 255, 255, 255, "None", 1000, 0, "[/notice]", "[/behavior]",
        "[trigger]", "[on set action]", "[which]", "[passive]", "[checkup]", "[is index]", 37066, "[/is index]", "[/checkup]",
        "[do behavior]", "[checkup object]", 1, "[/trigger]",
        "[trigger]", "[check time]", 100, "[which]", "[passive]", "[checkup]", "[is index]", 37066, "[/is index]", "[/checkup]",
        "[do behavior]", "[checkup object]", 1, "[/trigger]",
        "[behavior]", "[dungeon symbol set]", LabDoorClose, 1, "[set visiblity]", 0, "[/behavior]",
        "[trigger]", "[check time]", 100,
        "[dungeon symbol compare]", "password trap1", "[!=]", "password1",
        "[dungeon symbol compare]", HitPasswordTrap, "[=]", 1,
        "[do behavior]", "[me]", 2, "[/trigger]",
        "[behavior]", "[dungeon symbol set]", HitPasswordTrap, 0,
        "[notice]", null, 255, 255, 255, "None", 1000, 0, "[/notice]", "[/behavior]",
        "[trigger]", "[check time]", 100,
        "[dungeon symbol compare]", "password trap2", "[!=]", "password2",
        "[dungeon symbol compare]", HitPasswordTrap, "[=]", 1,
        "[do behavior]", "[me]", 3, "[/trigger]",
        "[behavior]", "[dungeon symbol set]", HitPasswordTrap, 0,
        "[notice]", null, 255, 255, 255, "None", 1000, 0, "[/notice]", "[/behavior]",
        "[trigger]", "[check time]", 100,
        "[dungeon symbol compare]", "password trap3", "[!=]", "password3",
        "[dungeon symbol compare]", HitPasswordTrap, "[=]", 1,
        "[do behavior]", "[me]", 4, "[/trigger]",
        "[behavior]", "[dungeon symbol set]", HitPasswordTrap, 0,
        "[notice]", null, 255, 255, 255, "None", 1000, 0, "[/notice]", "[/behavior]");

    static bool MatchGateOpen(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) => Match(tokens, resolve,
        "[motion]", "[base ani]", null, "[/motion]",
        "[trigger]", "[frame]", 1, 1, "[do behavior]", "[me]", 0, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 2, "[end]", "[/behavior]");

    static bool MatchGateClose(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) => Match(tokens, resolve,
        "[motion]", "[base ani]", null, "[/motion]",
        "[trigger]", "[frame]", 0, 0, "[do behavior]", "[me]", 0, "[/trigger]",
        "[behavior]", "[set action]", "[stand]", "[end]", "[/behavior]");

    static bool MatchGateOpened(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) => Match(tokens, resolve,
        "[motion]", "[base ani]", null, "[/motion]",
        "[trigger]", "[dungeon symbol compare]", "password trap1", "[!=]", "password1",
        "[do behavior]", "[me]", 0, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 1, "[now]", "[/behavior]",
        "[trigger]", "[dungeon symbol compare]", "password trap2", "[!=]", "password2",
        "[do behavior]", "[me]", 1, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 1, "[now]", "[/behavior]",
        "[trigger]", "[dungeon symbol compare]", "password trap3", "[!=]", "password3",
        "[do behavior]", "[me]", 2, "[/trigger]",
        "[behavior]", "[set action]", "[custom]", 1, "[now]", "[/behavior]",
        "[trigger]", "[on set action]", "[which]", "[passive]", "[checkup]", "[is index]", 37066, "[/is index]", "[/checkup]",
        "[do behavior]", "[checkup object]", 3, "[/trigger]",
        "[behavior]", "[dungeon symbol set]", LabDoorClose, 0, "[set visiblity]", 1, "[/behavior]");
}
