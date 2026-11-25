using static DfoServer.Testing.TestCheck;
using DfoServer.Network.Builders;
using DfoServer.Game.Auction;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;

namespace DfoServer;

// 服务开启与拍卖邮件原生提示的独立线格式预期。
internal static class AuctionNoticeTests
{
    public static void Run()
    {
        int checks = Count;
        Bytes(AuctionPackets.ServiceNotice(AuctionPackets.ServiceTypeZero), [0x00, 0x01], "183 serviceType0 body");
        Bytes(AuctionPackets.ServiceNotice(AuctionPackets.ServiceTypeOne), [0x01, 0x01], "183 serviceType1 body");
        Reject<InvalidDataException>(() => AuctionPackets.ServiceNotice(0x02), "183 未确认的 serviceType 拒绝");
        var core = new ItemCore(0x01020304, ItemKind.Material, 20) { EnchantCardId = 0x11223344 };
        foreach (byte mode in new byte[] { 0, 1 })
        foreach (var action in new[] { AuctionMailAction.Sold, AuctionMailAction.Bought, AuctionMailAction.Expired, AuctionMailAction.Cancelled })
        {
            byte[] expected = [mode, (byte)action, 4, 3, 2, 1, 1, 0, 0, 0, 0, 0];
            if (mode == 0) new byte[] { 0x44, 0x33, 0x22, 0x11 }.CopyTo(expected, 8);
            Bytes(AuctionPackets.MailAlarm(new(mode, action, core)), expected, "169模式/事件/物品/到达信号/名称来源");
        }
        Bytes(AuctionPackets.MailAlarm(new(0, AuctionMailAction.Bought, core with { Kind = ItemKind.Equipment })),
            [0, 2, 4, 3, 2, 1, 1, 0, 0, 0, 0, 0], "装备附魔不作为名称变体");
        Bytes(MailboxPackets.Alarm(), [1, 0], "99和169保留相同的既有到达信号");
        Reject<InvalidDataException>(() => AuctionPackets.MailAlarm(new(2, AuctionMailAction.Bought, core)), "未知窗口拒绝");
        Reject<InvalidDataException>(() => AuctionPackets.MailAlarm(new(0, (AuctionMailAction)4, core)), "未接入竞价事件拒绝");
        Console.WriteLine($"PASS {Count - checks} auction service notice assertions");
    }
}
