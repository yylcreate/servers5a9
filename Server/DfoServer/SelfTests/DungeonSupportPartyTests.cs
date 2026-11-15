using System.Buffers.Binary;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Network.Builders;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class DungeonSupportPartyTests
{
    public static void RunCore()
    {
        DungeonPlannedMonster Companion(ushort key, int id) => new(0, key, id == 20900 ? 20903 : id == 36900 ? 36901 : id, 95, null)
        {
            IsFriendly = true, IsBlocking = false,
            AiCharacter = new(id, [id, 0, 0, 0, 0, 0], "[character]", "[normal]", "aicharacter/test.aic", 95)
        };
        var actors = new[] { Companion(103, 36900), Companion(101, 20900), Companion(102, 9986) };
        var members = DungeonSupportParty.Arrange([2], actors);
        That(members.Select(member => member.Slot).SequenceEqual(new byte[] { 0, 1, 3 }) &&
            members.Select(member => member.ObjectKey).SequenceEqual(new ushort[] { 101, 102, 103 }),
            "支援绑定实际对象key并保留非零真人槽位");
        for (int players = 1; players <= 4; ++players)
        {
            That(DungeonCompanion.EnabledRows(19, players).Length == 4 - players,
                "生成时支援数量与真人剩余队位一致");
            That(DungeonSupportParty.Arrange(Enumerable.Range(0, players).Select(slot => (byte)slot), actors).Length == 4 - players,
                "四人显示队伍不挤占真人");
        }
        foreach (byte[] invalid in new byte[][] { [], [4], [0, 0], [0, 1, 2, 3, 4] })
            Reject<ArgumentException>(() => DungeonSupportParty.Arrange(invalid, actors), "拒绝重复、空或越界真人名册");
        Reject<ArgumentException>(() => DungeonSupportParty.Arrange([0], [actors[0], actors[0]]), "拒绝重复支援对象key");
        Reject<ArgumentException>(() => DungeonSupportParty.Arrange([0], [actors[0] with { IsBlocking = true }]), "敌人不能占支援队位");
        foreach (int count in new[] { 0, 5 })
            Reject<ArgumentOutOfRangeException>(() => DungeonCompanion.EnabledRows(19, count), "生成拒绝非法真人人数");
        var map = new DungeonMap("map", new(1, 2), 3, "map/support-fixture.map");
        var maze = new DungeonMaze(0, 2, 3, "support-fixture", [map.Position], [map.Position], [map], []);
        var character = new Character(99, 0, "本人", 1, new(1, 0, 0, 0), null);
        var entry = new DungeonEntryPlan(character.Id, character.Revision, 103, 0, byte.MaxValue, 0, maze, map, map);
        var receipt = new FormalDungeonReceipt(character, 1, 1, entry,
            new(new(character.Id, 0, 0, Guid.NewGuid(), 1), SinglePlayerDungeonPhase.Loading, map, []),
            new(new(map, [], [], []), actors), 1234) { PartySlot = 2, SupportPlayerMask = 4, SupportMembers = members };
        byte[] wire = DungeonSupportPackets.Roster(receipt, 7);
        That(wire.Length == 68 && BinaryPrimitives.ReadUInt32LittleEndian(wire) == 0x31545053 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(4)) == 7 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(8)) == 103 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(12)) == 3 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(16)) == 1234 &&
            wire[20] == 1 && wire[21] == 2 && wire[22] == 3 && wire[23] == 4 &&
            BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(24)) == 99 && wire[26] == 2,
            "私有头绑定当前场景、地图、种子和本人队位");
        That(wire[32] == 0 && wire[33] == 4 && BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(36)) == 101 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(40)) == 20903 &&
            wire[44] == 1 && wire[45] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(52)) == 9986 &&
            wire[56] == 3 && wire[57] == 7, "逐位保留实际职业、演员key和变体，不伪造真人角色");
        foreach (var invalid in new[] { receipt with { SupportPlayerMask = 0 }, receipt with { PartySlot = 4 },
            receipt with { SupportPlayerMask = 5 }, receipt with { SupportMembers = [members[0], members[0]] } })
            Reject<InvalidDataException>(() => DungeonSupportPackets.Roster(invalid, 7), "编码拒绝缺本人、重复或覆盖真人的队位");
        Reject<InvalidDataException>(() => DungeonSupportPackets.Roster(receipt, 0), "无有效场景序号不发布");
        That(DungeonSupportPackets.Roster(receipt with { SupportMembers = [] }, 8).Length == 32,
            "空名册显式清理本次场景支援显示");
        if (Environment.GetEnvironmentVariable("DFO_SUPPORT_ROSTER_FIXTURE") is { Length: > 0 } path)
            File.WriteAllBytes(path, wire);
    }

    static void Reject<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { That(true, message); return; }
        throw new InvalidOperationException(message);
    }
}
