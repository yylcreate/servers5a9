using System.Buffers.Binary;
using DfoServer.Game.Strongway2019;

namespace DfoServer.Network.Builders;

internal static class Strongway2019EventPackets
{
    // 原生01063CE0逐项消费u8 id、u8 claimed、u16 progress。
    internal static byte[] State(Strongway2019EventState state)
    {
        byte[] body = new byte[21];
        body[0] = 5;
        foreach (var row in state.Rows)
        {
            int offset = 1 + row.Id * 4;
            body[offset] = row.Id;
            body[offset + 1] = row.Claimed ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset + 2), row.Progress);
        }
        return body;
    }
    // 公共688回调先消费u32活动ID，成功后固定读取十个u32参数。
    internal static byte[] Ack(bool success, byte id)
    {
        byte[] body = new byte[success ? 45 : 7];
        body[0] = success ? (byte)1 : (byte)0;
        if (!success) BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), 0x13);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(success ? 1 : 3), 312);
        if (success)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(5), (uint)Strongway2019EventService.Reward(id));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(9), 1);
        }
        return body;
    }
}
