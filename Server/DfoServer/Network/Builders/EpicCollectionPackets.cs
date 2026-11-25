using System.Buffers.Binary;
using System.Collections.Immutable;
using DfoServer.GameWorld.Items;

namespace DfoServer.Network.Builders;

internal static class EpicCollectionPackets
{
    internal const string Title = "EPIC_BOX/1";
    internal const int EntriesPerPacket = 90;

    internal static IEnumerable<byte[]> Gallery(EpicCollectionCatalog catalog, ImmutableSortedSet<int> owned,
        ushort characterId, long epoch, string nonce)
    {
        int partCount = (catalog.Entries.Length + EntriesPerPacket - 1) / EntriesPerPacket;
        for (int part = 0; part < partCount; part++)
        {
            int offset = part * EntriesPerPacket;
            int count = Math.Min(EntriesPerPacket, catalog.Entries.Length - offset);
            byte[] entries = new byte[count * sizeof(uint)];
            for (int index = 0; index < count; index++)
            {
                int id = catalog.Entries[offset + index].ItemId;
                uint encoded = (uint)id | (owned.Contains(id) ? 0x80000000u : 0);
                BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(index * sizeof(uint)), encoded);
            }
            string body = FormattableString.Invariant($"{nonce}|{characterId}|{epoch}|{owned.Count}|{part}|{partCount}|{Convert.ToBase64String(entries)}");
            var packet = ServerNoticePackets.Build(Title, body, out bool truncated);
            if (truncated)
                throw new InvalidDataException("史诗收集箱目录消息超限");
            yield return packet;
        }
    }
}
