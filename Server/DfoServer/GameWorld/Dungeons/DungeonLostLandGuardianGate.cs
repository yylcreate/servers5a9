using PvfLib;
using static DfoServer.GameWorld.Dungeons.DungeonLostLandWarpRules;

namespace DfoServer.GameWorld.Dungeons;

internal static class DungeonLostLandGuardianGate
{
    const int GateId = 18185;
    const string MonsterRoot = "monster/newmonsters/event/lost_land/etc/kahil/";
    const string GateRoot = "passiveobject/actionobject/map/lostland/movemap/";
    const string GateObject = GateRoot + "move_gate.obj";
    const string BasicAction = GateRoot + "action/move_gate_basic.act";
    const string OpenAction = GateRoot + "action/gate_on.act";
    const string MoveAction = GateRoot + "action/gate_on_01.act";

    public static DungeonLostLandWarp? Read(DungeonRoomDefinition room, IReadOnlyDictionary<int, string> objects,
        Func<string, IReadOnlyList<PvfToken>> read, Func<int, string> resolve)
    {
        // 六个护卫分别写入一个返回方位，入口统一指向最终房。
        int index = (room.Map.Id, room.Map.Position) switch
        {
            (11219, { X: 7, Y: 8 }) => 1,
            (38045, { X: 2, Y: 9 }) => 2,
            (38000, { X: 6, Y: 1 }) => 3,
            (38062, { X: 1, Y: 2 }) => 4,
            (11232, { X: 1, Y: 1 }) => 5,
            (38047, { X: 6, Y: 9 }) => 6,
            _ => 0
        };
        if (index == 0 || objects.GetValueOrDefault(GateId) != GateObject) return null;
        int monsterId = index == 6 ? 69708 : 69699 + index;
        string suffix = index == 1 ? "" : (index - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string monsterPath = MonsterRoot + "kahil" + suffix + ".mob";
        string deathAction = MonsterRoot + "action/die" + suffix + ".act";
        if (room.Monsters.Count(row => row.MonsterId == monsterId && row.Path == monsterPath) != 1 ||
            !DeclaresDeathAction(read(monsterPath), resolve, "Action/Die" + suffix + ".act") ||
            !Match(read(deathAction), resolve,
                "[motion]", "[base ani]", null, "[/motion]",
                "[trigger]", "[frame]", 0, 0, "[do behavior]", "[me]", 0, "[/trigger]",
                "[behavior]", "[dungeon symbol set]", "LAST_TELEPORT", index,
                "[dungeon symbol set]", "LAST_KEY6", 1, "[/behavior]",
                "[trigger]", "[limit]", 1, "[frame]", 3, 3, "[do behavior]", "[me]", 1, "[/trigger]",
                "[behavior]", "[create passiveobject]", "[index]", GateId, "[particle filename]", null,
                "[level]", 1, "[pos]", 60, 0, 50, "[use my basepos]", "[/create passiveobject]", "[/behavior]"))
            return null;

        var obj = read(GateObject);
        if (Action(GateObject, DungeonCinematicLayerReturnRules.BasicAction(obj, resolve)) != BasicAction ||
            DungeonScriptedLayerReturnRules.OtherActions(obj, resolve) is not [var open, var move] ||
            Action(GateObject, open) != OpenAction || Action(GateObject, move) != MoveAction ||
            !Match(read(BasicAction), resolve,
                "[motion]", "[base ani]", null, "[/motion]", "[trigger]", "[which]", "[me]",
                "[checkup]", "[zpos]", "[<=]", 10, "[/checkup]", "[do behavior]", "[me]", 0, "[/trigger]",
                "[behavior]", "[set action]", "[custom]", 0, "[now]", "[/behavior]") ||
            !Match(read(OpenAction), resolve,
                "[motion]", "[base ani]", null, "[sub ani]", null, 0, 1, "[/sub ani]",
                "[sound]", "POTAL_OPEN", 5, "[/sound]", "[/motion]", "[trigger]", "[frame]", 10, 10,
                "[do behavior]", "[me]", 0, "[/trigger]", "[behavior]", "[set action]", "[custom]", 1, "[now]", "[/behavior]") ||
            !Match(read(MoveAction), resolve,
                "[motion]", "[base ani]", null, "[sub ani]", null, 0, -1, null, 0, 1, "[/sub ani]",
                "[sound]", "OB_WHIRLPOOL", 0, "[/sound]", "[/motion]",
                "[trigger]", "[which]", "[player]", "[checkup]", "[is in area]", "[pos]", 0, 0, 0,
                "[range]", 40, 40, 0, "[coordinate]", "RELATIVE", "[/is in area]", "[/checkup]",
                "[checked no]", "[>=]", 1, "[do behavior]", "[checkup object]", 0, "[/trigger]",
                "[behavior]", "[play sound]", "POTAL_MOVE", "[move map]", 7, 0, 446, 237, 0, "[/move map]", "[/behavior]"))
            return null;

        return new(-1, GateId, GateObject, MoveAction, new(7, 0), 446, 237)
        {
            RequiredDeadMonsterId = monsterId,
            SourceChain = [monsterPath, deathAction, GateObject, BasicAction, OpenAction, MoveAction]
        };
    }

    static bool DeclaresDeathAction(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve, string expected)
    {
        int matches = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Type != 3 ||
                !resolve(tokens[index].Value).Equals("[last action]", StringComparison.OrdinalIgnoreCase)) continue;
            if (index + 1 >= tokens.Count || tokens[index + 1].Type != 6 ||
                !resolve(tokens[index + 1].Value).Equals(expected, StringComparison.OrdinalIgnoreCase))
                return false;
            matches++;
        }
        return matches == 1;
    }
}
