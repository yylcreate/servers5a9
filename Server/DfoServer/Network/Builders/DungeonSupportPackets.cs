using DfoServer.Game.Dungeons;

namespace DfoServer.Network.Builders;

// SPT1只投影本局支援的实际对象身份；不创建在线成员、UDP端点或加载屏障。
internal static class DungeonSupportPackets
{
    public const ushort Opcode = 0x7FF4;
    public const uint Magic = 0x31545053;
    public const int HeaderLength = 32, RowLength = 12;

    public static byte[] Awakening(FormalDungeonReceipt receipt, uint serial, byte awakening, uint sequence)
    {
        if (awakening is not (1 or 2) || sequence == 0)
            throw new ArgumentOutOfRangeException(nameof(awakening));
        byte[] body = Roster(receipt with { SupportMembers = [] }, serial);
        body[27] = awakening;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(28), sequence);
        return body;
    }

    public static byte[] Roster(FormalDungeonReceipt receipt, uint serial)
    {
        if (serial == 0 || receipt.Entry.DungeonId == 0 || receipt.Snapshot.CurrentMap.Id <= 0 ||
            receipt.PartySlot >= 4 || receipt.SupportPlayerMask is 0 or > 15 ||
            (receipt.SupportPlayerMask & 1 << receipt.PartySlot) == 0 || receipt.SupportMembers.Length > 3)
            throw new InvalidDataException("支援名册缺少实际场景或本人队位");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(serial);
        writer.Write(receipt.Entry.DungeonId);
        writer.Write(checked((uint)receipt.Snapshot.CurrentMap.Id));
        writer.Write(receipt.MapSeed);
        writer.Write(checked((byte)receipt.Snapshot.CurrentMap.Position.X));
        writer.Write(checked((byte)receipt.Snapshot.CurrentMap.Position.Y));
        writer.Write(checked((byte)receipt.SupportMembers.Length));
        writer.Write(receipt.SupportPlayerMask);
        writer.Write(receipt.Character.Id);
        writer.Write(receipt.PartySlot);
        writer.Write((byte)0);
        writer.Write(0u);
        int occupied = receipt.SupportPlayerMask;
        var keys = new HashSet<ushort>();
        foreach (var member in receipt.SupportMembers)
        {
            if (member.Slot >= 4 || (occupied & 1 << member.Slot) != 0 ||
                !DungeonSupportParty.IsCompanion(member.Actor) || !keys.Add(member.ObjectKey) || member.ObjectKey == 0)
                throw new InvalidDataException("支援对象或队位重复");
            occupied |= 1 << member.Slot;
            writer.Write(member.Slot);
            writer.Write(member.BaseId switch
            {
                DungeonCompanion.WangFuguiId => (byte)4,
                DungeonCompanion.GuangbingId => (byte)1,
                DungeonCompanion.FemaleCrusaderId => (byte)14,
                DungeonCompanion.EnchantressId => (byte)3,
                DungeonCompanion.NenEmperorId => (byte)7,
                _ => throw new InvalidDataException("支援职业未注册")
            });
            if (member.Source is { } source && (source.Character.Id == receipt.Character.Id ||
                source.AiKind != AccountSupportCharacter.AiFor(source.Character.Job, source.Character.GrowType) ||
                DungeonCompanion.BaseId(source.AiKind) != member.BaseId))
                throw new InvalidDataException("账号支援来源与本局实际演员不一致");
            writer.Write(member.Source is null ? (byte)0 : (byte)1);
            writer.Write((byte)0);
            writer.Write(member.ObjectKey);
            writer.Write(member.Source?.Character.Id ?? (ushort)0);
            writer.Write(checked((uint)member.Actor.MonsterId));
        }
        return stream.ToArray();
    }
}
