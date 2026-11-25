using System.Buffers.Binary;
using DfoServer.Game.Inventory.Models;

namespace DfoServer.Network.Parsers.Inventory;

internal static class ItemChangeRequests
{
    // ARAD 027B1327..027B139A：目标列表、目标槽、目标模板、Main 中的转换券槽。
    public static bool TryRead(ReadOnlySpan<byte> body, out ItemChangeRequest request)
    {
        request = default;
        if (body.Length != 9) return false;
        var list = (InventoryListType)body[0];
        short target = BinaryPrimitives.ReadInt16LittleEndian(body[1..]);
        int template = BinaryPrimitives.ReadInt32LittleEndian(body[3..]);
        short source = BinaryPrimitives.ReadInt16LittleEndian(body[7..]);
        if (!ItemChangeRequest.SupportsList(list) || target < 0 || template <= 0 || source < 0) return false;
        request = new(new(InventoryListType.Main, source), new(list, target), template);
        return true;
    }
}
