using DfoServer.Game.Guild;

namespace DfoServer.Network.Builders;

internal static class GuildManagementPackets
{
    public static byte[] Error(ushort code) => [0, (byte)code, (byte)(code >> 8)];

    public static byte[] Invitation(GuildInvitation invite)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var state = invite.Guild;
        // ARAD.exe NOTI 147 (023DBE40) 构建 0xFA 公会邀请弹窗：共 14 字段，缺失末尾 5 字段会导致 Tier/Level 读取未初始化栈字节引发红叉与乱码。
        PacketEncoding.WriteString(writer, state.Guild.Name);
        PacketEncoding.WriteString(writer, invite.Inviter.Name);
        PacketEncoding.WriteString(writer, state.Promotion);
        writer.Write(invite.AttendanceCount); // 023DBED0 -> +0x8C（每周/今日出勤人数）
        writer.Write(state.Guild.MemberCount); // 023DBEE2 -> +0x84
        byte[] tags = Enumerable.Range(0, 7).Where(bit => (state.Tags & (1u << bit)) != 0).Select(bit => (byte)bit).ToArray();
        writer.Write(checked((byte)tags.Length));
        writer.Write(tags);
        writer.Write(state.Guild.Id); // 023DC1CD -> +0x00
        PacketEncoding.WriteString(writer, state.Guild.MasterName); // 023DC1DF -> +0x44
        writer.Write(0u); // 023DC1EB -> +0xA8（保留）
        writer.Write(invite.Ranking); // 023DC1FD -> +0xB0（正式月榜，无榜为0）
        writer.Write(state.Guild.CreatedAtUnix); // 023DC20F -> +0xB4（创建时间）
        writer.Write(checked((uint)Math.Max(invite.Capacity, state.Members.Length))); // 023DC221 -> +0x88（人数上限）
        writer.Write(state.Guild.Tier); // 023DC253 -> +0xB9（公会阶级 0..4）
        writer.Write(state.Guild.Level); // 023DC261 -> +0xB8（档内等级）
        return stream.ToArray();
    }

    public static byte[] InvitationResult(byte result, string name)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(result);
        if (result < 2) PacketEncoding.WriteString(writer, name);
        return stream.ToArray();
    }

    public static byte[] Departed(GuildManagementCommit commit)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(commit.Voluntary ? (byte)1 : (byte)2);
        PacketEncoding.WriteString(writer, commit.GuildName);
        writer.Write((byte)0);
        PacketEncoding.WriteString(writer, commit.Removed?.Name ?? "");
        return stream.ToArray();
    }
}
