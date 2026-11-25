using System.Buffers.Binary;
using DfoServer.Game.Inventory.Models;

namespace DfoServer.Network.Builders.Inventory;

internal static class ItemChangePackets
{
    // 注册点 0237D16F，0235CD40 成功分支按列表和槽查找已经装入背包的产物。
    public static byte[] Changed(InventorySlot product)
    {
        byte[] body = [1, (byte)product.List, 0, 0];
        BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(2), product.Index);
        return body;
    }

    public static byte[] Rejected(ushort error)
    {
        byte[] body = new byte[3];
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), error);
        return body;
    }
}
