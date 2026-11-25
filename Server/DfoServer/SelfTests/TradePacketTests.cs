using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Network.Builders.Inventory;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class TradePacketTests
{
    public static void RunCore()
    {
        Bytes(TradePackets.Invite(1, 0x0001129c, 1792716988), Convert.FromHexString("0100019C120100BCB0DA6A"), "交易邀请包");
        Bytes(TradePackets.Accepted(2, 0x0001129c, 1792716992), Convert.FromHexString("0200019C12010000C0B0DA6A"), "交易接受包");
        Bytes(TradePackets.ResponseAck(1), Convert.FromHexString("0101000100"), "交易回应ACK");
        Bytes(TradePackets.State(1, 5), Convert.FromHexString("010005"), "交易锁定通知");
        Bytes(TradePackets.MoveAck(0, 9, 1, 4, 3), Convert.FromHexString("0100090001000000040300"), "放入物品ACK");
        Bytes(TradePackets.MoveAck(4, 3, 1, 0, 9), Convert.FromHexString("0104030001000000000900"), "取回物品ACK");
        Bytes(TradePackets.MoveAck(4, 0, 1111, 0, 0), Convert.FromHexString("0104000057040000000000"), "取回金币ACK");
        Bytes(InventoryPackets.MoveRejected(0, 4, 1), [0, 1, 0, 0, 4], "放入拒绝ACK保留两端列表，不让客户端越读");
        var item = TradePackets.ChangedItem(3, new ItemCore(27800, ItemKind.Equipment, 1) { Durability = 45 }, 1);
        That(item.Length == 123 && item.AsSpan(0, 12).SequenceEqual(Convert.FromHexString("0300986C0000FEC99A3B002D")) &&
            !item.AsSpan(12).ContainsAnyExcept((byte)0), "非堆叠装备保留既有预览、耐久和固定宽度");
        var stack = TradePackets.ChangedItem(3, new ItemCore(490712248, ItemKind.Consumable, 5) { Extension120 = 1 }, 2);
        That(stack.Length == 123 && stack.AsSpan(0, 10).SequenceEqual(Convert.FromHexString("0300B8AC3F1D02000000")) &&
            stack[120] == 1, "交易限次堆叠按报价量2预览，不发送库存总量5或装备标记，并保留原次数状态");
        var gold = TradePackets.ChangedGold(100);
        That(gold.Length == 123 && gold.AsSpan(0, 10).SequenceEqual(Convert.FromHexString("00000000000064000000")) &&
            !gold.AsSpan(10).ContainsAnyExcept((byte)0), "交易金币行编码金额");
        var removed = TradePackets.ClearedRow(3);
        That(removed.Length == 123 && removed.AsSpan(0, 6).SequenceEqual(Convert.FromHexString("0300FFFFFFFF")) &&
            !removed.AsSpan(6).ContainsAnyExcept((byte)0), "取回物品清除对方行");
        Bytes(TradePackets.Finish([(3, 9), (4, 10)]), Convert.FromHexString("02000300090004000A00"), "成交行目标槽");
        Bytes(TradePackets.Close(), [0, 0], "取消通知不含成交行");
    }
}
