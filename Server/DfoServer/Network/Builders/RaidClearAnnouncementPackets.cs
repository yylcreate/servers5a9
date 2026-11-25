using System.Buffers.Binary;
using DfoServer.Game.Characters;
using DfoServer.Game.Raids;

namespace DfoServer.Network.Builders;

internal static class RaidClearAnnouncementPackets
{
    // 023A0330依次读取u32、两个i32长度ACP串、两个u8。03BE25F0要求字节数严格小于容量256。
    internal static byte[] Body(RaidKind kind, string teamName, string leaderName, bool guide)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentNullException.ThrowIfNull(teamName);
        ArgumentNullException.ThrowIfNull(leaderName);
        byte[] team = CharacterName.Encoding.GetBytes(teamName);
        byte[] leader = CharacterName.Encoding.GetBytes(leaderName);
        if (team.Length is < 1 or >= 256) throw new ArgumentOutOfRangeException(nameof(teamName));
        if (leader.Length is < 1 or >= 256) throw new ArgumentOutOfRangeException(nameof(leaderName));
        byte[] body = new byte[14 + team.Length + leader.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)kind);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), team.Length);
        team.CopyTo(body, 8);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8 + team.Length), leader.Length);
        leader.CopyTo(body, 12 + team.Length);
        body[^2] = guide ? (byte)1 : (byte)0;
        // 尾字节在匹配接收函数中未被使用，保留0，不把它解释为广播范围。
        return body;
    }
}
