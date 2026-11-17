using static DfoServer.Testing.TestCheck;
using System.Net;
using DfoServer.Development;
using DfoServer.Game.Characters;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;
using Microsoft.Data.Sqlite;

namespace DfoServer;

internal static partial class AuctionGoldConsignTests
{
    // 仅预置本回归涉及的三个台阶；真实资源及GM技能路径由下方资源回归另行核对。
    static GoldLimitCatalog CapRegressionLimits() => new("[gold limit from level]\n" + string.Join('\n',
        Enumerable.Range(0, 100).Select(level => $"{level} {(level == 0 ? 0 : level < 25 ? 100_000 : level < 30 ? 60_000_000 : level < 60 ? 100_000_000 : 400_000_000)}")) +
        "\n[/gold limit from level]");

    static TownCatalog CapRegressionTowns() => new(new Dictionary<(byte, byte), TownArea>(), Room, Room,
        new TownDock(0, [], []), [], new Dictionary<uint, uint[]>());

    // 复用现有GM资源执行入口，不另开PVF/服务进程；无资源定向组不冒称运行这条路径。
    public static void RunGoldCapGmRegression(CharacterProgressReset reset)
    {
        var limits = CapRegressionLimits();
        using var f = new Fixture(sellerGold: 200_010_000, buyerLevel: 1, buyerGold: 0, buyerCera: 20_000, goldLimits: limits);
        var session = new GameSession(f.Repository, CapRegressionTowns(), f.BuyerOwner);
        session.Select(f.Buyer.Slot, limits);
        session.MarkReady();
        string Level(int level) => DevelopmentGm.Execute(f.Repository, f.Owners,
            account => account == f.BuyerOwner.Account ? session : null,
            DevelopmentRequest.Parse($"level {f.Buyer.Name} {level}", f.BuyerOwner.Account), progress: reset);
        That(Level(30).StartsWith("OK", StringComparison.Ordinal) && session.Selected!.Level == 30 &&
            session.Selected.Inventory.GoldCarryLimit == 100_000, "真实在线GM升级保留低级选角时的carry来源");
        f.Buyer = session.Selected!;
        BuyBalance(f, RegisterBalance(f, 100));
        // 成交由领域夹具提交后重建同一角色快照；不重新选角，以保留低carry场景。
        That(Level(25).StartsWith("OK", StringComparison.Ordinal) && session.Selected!.Level == 25 &&
            session.Selected.Inventory.GoldCarryLimit == 100_000, "真实GM允许门槛内30降25，不强改等级或carry规则");
        uint id = Active(f);
        That(session.ClaimMail(f.Mailbox, [id]).Error == MailboxError.GoldCarryLimit,
            "GM降级后旧窗口100m本金封明确拒绝且不消费");
        var opened = session.OpenMailbox(f.Mailbox);
        That(opened.Page.Entries.Single(mail => mail.Id == id).Gold == 60_000_000 &&
            f.QueryLong("SELECT remaining_gold FROM auction_gold_deliveries") == 40_000_000,
            "真实GM下调后正常打开邮箱以原mail id恢复60m当前封和40m剩余");
        var claimed = session.ClaimMail(f.Mailbox, [id]);
        That(claimed.Accepted && session.Selected!.Inventory.Gold == 60_000_000 &&
            f.QueryLong("SELECT claimed_gold FROM auction_gold_deliveries") == 60_000_000,
            "真实GM路径恢复后按原领取事务发放可携带金额");
        Conserved(f);
    }

    static async Task BalanceGoldCapRecovery()
    {
        var limits = CapRegressionLimits();
        using var f = new Fixture(sellerGold: 200_020_000, buyerLevel: 30, buyerGold: 0, buyerCera: 40_000, goldLimits: limits);
        var first = RegisterBalance(f, 100);
        BuyBalance(f, first);
        var second = RegisterBalance(f, 100);
        BuyBalance(f, second);
        uint firstId = checked((uint)f.QueryLong($"SELECT active_mail_id FROM auction_gold_deliveries WHERE source_key='auction:item:{first.ListingId}'"));
        uint secondId = checked((uint)f.QueryLong($"SELECT active_mail_id FROM auction_gold_deliveries WHERE source_key='auction:item:{second.ListingId}'"));
        var before = f.Buyer;
        That(f.Mailbox.ChangeState(f.BuyerOwner, f.Buyer.Id, [firstId], 3, DateTimeOffset.FromUnixTimeSeconds(f.Now)).Accepted,
            "本金封可沿原入口保存，校正必须保留保存状态");
        That(f.Mailbox.PlanClaim(f.BuyerOwner, before, [firstId], DateTimeOffset.FromUnixTimeSeconds(f.Now), out var oldPlan) == MailboxError.None,
            "下调前冻结100m领取计划");
        var towns = CapRegressionTowns();
        var session = new GameSession(f.Repository, towns, f.BuyerOwner);
        session.Select(f.Buyer.Slot);
        session.MarkReady();
        var oldWindow = session.OpenMailbox(f.Mailbox);
        f.Buyer = session.UpdateProgress(new(CharacterProgressField.Level, f.BuyerOwner.Account, f.Buyer.Name, 25, 0));
        That(!session.CanPublishMailbox(oldWindow.Receipt, requireSnapshot: true), "同epoch内等级改变也不能发布旧本金金额列表");
        That(session.ClaimMail(f.Mailbox, [firstId]).Error == MailboxError.GoldCarryLimit &&
            f.QueryLong("SELECT sum(claimed_gold) FROM auction_gold_deliveries") == 0,
            "旧窗口遇真实进度下调时失败零消费，不自动局部领取");
        Reject<InvalidOperationException>(() => f.Repository.RebalanceAuctionGoldMails(f.BuyerOwner, before, 60_000_000, f.Now),
            "过期等级快照不能改写本金封");
        Reject<InvalidOperationException>(() => f.Repository.RebalanceAuctionGoldMails(f.BuyerOwner,
            f.Buyer with { Revision = checked(f.Buyer.Revision + 1) }, 60_000_000, f.Now), "角色revision不匹配不能改写本金封");
        Reject<InvalidOperationException>(() => f.Repository.RebalanceAuctionGoldMails(f.BuyerOwner,
            f.Buyer with { Inventory = f.Buyer.Inventory with { GoldCarryLimit = 500_000_000 } }, 60_000_000, f.Now),
            "已存carry来源不匹配不能改写本金封");
        var ordinary = f.Mailbox.Deliver(new("ordinary-cap-unchanged", new(f.Buyer.Id, f.BuyerOwner.Account, f.Buyer.Name, 0, 0, 25),
            "系统", "普通100m金币", 100_000_000, [], f.Now));
        f.Execute("CREATE TRIGGER fail_gold_rebalance BEFORE UPDATE OF pending_gold ON auction_gold_deliveries " +
            $"WHEN OLD.source_key='auction:item:{second.ListingId}' BEGIN SELECT RAISE(ABORT,'gold-rebalance'); END");
        string beforeFailure = AuctionBuyTests.Dump(f.Path);
        Reject<SqliteException>(() => session.OpenMailbox(f.Mailbox), "第二来源校正SQL失败整体回滚，禁止部分来源已校正");
        That(AuctionBuyTests.Dump(f.Path) == beforeFailure, "回滚保留两封原金额、正文、来源、版本及审计");
        f.Execute("DROP TRIGGER fail_gold_rebalance");

        var stats = new CharacterStatComputer(new CharacterCatalog(new Dictionary<byte, CharacterProfile>()));
        var pieces = new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]");
        var inventory = new InventoryProjection(stats, new TownProjection(towns, stats, null, pieces), pieces);
        var online = new OnlineSessionDirectory();
        var handler = new MailboxHandler(f.Mailbox, new MailboxProjection(f.Mailbox, online), inventory);
        var commands = new GameCommandRegistry();
        handler.Register(commands);
        commands.Seal();
        using var stop = new CancellationTokenSource();
        using var stream = new MemoryStream();
        var sent = new List<(ushort Opcode, byte[] Body, string Action)>();
        await using var sender = new GameConnectionSender(f.BuyerOwner, stream, stop, 0,
            (_, opcode, _, body, action) => sent.Add((opcode, body.ToArray(), action)));
        var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), f.BuyerOwner, session, sender);
        await commands.DispatchAsync(context, new Packet(1, (ushort)CmdPacketType.MAILBOX_OPEN, []));
        var opened = session.OpenMailbox(f.Mailbox);
        var corrected = opened.Page.Entries.Single(mail => mail.Id == firstId);
        That(corrected.Gold == 60_000_000 && corrected.State == 3 && corrected.Revision == 2 &&
            opened.Page.Entries.Single(mail => mail.Id == secondId).Gold == 60_000_000 &&
            opened.Page.Entries.Single(mail => mail.Id == ordinary.MailId).Gold == 100_000_000,
            "打开时仅校正新本金两封，保留原ID/状态，普通超额邮件完全不拆");
        That(f.Mailbox.PlanClaim(f.BuyerOwner, session.Selected!, [ordinary.MailId], DateTimeOffset.FromUnixTimeSeconds(f.Now), out _) == MailboxError.GoldCarryLimit,
            "普通100m邮件仍整封超限拒绝，不借来源校正偷偷部分领取");
        That(sent.Count >= 2 && sent[0].Opcode == (ushort)CmdPacketType.MAILBOX_OPEN && sent[0].Body[0] == 1 &&
            sent.Skip(1).All(packet => packet.Opcode == (ushort)NotiPacketType.MAILBOX_MAIL_LIST) &&
            sent.Skip(1).Select(packet => Convert.ToHexString(packet.Body)).SequenceEqual(
                MailboxPackets.List(opened.Page, f.Now).Select(Convert.ToHexString)),
            "真实打开命令在校正提交后先ACK96再原完整97，列表发送实际60m金额");
        string stable = AuctionBuyTests.Dump(f.Path);
        _ = session.OpenMailbox(f.Mailbox);
        That(AuctionBuyTests.Dump(f.Path) == stable, "重复打开不增加版本、审计或重分封");
        That(f.Mailbox.Claim(f.BuyerOwner, before, oldPlan!).Error != MailboxError.None,
            "校正后旧大额领取计划不能重放");
        Reject<InvalidOperationException>(() => f.Repository.RebalanceAuctionGoldMails(f.SellerOwner, session.Selected!, 1, f.Now),
            "其他账号不能校正收件人的本金来源");
        byte[] extract = new byte[12];
        BitConverter.GetBytes(2).CopyTo(extract, 0);
        BitConverter.GetBytes(firstId).CopyTo(extract, 4);
        BitConverter.GetBytes(secondId).CopyTo(extract, 8);
        sent.Clear();
        await commands.DispatchAsync(context, new Packet(1, (ushort)CmdPacketType.MAILBOX_EXTRACT_ITEM, extract));
        That(sent[0].Opcode == (ushort)CmdPacketType.MAILBOX_EXTRACT_ITEM &&
            sent[0].Body.SequenceEqual(MailboxPackets.Extract([new(firstId, firstId), new(secondId, secondId, MailboxError.GoldCarryLimit)])),
            "恢复后的两来源批量ACK95仍回原ID，成功前缀及首个失败项正确");
        That(sent.All(packet => packet.Opcode != (ushort)NotiPacketType.MAILBOX_MAIL_LIST) &&
            session.Selected!.Inventory.Gold == 60_000_000 &&
            f.QueryLong($"SELECT claimed_gold FROM auction_gold_deliveries WHERE source_key='auction:item:{first.ListingId}'") == 60_000_000 &&
            f.QueryLong($"SELECT active_mail_id FROM auction_gold_deliveries WHERE source_key='auction:item:{second.ListingId}'") == secondId,
            "领取后不发清空97，不把新续封或失败后缀加入同次消费");
        session.ReturnToRoster();
        session.Select(f.Buyer.Slot);
        session.MarkReady();
        That(!session.CanPublishMailbox(opened.Receipt), "旧epoch的恢复列表不能发布给新选角");
        using var replacement = f.Owners.Acquire(f.BuyerOwner.Account, () => { });
        Reject<InvalidOperationException>(() => f.Repository.RebalanceAuctionGoldMails(f.BuyerOwner, session.Selected!, 1, f.Now),
            "旧generation不能校正新owner的本金");
        Conserved(f);
    }
}
