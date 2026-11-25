using static DfoServer.Testing.TestCheck;
using System.Net;
using DfoServer.Development.Auction;
using DfoServer.Game.Auction;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Channels;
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
    static AuctionListing RegisterBalance(Fixture f, int count = 1, int price = 200)
    {
        var decision = f.Service.PlanRegister(f.Seller, new(1, 0, 0, GoldTicket, count, -1, price, 0, 12), f.Now);
        That(decision.Options is not null, "余额来源无需实体券即可规划，mode1偏移20为0");
        var result = f.Service.Register(f.SellerOwner, f.Seller, decision.Options!);
        f.Seller = result.Character!;
        int id = checked((int)f.QueryLong("SELECT max(listing_id) FROM auction_listings"));
        return f.Service.FindListing(id)!;
    }

    static byte[] GoldBody(AuctionListing listing, bool extra = false)
    {
        var body = new byte[extra ? 17 : 13]; body[0] = 1;
        BitConverter.GetBytes(checked(listing.BuyoutPrice * listing.ItemCount)).CopyTo(body, 1);
        BitConverter.GetBytes(listing.ListingId).CopyTo(body, 5);
        BitConverter.GetBytes(checked((uint)listing.ExpiresAtUnix)).CopyTo(body, 9);
        if (extra) BitConverter.GetBytes(listing.ItemTemplateId).CopyTo(body, 13);
        return body;
    }
    static AuctionGoldBuyRequest GoldRequest(AuctionListing listing, bool extra = false) => AuctionGoldBuyRequest.Parse(GoldBody(listing, extra));

    static AuctionBuyPlan BuyBalance(Fixture f, AuctionListing listing)
    {
        var decision = f.Service.PlanBuyGold(f.Buyer, listing, GoldRequest(listing), f.Now);
        That(decision.Options is not null, "13B金市购买按来源和Cera余额规划");
        var result = f.Service.Buy(f.BuyerOwner, f.Buyer, decision.Options!);
        That(result.Error == AuctionBuyError.None && result.Character is not null, "本金与Cera在同一事务成交");
        f.Buyer = result.Character!;
        return decision.Options!;
    }

    static uint Active(Fixture f) => checked((uint)f.QueryLong("SELECT active_mail_id FROM auction_gold_deliveries WHERE active_mail_id IS NOT NULL ORDER BY source_key LIMIT 1"));
    static void Conserved(Fixture f) => That(f.QueryLong("SELECT count(*) FROM auction_gold_deliveries WHERE total_gold<>claimed_gold+pending_gold+remaining_gold+voided_gold") == 0,
        "本金来源守恒：已领+当前封+待续发+销毁=原本金");

    static void BalanceGold()
    {
        using var f = new Fixture(sellerGold: 3_000_000, buyerGold: 0, buyerCera: 400);
        var listing = RegisterBalance(f);
        That(listing.IsGoldConsignment && listing.DepositGold == 10_000 && f.Seller.Inventory.Gold == 1_990_000 &&
            f.Seller.Inventory.Items.Single(item => item.Core.ItemId == GoldTicket).Core.Count == 2,
            "上架扣本金100万及实收押金，背包实体券保留原数");
        That(f.Service.Search(new(0, null, 0), null, f.Now, true).Listings.Single().ListingId == listing.ListingId &&
            f.Service.Search(new(0, null, 0), null, f.Now).Listings.All(row => row.IsEntityListing), "来源及币种隔离窗口，模板不决定来源");
        That(f.Service.ResolveAverageKey(GoldTicket, f.Now, true).Key == 200 &&
            f.Service.ResolveAverageKey(OtherTicket, f.Now, true).Key == 40_000, "金市参考为每百万200Cera，不取商店价1");
        That(f.Service.PlanBuy(f.Buyer, listing, new(0, 200, listing.ListingId, checked((uint)listing.ExpiresAtUnix), GoldTicket), f.Now).Options is null &&
            f.Service.PlanBuyApiece(f.Buyer, listing, new(200, 1, listing.ListingId, checked((uint)listing.ExpiresAtUnix), GoldTicket), f.Now).Options is null,
            "普通185/334不能购买新本金来源");
        var tokensOnly = f.Buyer with { Inventory = CurrencyWallet.Set(CurrencyWallet.Set(f.Buyer.Inventory, CurrencyKind.Cera, 0), CurrencyKind.TokenCera, 10_000) };
        That(f.Service.PlanBuyGold(tokensOnly, listing, GoldRequest(listing), f.Now).Error == AuctionBuyError.InsufficientGold,
            "TokenCera不能替代Cera支付");
        That(f.Service.PlanBuyGold(f.Buyer, listing, GoldRequest(listing, true) with { ExtraRaw = 10400 }, f.Now).Error == AuctionBuyError.TemplateMismatch,
            "17B可选原始尾字段核对模板，不推导来源");
        var buyerBefore = f.Buyer;
        var plan = BuyBalance(f, listing);
        That(plan.SellerProceeds == 190, "新本金无券按5%结算卖方Token收益");
        That(CurrencyWallet.Get(f.Buyer.Inventory, CurrencyKind.Cera) == 200 && f.Buyer.Inventory.Gold == 0 &&
            f.QueryLong("SELECT sum(gold) FROM mailbox_messages WHERE recipient_id=" + f.Seller.Id) == 10_000 &&
            f.QueryLong("SELECT count(*) FROM mailbox_attachments WHERE claimed=0") == 1,
            "买方只扣Cera，本金走Gold邮件；卖方代币券与实收押金按原生规则分封");
        That(f.Service.Buy(f.BuyerOwner, buyerBefore, plan).Error == AuctionBuyError.RaceLost &&
            f.QueryLong("SELECT count(*) FROM auction_gold_deliveries") == 1, "旧成交计划重放不双扣、不双发来源");
        Conserved(f);
        That(AuctionPackets.BuySuccess(1).SequenceEqual<byte>([1, 1]) && AuctionPackets.RegisterSuccess(1).SequenceEqual<byte>([1, 1]) &&
            AuctionPackets.CancelSuccess(1).SequenceEqual<byte>([1, 1]), "金市成功ACK回显mode1，普通默认mode0保持");
        Reject<InvalidDataException>(() => AuctionGoldBuyRequest.Parse(new byte[30]), "不把普通30B伪装金市正文");
        GoldTransport(f, RegisterBalance(f)).GetAwaiter().GetResult();
    }

    static void BalanceGoldContinuation()
    {
        using var f = new Fixture(sellerGold: int.MaxValue, buyerLevel: 1, buyerGold: 0, buyerCera: 500_000);
        var listing = RegisterBalance(f, 2147);
        BuyBalance(f, listing);
        That(f.QueryLong("SELECT total_gold FROM auction_gold_deliveries") == 2_147_000_000 &&
            f.QueryLong("SELECT pending_gold FROM auction_gold_deliveries") == 100_000 &&
            f.QueryLong("SELECT count(*) FROM mailbox_messages WHERE recipient_id=" + f.Buyer.Id) == 1,
            "最大可用余额低级买方只投一封，未一次预建21470封");
        uint first = Active(f);
        That(f.Mailbox.PlanClaim(f.BuyerOwner, f.Buyer, [first], DateTimeOffset.FromUnixTimeSeconds(f.Now), out var claim) == MailboxError.None,
            "低级买方可领取当前10万本金");
        f.Execute("CREATE TRIGGER fail_gold_next BEFORE INSERT ON mailbox_messages WHEN NEW.recipient_id=" + f.Buyer.Id +
            " BEGIN SELECT RAISE(ABORT,'gold-continuation-failure'); END");
        Reject<SqliteException>(() => f.Mailbox.Claim(f.BuyerOwner, f.Buyer, claim!), "续封失败原领取、来源、审计整体回滚");
        That(f.Gold(f.Buyer.Id) == 0 && Active(f) == first && f.QueryLong("SELECT claimed_gold FROM auction_gold_deliveries") == 0,
            "SQL失败不丢额、不把当前封标已领");
        f.Execute("DROP TRIGGER fail_gold_next");
        var result = f.Mailbox.Claim(f.BuyerOwner, f.Buyer, claim!);
        That(result.Accepted && result.Recipient?.Id == f.Buyer.Id, "成功提交产生续封到达提醒");
        f.Buyer = result.Character!;
        uint second = Active(f);
        That(second != first && f.Buyer.Inventory.Gold == 100_000 && f.QueryLong("SELECT claimed_gold FROM auction_gold_deliveries") == 100_000 &&
            f.QueryLong("SELECT count(*) FROM mailbox_messages WHERE recipient_id=" + f.Buyer.Id) == 2, "一次仅续发一封，不把新封加入旧批次");
        That(f.Mailbox.Claim(f.BuyerOwner, f.Buyer, claim!).Error == MailboxError.MailMissing, "陈旧领取回放拒绝，来源不再前进");
        That(f.Mailbox.PlanClaim(f.BuyerOwner, f.Buyer, [second], DateTimeOffset.FromUnixTimeSeconds(f.Now), out _) == MailboxError.GoldCarryLimit &&
            Active(f) == second, "当前金币已满不消费本封与剩余来源");
        var ordinary = f.Repository.DeliverMail(new("ordinary-over-limit", f.Repository.FindMailRecipient(f.Buyer.Name)!, "系统", "普通单封保持原额", 200_000, [], f.Now));
        That(f.Mailbox.PlanClaim(f.BuyerOwner, f.Buyer, [ordinary.MailId], DateTimeOffset.FromUnixTimeSeconds(f.Now), out _) == MailboxError.GoldCarryLimit &&
            f.QueryLong("SELECT gold FROM mailbox_messages WHERE delivery_key='ordinary-over-limit'") == 200_000,
            "普通单封超携带上限不拆、不消费，专用续封不改变普通规则");
        var expanded = new InventoryPlan(f.Buyer.Inventory, f.Buyer.Inventory with { Gold = 0, GoldCarryLimit = 500_000_000 }, "gm_gold", new(f.Buyer));
        f.Buyer = f.Repository.CommitInventory(f.BuyerOwner, f.Buyer, expanded);
        That(f.Mailbox.PlanClaim(f.BuyerOwner, f.Buyer, [second], DateTimeOffset.FromUnixTimeSeconds(f.Now), out var next) == MailboxError.None,
            "扩展变化后按新快照规划");
        f.Buyer = f.Mailbox.Claim(f.BuyerOwner, f.Buyer, next!).Character!;
        That(f.QueryLong("SELECT pending_gold FROM auction_gold_deliveries") == 500_000_000, "续封采用本次实际携带上限，不沿用旧10万");
        uint active = Active(f);
        That(f.Repository.ChangeMailState(f.BuyerOwner, f.Buyer.Id, [active], 0, f.Now).Error == MailboxError.UnclaimedAssets,
            "普通删除不能让剩余本金失去入口");
        f.Repository.ForceDeleteMails(f.BuyerOwner, f.Buyer.Id, [active], f.Now);
        That(f.QueryLong("SELECT count(*) FROM auction_gold_deliveries WHERE active_mail_id IS NOT NULL") == 0 &&
            f.QueryLong("SELECT voided_gold FROM auction_gold_deliveries") == 2_146_800_000, "GM强删同事务终结当前封及全部剩余，销毁额有账可查");
        Conserved(f);
    }

    static async Task GoldTransport(Fixture f, AuctionListing listing)
    {
        f.Execute($"INSERT INTO account_wallets(account,premium_contracts) VALUES('gold-seller','{{\"29\":{f.Now + 3600}}}')");
        That(f.Service.PlanBuyGold(f.Buyer, listing, GoldRequest(listing, true), f.Now).Options?.SellerProceeds == 194,
            "新本金持类型29优惠券按3%结算，买方仍只付200Cera");
        var towns = new TownCatalog(new Dictionary<(byte, byte), TownArea>(), Room, Room, new TownDock(0, [], []), [], new Dictionary<uint, uint[]>());
        var stats = new CharacterStatComputer(new CharacterCatalog(new Dictionary<byte, CharacterProfile>()));
        var pieces = new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]");
        var projection = new InventoryProjection(stats, new TownProjection(towns, stats, null, pieces), pieces);
        using var log = new ServerLog(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f.Path)!, "TransportLogs"));
        var off = AuctionProbe.Parse("off");
        var handler = new AuctionHandler(f.Catalog, f.Service, projection, () => off.NextSearch(), () => off.NextAverage(),
            panel => off.NextMyList(panel), log, new OnlineSessionDirectory());
        var commands = new GameCommandRegistry(); handler.Register(commands); commands.Seal();
        var session = new GameSession(f.Repository, towns, f.BuyerOwner); session.Select(f.Buyer.Slot); session.MarkReady();
        var alarms = new List<MailboxReceipt>();
        session.MailboxArrived = alarms.Add;
        // 本金金额来自券模板与数量，历史坏条目不能在成交提交后破坏提示与ACK。
        f.Execute("UPDATE auction_listings SET item_entry=X'00' WHERE listing_id=" + listing.ListingId);
        using var stop = new CancellationTokenSource(); using var stream = new MemoryStream();
        var sent = new List<(ushort Opcode, byte[] Body, string Action)>();
        await using var sender = new GameConnectionSender(f.BuyerOwner, stream, stop, 0,
            (_, opcode, _, body, action) => sent.Add((opcode, body.ToArray(), action)));
        var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), f.BuyerOwner, session, sender,
            channel: new ChannelIdentity(7, 10));
        await commands.DispatchAsync(context, new Packet(1, 185, GoldBody(listing, extra: true)));
        int ack = sent.FindIndex(packet => packet.Opcode == 185 && packet.Body.SequenceEqual<byte>([1, 1]));
        int wallet = sent.FindIndex(packet => packet.Opcode == 53 && packet.Action == "currency_committed_delta");
        That(ack >= 0 && wallet > ack && CurrencyWallet.Get(session.Selected!.Inventory, CurrencyKind.Cera) == 0 &&
            session.Selected.Inventory.Gold == 0, "真实命令表17B金市成交先ACK mode1，再NOTI53权威Cera钱包");
        That(sent.All(packet => packet.Opcode != 13 && packet.Opcode != 14), "Cera购买不发伪造金币/背包变化槽");
        That(alarms.Count == 1 && alarms[0].AuctionNotice is { Mode: 1, Action: AuctionMailAction.Bought } &&
            alarms[0].AuctionNotice!.Item.ItemId == GoldTicket, "本金购买提醒按mode1显示券名，不解析坏实体快照");
        sent.Clear();
        await commands.DispatchAsync(context, new Packet(1, 185, GoldBody(listing)));
        string text = "金币寄售中不存在该物品。";
        byte[] encoded = System.Text.Encoding.GetEncoding(936).GetBytes(text);
        That(sent.Count == 2 && sent[0].Opcode == 185 && sent[0].Body.SequenceEqual<byte>([0, 0x7e, 0]) &&
            sent[1].Opcode == 502 && sent[1].Body[0] == 0 && BitConverter.ToInt32(sent[1].Body, 1) == encoded.Length &&
            sent[1].Body.AsSpan(5).SequenceEqual(encoded) && alarms.Count == 1,
            "重复金市购买先失败ACK再独立信息窗，正文区分市场、不重复发邮件提醒");
    }

    static void BalanceGoldMigration()
    {
        using var f = new Fixture();
        f.Register(GoldTicket, 121, 800_000);
        int legacy = checked((int)f.QueryLong("SELECT max(listing_id) FROM auction_listings"));
        var before = f.Service.FindListing(legacy)!;
        // 以当前无本金来源夹具精确还原212新增列之前的形状；不复制另一套完整建库SQL。
        f.Execute("DROP INDEX auction_gold_deliveries_recipient; DROP TABLE auction_gold_deliveries; " +
            "ALTER TABLE auction_listings DROP COLUMN price_currency; ALTER TABLE auction_listings DROP COLUMN custody_source; PRAGMA user_version=212");
        var upgraded = new DfoServer.Persistence.CharacterRepository(f.Path);
        var after = upgraded.LoadListing(legacy)!;
        That(after.IsEntityListing && after.ItemTemplateId == before.ItemTemplateId && after.ItemCount == before.ItemCount &&
            after.ItemEntry.SequenceEqual(before.ItemEntry) && after.StartingPrice == before.StartingPrice && after.BuyoutPrice == before.BuyoutPrice &&
            after.DepositGold == before.DepositGold && after.State == before.State && after.ExpiresAtUnix == before.ExpiresAtUnix,
            "212升级保留旧实体券全部原值，不转换币种、不隐藏、不关单");
        f.Execute("ALTER TABLE auction_gold_deliveries ADD COLUMN unknown_state INTEGER");
        Reject<InvalidDataException>(() => new DfoServer.Persistence.CharacterRepository(f.Path), "完整结构核对拒绝未知本金表形状");
    }

    static void BalanceGoldRecovery()
    {
        using var f = new Fixture(sellerGold: 10_000_000, buyerLevel: 1, buyerGold: 0, buyerCera: 2_000);
        var cancelled = RegisterBalance(f);
        var cancel = f.Service.PlanCancel(f.Seller, cancelled,
            new(1, cancelled.ListingId, checked((uint)cancelled.ExpiresAtUnix)), f.Now);
        That(cancel.Options?.Mail.PrincipalGold == 1_010_000 && cancel.Options.Mail.Items.IsEmpty,
            "新本金取消退真实本金和实收押金，不铸实体券");
        var result = f.Service.Cancel(f.SellerOwner, f.Seller, cancel.Options!);
        That(result.Error == AuctionCancelError.None && f.Service.Cancel(f.SellerOwner, f.Seller, cancel.Options!).Error == AuctionCancelError.AlreadyInactive,
            "取消与延续来源同事务，重放不重复退回");
        var expiry = RegisterBalance(f);
        f.Execute($"UPDATE auction_listings SET posted_at_unix={f.Now - 120},expires_at_unix={f.Now - 60} WHERE listing_id={expiry.ListingId}");
        var plan = f.Service.PlanExpire(f.Seller, f.Now);
        That(plan.Rows.Single().Mail.PrincipalGold == 1_010_000, "到期按实收本金及押金规划延续来源");
        string expectedText = $"- 上架期限已过 -\n您上架的[{AuctionGoldTickets.All.Single(ticket => ticket.ItemId == GoldTicket).Name}]已过上架期限。";
        That(plan.Rows.Single().Mail.Text == expectedText, "本金到期邮件使用固定两行正文和券名");
        f.Execute("UPDATE auction_listings SET deposit_gold=0 WHERE listing_id=" + expiry.ListingId);
        That(f.Service.SettleExpired(f.SellerOwner, f.Seller, plan).SettledCount == 0, "旧押金/来源内容变化时到期计划不能退款");
        var fresh = f.Service.PlanExpire(f.Seller, f.Now);
        That(f.Service.SettleExpired(f.SellerOwner, f.Seller, fresh).SettledCount == 1 &&
            f.QueryLong("SELECT total_gold FROM auction_gold_deliveries WHERE source_key='auction:return:" + expiry.ListingId + "'") == 1_000_000,
            "新计划只退该行实收本金，零押金不造钱");
        var returned = f.Repository.LoadMailbox(f.SellerOwner, f.Seller.Id, f.Now).Entries
            .Single(mail => mail.Text == expectedText);
        That(returned.SenderName == "金币寄售" && returned.Gold == 1_000_000, "本金到期正文与系统发件人原样落库");
        var first = RegisterBalance(f);
        BuyBalance(f, first);
        var second = RegisterBalance(f);
        BuyBalance(f, second);
        uint firstMail = checked((uint)f.QueryLong("SELECT active_mail_id FROM auction_gold_deliveries WHERE source_key='auction:item:" + first.ListingId + "'"));
        uint secondMail = checked((uint)f.QueryLong("SELECT active_mail_id FROM auction_gold_deliveries WHERE source_key='auction:item:" + second.ListingId + "'"));
        That(f.Mailbox.PlanClaim(f.BuyerOwner, f.Buyer, [firstMail, secondMail], DateTimeOffset.FromUnixTimeSeconds(f.Now), out var prefix) == MailboxError.None &&
            prefix!.Results.Count(change => change.Error == MailboxError.None) == 1 && prefix.Results.Last().Error == MailboxError.GoldCarryLimit,
            "两个来源超容量时沿用原冻结安全前缀，后缀仍保留");
        f.Buyer = f.Mailbox.Claim(f.BuyerOwner, f.Buyer, prefix!).Character!;
        That(f.QueryLong("SELECT claimed_gold FROM auction_gold_deliveries WHERE source_key='auction:item:" + first.ListingId + "'") == 100_000 &&
            f.QueryLong("SELECT claimed_gold FROM auction_gold_deliveries WHERE source_key='auction:item:" + second.ListingId + "'") == 0 &&
            f.QueryLong("SELECT active_mail_id FROM auction_gold_deliveries WHERE source_key='auction:item:" + second.ListingId + "'") == secondMail,
            "仅成功前缀来源续封，未领来源的金额及入口保持");
        f.Repository.Delete(f.BuyerOwner, f.Repository.LoadDeletionTarget(f.BuyerOwner, f.Buyer.Slot));
        That(f.QueryLong("SELECT count(*) FROM auction_gold_deliveries WHERE recipient_id=" + f.Buyer.Id) == 0 &&
            f.QueryLong("SELECT count(*) FROM mailbox_messages WHERE recipient_id=" + f.Buyer.Id) == 0,
            "删角同事务清理当前封及待续发来源，不保留悬挂本金");
        f.Repository.RebalanceAuctionGoldMails(f.SellerOwner, f.Seller, 100_000, f.Now);
        var adjusted = f.Repository.LoadMailbox(f.SellerOwner, f.Seller.Id, f.Now).Entries.Single(mail => mail.Id == returned.Id);
        That(adjusted.Text == expectedText && adjusted.Gold == 100_000, "到期本金上限校正保留固定正文");
        f.Seller = f.Repository.CommitInventory(f.SellerOwner, f.Seller,
            new(f.Seller.Inventory, f.Seller.Inventory with { Gold = 0 }, "gm_gold", new(f.Seller)));
        That(f.Mailbox.PlanClaim(f.SellerOwner, f.Seller, [returned.Id], DateTimeOffset.FromUnixTimeSeconds(f.Now), out var returnedClaim) == MailboxError.None,
            "到期本金校正后的当前封可领取");
        f.Seller = f.Mailbox.Claim(f.SellerOwner, f.Seller, returnedClaim!).Character!;
        uint continuedId = checked((uint)f.QueryLong("SELECT active_mail_id FROM auction_gold_deliveries WHERE source_key='auction:return:" + expiry.ListingId + "'"));
        That(continuedId != returned.Id && f.Repository.LoadMailbox(f.SellerOwner, f.Seller.Id, f.Now).Entries
            .Single(mail => mail.Id == continuedId).Text == expectedText, "到期本金续封仍保持固定正文");
        Conserved(f);
    }
}
