using static DfoServer.Testing.TestCheck;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auction;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;

namespace DfoServer;

/// <summary>
/// CMD 184 `AUCTION_REGIST_CANCEL`（取消上架）：请求解析、应答字节、业务校验、**同事务**提交与回滚，
/// 以及挂牌条目快照到托管核心的往返一致性。
///
/// 五组：
///   1. <see cref="Parsing"/>：实测样本逐字段、长度不足 9B 逐个长度拒绝、尾部字节容错；
///   2. <see cref="Wire"/>：`flag + mode(0)` 成功、`flag + errcode` 失败、白名单外的码拒发，
///      以及「每个领域错误都能映射到白名单码」；
///   3. <see cref="Snapshot"/>：`ItemEntrySnapshot` ↔ `ItemCoreFromEntry` 对全字段核心往返相等（字节级也相等）；
///   4. <see cref="Commit"/>：取消成功后 **state=2 + 托管邮件 + 审计** 同一事务、在售口径立即消失、
///      非本人/重复取消/陈旧计划拒绝；满包取消成功，领取才检查容量；
///   5. <see cref="Rollback"/>：托管晚期SQL失败时状态与邮件整体回滚（不留半成品）。
///
/// 模板用 `ItemCatalog.PrefillTemplates` 预置，数据库是真实文件库 ⇒ revision、审计、事务回滚都是真的。
/// </summary>
internal static class AuctionCancelTests
{
    /// <summary>实测样本：前导 0 + 挂牌 id 5 + 到期 0x6A99D40A。</summary>
    const string Sample = "00050000000AD4996A";
    const int SampleListingId = 5;
    const long SampleExpires = 0x6A99D40A;
    /// <summary>可上架装备（样本 10400）。</summary>
    const int SampleTemplate = 10400;

    public static void Run()
    {
        int checks = Count;
        Parsing();
        Wire();
        Snapshot();
        Commit();
        Commit(restricted: true);
        Rollback();
        Console.WriteLine($"PASS {Count - checks} auction cancel assertions");
    }

    /// <summary>请求解析：9 字节 = 前导 0 + 挂牌 id(i32@1) + 到期(i32@5)；不足 9B 一律拒绝。</summary>
    static void Parsing()
    {
        byte[] body = Convert.FromHexString(Sample);
        That(body.Length == AuctionCancelRequest.BodySize && AuctionCancelRequest.BodySize == 9,
            "实测样本正好 9 字节（= AuctionCancelRequest.BodySize）");
        var request = AuctionCancelRequest.Parse(body);
        That(request.Leading == 0, "样本 [0] 前导 0");
        That(request.ListingId == SampleListingId, "样本 [1..4] = 挂牌 id 5（小端 i32，定位用）");
        That(request.ExpiresAtUnix == SampleExpires, "样本 [5..8] = 到期时间 0x6A99D40A（辅助字段，不参与定位）");

        // 长度容错：不足 9 字节逐个长度拒绝（不按残缺字段去动资产），多出的尾部字节被忽略。
        for (int length = 0; length < AuctionCancelRequest.BodySize; length++)
        {
            int captured = length;
            Reject<InvalidDataException>(() => AuctionCancelRequest.Parse(body.AsSpan(0, captured).ToArray()),
                $"不足 9 字节（{captured}B）时拒绝");
        }
        var padded = AuctionCancelRequest.Parse([.. body, 0xAA, 0xBB]);
        That(padded.ListingId == SampleListingId && padded.ExpiresAtUnix == SampleExpires,
            "尾部多出的字节不参与解析（长度按客户端版本容错）");
        // 挂牌 id 为 0：解析层不拦（它只是字段），由 PlanCancel 按 InvalidRequest 拒绝。
        That(AuctionCancelRequest.Parse(new byte[9]).ListingId == 0, "全 0 请求解析出挂牌 id 0（由规划层拒绝）");
    }

    /// <summary>应答字节与错误码白名单。</summary>
    static void Wire()
    {
        Bytes(AuctionPackets.CancelSuccess(), [0x01, 0x00],
            "★ 取消成功应答 = flag(01) + mode(00)：帧体首字节必须是 flag，第二字节让客户端刷新 type7 面板");
        Bytes(AuctionPackets.CancelFailure(0xd2), [0x00, 0xd2, 0], "取消失败使用完整u16错误码");
        Bytes(AuctionPackets.CancelFailure(0x72), [0x00, 0x72, 0, 0], "取消114保留未知分支继续读取的模式0");
        foreach (byte code in AuctionRegisterErrors.Whitelist)
            That(AuctionPackets.CancelFailure(code)[1] == code, $"白名单码 0x{code:X2} 可以下发（184 复用 183 的白名单）");
        foreach (byte code in new byte[] { 0x00, 0x01, 0x7f, 0xd1, 0xd3, 0xff })
            Reject<InvalidDataException>(() => AuctionPackets.CancelFailure(code), $"旧领域取消入口不扩大白名单0x{code:X2}");

        foreach (var error in Enum.GetValues<AuctionCancelError>().Where(value => value != AuctionCancelError.None))
        {
            That(AuctionRegisterErrors.Whitelist.Contains(AuctionCancelErrors.ToClientCode(error)),
                $"取消上架的领域错误 {error} 映射到客户端白名单内的错误码");
        }
        Reject<InvalidDataException>(() => AuctionCancelErrors.ToClientCode(AuctionCancelError.None), "成功没有错误码");
        That(AuctionCancelErrors.ToClientCode(AuctionCancelError.NotFound) == AuctionCancelErrors.Silent &&
            AuctionCancelErrors.ToClientCode(AuctionCancelError.NotOwner) == AuctionCancelErrors.Silent &&
            AuctionCancelErrors.ToClientCode(AuctionCancelError.AlreadyInactive) == AuctionCancelErrors.Silent,
            "「已经不在/不是你的」映射到静默码 0x7e（与 183 的「道具已不在背包」同款）");
        That(AuctionCancelErrors.ToClientCode(AuctionCancelError.InventoryRejected) == AuctionCancelErrors.Generic &&
            AuctionCancelErrors.ToClientCode(AuctionCancelError.Unavailable) == AuctionCancelErrors.Generic &&
            AuctionCancelErrors.ToClientCode(AuctionCancelError.InvalidRequest) == AuctionCancelErrors.Generic,
            "历史库存拒绝及其它可见错误仍用通用提示 ⇒ 通用码 0xd2");
    }

    /// <summary>条目快照 ↔ 物品核心的往返：全字段核心必须逐字段（且逐字节）读回来。</summary>
    static void Snapshot()
    {
        // 全字段核心：每个位置都填非默认值，任何一个字段读错都会在相等断言里暴露。
        var rich = new ItemCore(101010912, ItemKind.Equipment, 999_999_998)
        {
            Attr = 0x1D,
            Durability = 45,
            SealFlag = 1,
            EnchantCardId = 4001,
            EnchantUpgrade = 3,
            AmplifyType = 2,
            AmplifyValue = 77,
            Marker16 = 16,
            Extension26 = 0x26,
            Extension27 = 0x27272727,
            Extension31 = 0x31313131,
            Extension35 = 0x35353535,
            Chronicle0 = new(11, 1, 2, 3, 4),
            Chronicle1 = new(12, 5, 6, 7, 8),
            ExpireTime = 1_700_000_000,
            EmblemSocketCount = 2,
            Emblem1 = 21,
            Emblem2 = 22,
            Rune = 23,
            Random0 = new(1, 2, 3),
            Random1 = new(4, 5, 6),
            Random2 = new(7, 8, 9),
            RandomState = 10,
            RandomChangedIndex = 11,
            RandomChangeState = 12,
            RandomChange = new(13, 14, 15),
            GenuineUpgrade = 16,
            EmancipateLevel = 17,
            TradeRestriction = 18,
            Extension90 = 19,
            Extension92 = 20,
            Extension93 = 21,
            RemainUseCount = 22,
            SortLockFlag = 1,
            EquipmentLockId = 23,
            Extension97 = 0x97979797,
            GuardianGemKeys = 0x1122334455667788,
            Extension109 = 109,
            Extension110 = 0x11011011,
            Extension114 = new(114, 0x11411411),
            Extension119 = 119,
            Extension120 = 120,
            Extension121 = 121
        };
        var entry = AuctionPackets.ItemEntrySnapshot(rich);
        That(entry.Length == 123, "条目快照仍是物品模块的 123B 定长编码（不新增第二套物品编码）");
        var read = AuctionPackets.ItemCoreFromEntry(entry, ItemKind.Equipment);
        That(read == rich, "★ 全字段核心往返相等：itemId/数量/强化/耐久/封印/附魔/增幅/编年史/期限/徽章/随机/锁 全部读回");
        That(Convert.ToHexString(AuctionPackets.ItemEntrySnapshot(read)) == Convert.ToHexString(entry),
            "★ 读回来的核心再编码得到逐字节相同的快照（写入端与读取端没有偏移漂移）");

        // 堆叠类：数量在 Value 里；无编年史/无随机时两个计数字节为 0 也必须能读回。
        var stack = new ItemCore(10014751, ItemKind.Material, 5);
        That(AuctionPackets.ItemCoreFromEntry(AuctionPackets.ItemEntrySnapshot(stack), ItemKind.Material) == stack,
            "堆叠材料（数量 5、无编年史与随机）往返相等");
        var defaulted = InventoryRewardGrantService.Create(
            new ItemTemplate(10001, ItemKind.Equipment, 15, 1, 45, 1, 1, 0, 1, "[free]", 65535, 0, "粗布衬衫"));
        That(AuctionPackets.ItemCoreFromEntry(AuctionPackets.ItemEntrySnapshot(defaulted), ItemKind.Equipment) == defaulted,
            "普通新建实例（新角色的默认装备形态）往返相等");

        // 只有 Chronicle0 非零（Chronicle1 为空）也要一致：Validate 只允许这一种单值形态。
        var single = rich with { Chronicle1 = default, Random1 = default, Random2 = default };
        That(AuctionPackets.ItemCoreFromEntry(AuctionPackets.ItemEntrySnapshot(single), ItemKind.Equipment) == single,
            "单编年史 / 单随机属性的实例往返相等（计数字节按实际非零个数校验）");

        // 坏快照必须抛异常（调用方据此拒绝取消，而不是拿半个核心去发放）。
        Reject<InvalidDataException>(() => AuctionPackets.ItemCoreFromEntry(new byte[122], ItemKind.Equipment), "长度不足 123B 的快照拒绝");
        Reject<InvalidDataException>(() => AuctionPackets.ItemCoreFromEntry(new byte[124], ItemKind.Equipment), "长度超过 123B 的快照拒绝");
        var tampered = (byte[])entry.Clone();
        tampered[2 + 4 + 4 + 1 + 2 + 1 + 4 + 1 + 1 + 2 + 4 + 1 + 4 + 4 + 4] = 9; // 编年史计数字节
        Reject<InvalidDataException>(() => AuctionPackets.ItemCoreFromEntry(tampered, ItemKind.Equipment),
            "计数字节与实际内容不符的快照拒绝（宁可拒绝发放，也不把半个核心还进背包）");
    }

    /// <summary>取消托管原核心、金币/revision/库存不变，领取成功后才入包，重复请求不复制。</summary>
    static void Commit(bool restricted = false)
    {
        using var f = new Fixture(restricted);
        var expectedCore = f.Character.Inventory.Find(SourceSlot)!.Core;
        f.RegisterAndTrack();
        That(f.Listing("state") == 0L && f.Character.Inventory.Find(SourceSlot) is null, "上架后挂牌在售、源槽已空");
        var listing = f.Service.FindListing(f.ListingId);
        That(listing is not null && listing.State == AuctionListingState.Active, "按id读到在售挂牌");
        var decision = f.Service.PlanCancel(f.Character, listing, f.Request(), f.Now);
        That(decision.Options is not null && decision.Error == AuctionCancelError.None, "取消规划成功");
        var plan = decision.Options!;
        That(plan.ListingId == f.ListingId && plan.ItemTemplateId == SampleTemplate && plan.ReturnCount == 1,
            "冻结挂牌id、模板、返还数量");
        That(!plan.Inventory.Changed && plan.Inventory.Reason == "auction_cancel" && plan.Inventory.ChangedSlots.IsEmpty,
            "取消只校验库存资格，不规划入包或差量");
        var sourceBytes = plan.SourceItemEntry.ToArray();
        listing!.ItemEntry[0] ^= 1;
        That(plan.SourceItemEntry.AsSpan().SequenceEqual(sourceBytes), "计划复制冻结条目，不沿用可变byte数组");
        var cancelled = f.Service.Cancel(f.Owner, f.Character, plan);
        That(cancelled.Character is not null && cancelled.Error == AuctionCancelError.None && cancelled.MailId > 0,
            "同事务取消并返回实际已提交mail_id");
        var after = cancelled.Character!;
        That(after.Revision == f.Character.Revision && after.Inventory.Items.SequenceEqual(f.Character.Inventory.Items) &&
            after.Inventory.Gold == f.Character.Inventory.Gold, "取消不修改库存、金币或revision");
        That(f.Listing("state") == (long)AuctionListingState.Cancelled, "独立读库state=2");
        var mail = f.Mail();
        var held = mail.Attachments.Single().Item;
        That(mail.Id == cancelled.MailId && mail.System && mail.SenderName == "拍卖行" && mail.Gold == 0 && mail.Expires is null &&
            mail.Text == "- 取消物品上架 -\n您已取消[残缺的牛皮背心]的上架，系统将返还您的上架物品。",
            "取消系统邮件固定文案、无退款、永久托管且提交id一致");
        That(held.Core == expectedCore && held.Core.Attr == 2 && held.Core.Durability == 45 && held.Core.Count == 1,
            "托管保持完整核心、强化/耐久和实例限制 " + restricted);
        That(held.Uid != f.SourceUid && held.Uid > 0, "原上架UID已退出，托管分配唯一真实新UID");
        That(f.QueryLong("SELECT count(*) FROM inventory_audit_log WHERE action_name='auction_cancel'") == 0 &&
            f.QueryLong("SELECT count(*) FROM mailbox_audit_log WHERE action_name='system'") == 1,
            "取消不伪造库存审计，托管审计同事务一次");
        That(f.Service.Search(new(0, null, AuctionCategoryFilter.All), null, f.Now).TotalCount == 0, "取消后在售搜索无此行");
        That(f.Service.SellerListings(f.Character.Id, f.Now, false).IsEmpty &&
            f.Service.SellerListings(f.Character.Id, f.Now, true).Length == 1, "上架列表移除，历史保留");
        var again = f.Service.PlanCancel(after, f.Service.FindListing(f.ListingId), f.Request(), f.Now);
        That(again.Error == AuctionCancelError.AlreadyInactive && again.Options is null, "重复取消不再规划");
        string snapshot = f.Snapshot();
        That(f.Service.Cancel(f.Owner, after, plan).Error == AuctionCancelError.AlreadyInactive && f.Snapshot() == snapshot,
            "同计划重放被拒，整库无第二次返物");
        var mailbox = f.Mailbox;
        That(mailbox.PlanClaim(f.Owner, after, [mail.Id], DateTimeOffset.FromUnixTimeSeconds(f.Now), out var claim) == MailboxError.None,
            "正常取消邮件可以沿已有领取规划领取");
        var claimed = mailbox.Claim(f.Owner, after, claim!);
        That(claimed.Accepted && claimed.Character!.Inventory.Items.Single(item => item.Core.ItemId == SampleTemplate) is { } returned &&
            returned.Core == expectedCore && returned.Uid == held.Uid, "领取后才入包、原托管UID及完整核心保留");
        That(mailbox.PlanClaim(f.Owner, claimed.Character!, [mail.Id], DateTimeOffset.FromUnixTimeSeconds(f.Now), out _) != MailboxError.None,
            "领取资格只消费一次，不重复入包");
        string afterClaim = f.Snapshot();
        var replay = mailbox.Claim(f.Owner, claimed.Character!, claim!);
        That(replay.Error == MailboxError.MailMissing && f.Snapshot() == afterClaim,
            "已领取的旧计划直接提交时由邮箱资格复核拒绝，整库不变；不冒充附件条件更新分支");
    }

    /// <summary>拒绝、容量延后、旧资格、晚期SQL失败回滚与重试。</summary>
    static void Rollback()
    {
        using var robot = new Fixture();
        robot.SeedRobotListing();
        var notMine = robot.Service.PlanCancel(robot.Character, robot.Service.FindListing(robot.ListingId), robot.Request(), robot.Now);
        That(notMine.Error == AuctionCancelError.NotOwner && notMine.Options is null && robot.Listing("state") == 0L,
            "非本人/机器人挂牌拒绝且保持在售");
        using var missing = new Fixture();
        That(missing.Service.PlanCancel(missing.Character, null, missing.Request(9999), missing.Now).Error == AuctionCancelError.NotFound &&
            missing.Service.PlanCancel(missing.Character, null, missing.Request(0), missing.Now).Error == AuctionCancelError.InvalidRequest,
            "不存在和非法id明确拒绝");
        using var full = new Fixture();
        full.RegisterAndTrack();
        full.FillBag();
        var beforeFull = full.Character;
        var fullPlan = full.Service.PlanCancel(beforeFull, full.Service.FindListing(full.ListingId), full.Request(), full.Now).Options!;
        var delivered = full.Service.Cancel(full.Owner, beforeFull, fullPlan);
        That(delivered.Character is not null && !fullPlan.Inventory.Changed && full.Listing("state") == 2 &&
            delivered.Character.Inventory.Items.SequenceEqual(beforeFull.Inventory.Items), "满包仍可取消，库存不变，附件进入托管");
        var fullMail = full.Mail();
        That(full.Mailbox.PlanClaim(full.Owner, delivered.Character!, [fullMail.Id], DateTimeOffset.FromUnixTimeSeconds(full.Now), out _) ==
            MailboxError.InventoryFull && full.Mail().Attachments.Single().Item.Uid == fullMail.Attachments.Single().Item.Uid,
            "容量在领取时拒绝，托管附件保留且不换UID");
        using var stale = new Fixture();
        stale.RegisterAndTrack();
        var stalePlan = stale.Service.PlanCancel(stale.Character, stale.Service.FindListing(stale.ListingId), stale.Request(), stale.Now).Options!;
        stale.Character = stale.Repository.CommitInventory(stale.Owner, stale.Character,
            new(stale.Character.Inventory, stale.Character.Inventory with { Gold = 7 }, "other_mutation"));
        string beforeStale = stale.Snapshot();
        Reject<InvalidOperationException>(() => stale.Service.Cancel(stale.Owner, stale.Character, stalePlan), "旧revision/资格被原提交器拒绝");
        That(stale.Snapshot() == beforeStale, "旧资格拒绝对挂牌、库存、托管和审计零副作用");
        using var late = new Fixture();
        late.RegisterAndTrack();
        var latePlan = late.Service.PlanCancel(late.Character, late.Service.FindListing(late.ListingId), late.Request(), late.Now).Options!;
        string beforeLate = late.Snapshot();
        late.Execute("CREATE TRIGGER fail_cancel BEFORE INSERT ON mailbox_audit_log BEGIN SELECT RAISE(ABORT,'cancel-late-failure'); END");
        Reject<SqliteException>(() => late.Service.Cancel(late.Owner, late.Character, latePlan), "附件已插入后的审计失败必须上抛，不返回成功");
        late.Execute("DROP TRIGGER fail_cancel");
        That(late.Snapshot() == beforeLate, "晚期失败回滚挂牌、邮件、附件、UID和全部业务审计");
        var retry = late.Service.Cancel(late.Owner, late.Character, latePlan);
        That(retry.MailId > 0 && late.Mail().Attachments.Length == 1, "失败后同计划重试只生成一封返物邮件");
        using var owner = late.ReplaceOwner();
        var beforeOldOwner = late.Snapshot();
        Reject<InvalidOperationException>(() => late.Service.Cancel(late.Owner, late.Character, latePlan), "旧owner不能写入取消结果");
        That(late.Snapshot() == beforeOldOwner, "旧owner零持久副作用");
        Boundaries();
        HistoricalRune();
    }

    static void Boundaries()
    {
        const string empty = "- 取消物品上架 -\n您已取消[]的上架，系统将返还您的上架物品。";
        int size = 511 - CharacterName.Encoding.GetByteCount(empty);
        foreach (int extra in new[] { 0, 1 })
        {
            using var f = new Fixture(name: new string('A', size + extra));
            f.RegisterAndTrack();
            var decision = f.Service.PlanCancel(f.Character, f.Service.FindListing(f.ListingId), f.Request(), f.Now);
            That(extra == 0 ? decision.Options is { } plan && CharacterName.Encoding.GetByteCount(plan.Mail.Text) == 511 :
                decision.Error == AuctionCancelError.Unavailable && decision.Options is null,
                "正文511B可规划、512B拒绝，不截断物品名 " + extra);
            That(f.Listing("state") == 0L && f.QueryLong("SELECT count(*) FROM mailbox_messages") == 0, "只读规划不改状态或投递");
        }
        using var mismatch = new Fixture();
        mismatch.RegisterAndTrack();
        var listing = mismatch.Service.FindListing(mismatch.ListingId)!;
        That(mismatch.Service.PlanCancel(mismatch.Character, listing with { ItemCount = 2 }, mismatch.Request(), mismatch.Now).Error ==
            AuctionCancelError.Unavailable, "条目核心与挂牌数量不一致时拒绝，不多发或截断");
        var old = mismatch.Service.PlanCancel(mismatch.Character, listing, mismatch.Request(), mismatch.Now).Options!;
        var core = AuctionPackets.ItemCoreFromEntry(listing.ItemEntry, ItemKind.Equipment) with { Durability = 44 };
        string entry = Convert.ToHexString(AuctionPackets.ItemEntrySnapshot(core));
        mismatch.Execute($"UPDATE auction_listings SET item_entry=X'{entry}' WHERE listing_id={listing.ListingId}");
        string before = mismatch.Snapshot();
        That(mismatch.Service.Cancel(mismatch.Owner, mismatch.Character, old).Error == AuctionCancelError.StalePlan &&
            mismatch.Snapshot() == before, "数量不变但完整条目变化也拒绝旧取消，不能只比较数量");
    }

    /// <summary>历史旧分类挂牌保留来源标志，领取复用已有符文归一与超上限拆分。</summary>
    static void HistoricalRune()
    {
        using var f = new Fixture();
        var core = new ItemCore(900001, ItemKind.Consumable, 3);
        f.SeedHistorical(core);
        var plan = f.Service.PlanCancel(f.Character, f.Service.FindListing(f.ListingId), f.Request(), f.Now).Options!;
        That(plan.ItemKind == (byte)ItemKind.Consumable && plan.Mail.Items.Single().Core == core,
            "历史挂牌冻结原Consumable分类，托管保留legacyRune来源及完整三件，不能提前Normalize丢来源");
        var result = f.Service.Cancel(f.Owner, f.Character, plan);
        That(result.MailId > 0 && f.Mail().Attachments.Single().Item.Core.Count == 3, "旧符文堆不按当前StackLimit1截断或拒绝取消");
        var mailbox = f.Mailbox;
        That(mailbox.PlanClaim(f.Owner, result.Character!, [result.MailId], DateTimeOffset.FromUnixTimeSeconds(f.Now), out var claim) == MailboxError.None,
            "旧Consumable符文沿既有领取路径可规划，普通规范化不能替代legacy拆堆语义");
        var claimed = mailbox.Claim(f.Owner, result.Character!, claim!);
        var runes = claimed.Character!.Inventory.Items.Where(item => item.Core.ItemId == core.ItemId).ToArray();
        That(claimed.Accepted && runes.Length == 3 && runes.All(item => item.Core.Kind == ItemKind.Rune && item.Core.Count == 1 &&
            item.Position.List == InventoryListType.Talisman), "领取归一为Rune，三件分别占合法46容器槽，不丢余量");
        string afterClaim = f.Snapshot();
        That(mailbox.PlanClaim(f.Owner, claimed.Character!, [result.MailId], DateTimeOffset.FromUnixTimeSeconds(f.Now), out _) != MailboxError.None &&
            f.Snapshot() == afterClaim, "旧符文附件领取一次后拒绝再次规划，整库零增益");
        var replay = mailbox.Claim(f.Owner, claimed.Character!, claim!);
        That(!replay.Accepted && f.Snapshot() == afterClaim, "旧领取计划重放拒绝且整库零增益，不再次拆出三枚符文");
        var oversized = core with { Kind = ItemKind.Rune };
        var listing = f.Service.FindListing(f.ListingId)! with
        {
            State = AuctionListingState.Active, ItemKind = (byte)ItemKind.Rune, ItemEntry = AuctionPackets.ItemEntrySnapshot(oversized)
        };
        That(f.Service.PlanCancel(f.Character, listing, f.Request(), f.Now).Error == AuctionCancelError.InventoryRejected,
            "非历史Rune超StackLimit仍按原返物合法性拒绝，不借邮件放宽畸形堆叠");
    }

    /// <summary>上架时用的源槽（夹具把样本装备放在主背包 27）。</summary>
    static readonly InventorySlot SourceSlot = new(InventoryListType.Main, 27);

    /// <summary>真实文件库 + 一个真实角色 + 一次真实上架所需的最小夹具（不需要 PVF）。</summary>
    sealed class Fixture : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "S5A9-auction-cancel-" + Guid.NewGuid().ToString("N"));
        readonly AccountOwners owners = new();

        public AccountOwners.Lease Owner { get; }
        public CharacterRepository Repository { get; }
        public AuctionService Service { get; }
        public MailboxService Mailbox { get; }
        public Character Character { get; set; }
        public long Now { get; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public int ListingId { get; private set; }
        public long SourceUid { get; private set; }

        public Fixture(bool restricted = false, string? name = null)
        {
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, "game.db");
            Owner = owners.Acquire("auction-cancel", () => { });
            Repository = new(path);
            var catalog = new ItemCatalog(null!, null!, null!, 0);
            catalog.PrefillTemplates(name is null ? Templates : Templates.ToDictionary(pair => pair.Key, pair => pair.Value with { Name = name! }));
            Mailbox = new(Repository, catalog, new GoldLimitCatalog("[gold limit from level]\n0 400000000\n[/gold limit from level]"),
                new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]"));
            Service = new AuctionService(Repository, new AuctionCategoryResolver(catalog), catalog,
                new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]"),
                AuctionPackets.ItemEntrySnapshot, AuctionPackets.ItemCoreFromEntry);
            // 源槽 27 放样本装备（Attr/耐久非默认值，用来验证「还回来的是同一个实例」）；其余格子留空给「背包满」用例。
            var inventory = new InventorySnapshot([
                new(0, SourceSlot, new ItemCore(SampleTemplate, ItemKind.Equipment, 999_999_998) { Attr = 2, Durability = 45,
                    DisjointForbidden = restricted, DestructionSoulForbidden = restricted })
            ]);
            Character = Repository.Create(Owner, new("Canceller", new(38, 1, 450, 234, 0), null) { Level = 95, Inventory = inventory with { Gold = 1_000_000 } });
            SourceUid = Character.Inventory.Find(SourceSlot)!.Uid;
        }

        /// <summary>样本上架请求（10400 × 1、一口价 17000、24 小时）。</summary>
        public static byte[] SourceBody()
        {
            var body = new byte[AuctionRegisterRequest.BodySize];
            body[2] = 27;
            BitConverter.GetBytes(SampleTemplate).CopyTo(body, 4);
            BitConverter.GetBytes(1).CopyTo(body, 8);
            BitConverter.GetBytes(-1).CopyTo(body, 12);
            BitConverter.GetBytes(17_000).CopyTo(body, 16);
            BitConverter.GetBytes(17_000).CopyTo(body, 20);
            BitConverter.GetBytes(24).CopyTo(body, 24);
            return body;
        }

        /// <summary>规划一次上架并记住挂牌 id（提交后由调用方安装快照）。</summary>
        public AuctionRegisterPlan PlanRegister()
        {
            var decision = Service.PlanRegister(Character, AuctionRegisterRequest.Parse(SourceBody()), Now);
            That(decision.Options is not null, "夹具的上架计划一定成功");
            return decision.Options!;
        }

        /// <summary>走真实上架路径挂上一件（扣背包 + 写挂牌同一事务），并记住新挂牌 id 与提交后的快照。</summary>
        public AuctionRegisterPlan RegisterAndTrack()
        {
            var plan = PlanRegister();
            var registered = Repository.RegisterListing(Owner, Character, plan);
            That(registered.Character is not null, "夹具的上架提交一定成功");
            Character = registered.Character!;
            ListingId = (int)QueryLong("SELECT max(listing_id) FROM auction_listings");
            return plan;
        }

        /// <summary>取消请求：只有挂牌 id 参与定位，到期时间字段按真实挂牌填（用于日志对照）。</summary>
        public AuctionCancelRequest Request(int? listingId = null)
        {
            var target = listingId ?? ListingId;
            var listing = Service.FindListing(target);
            var body = new byte[AuctionCancelRequest.BodySize];
            BitConverter.GetBytes(target).CopyTo(body, 1);
            if (listing is not null)
                BitConverter.GetBytes((int)listing.ExpiresAtUnix).CopyTo(body, 5);
            return AuctionCancelRequest.Parse(body);
        }

        /// <summary>插入已存在的历史分类挂牌，不把旧分类伪装成当前上架入口可新增的记录。</summary>
        public void SeedHistorical(ItemCore core)
        {
            Repository.InsertListings([new(Character.Id, Character.Name, core.ItemId, (byte)core.Kind, core.Count,
                AuctionPackets.ItemEntrySnapshot(core), 100, 100, Now, Now + 86_400)]);
            ListingId = (int)QueryLong("SELECT max(listing_id) FROM auction_listings");
        }

        public void SeedRobotListing()
        {
            SeedRobot();
            ListingId = (int)QueryLong("SELECT max(listing_id) FROM auction_listings");
        }

        void SeedRobot()
        {
            var core = new ItemCore(SampleTemplate, ItemKind.Equipment, 999_999_998) { Attr = 2, Durability = 45 };
            Repository.InsertListings([new(null, "拍卖机器人甲", SampleTemplate, (byte)ItemKind.Equipment, 1,
                AuctionPackets.ItemEntrySnapshot(core), 12_000, 17_000, Now, Now + 86_400)]);
        }

        /// <summary>把该物品类别可用的主背包槽**全部**占满，让发放入口判定「放不下」。</summary>
        public void FillBag()
        {
            var range = ItemSlotBoundService.Range(ItemKind.Equipment, Character.Inventory.Expansion);
            var items = Character.Inventory.Items.ToBuilder();
            for (short slot = range.Start; slot <= range.End; slot++)
            {
                var position = new InventorySlot(InventoryListType.Main, slot);
                if (Character.Inventory.Find(position) is not null)
                    continue;
                items.Add(new(0, position, new ItemCore(SampleTemplate, ItemKind.Equipment, 999_999_998) { Attr = 2, Durability = 45 }));
            }
            Character = Repository.CommitInventory(Owner, Character,
                new(Character.Inventory, Character.Inventory with { Items = items.ToImmutable() }, "fill_bag"));
        }

        public long Listing(string column) =>
            QueryLong($"SELECT {column} FROM auction_listings WHERE listing_id={ListingId}");

        public long QueryLong(string sql)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        public MailboxEntry Mail() => Repository.LoadMailbox(Owner, Character.Id, Now).Entries.Single();
        public string Snapshot() => AuctionBuyTests.Dump(Path.Combine(root, "game.db"));
        public AccountOwners.Lease ReplaceOwner() => owners.Acquire(Owner.Account, () => { });
        public void Execute(string sql)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }


        SqliteConnection Open()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "game.db"),
                Pooling = false,
                ForeignKeys = true
            }.ToString());
            db.Open();
            return db;
        }

        /// <summary>样本装备：`[free]` 可自由交易，商店价 5000（与取消无关，只是让模板完整）。</summary>
        static readonly Dictionary<int, ItemTemplate> Templates = new()
        {
            [900001] = new(900001, ItemKind.Rune, 0, 1, 0, 1, 1, 0, 1, "[free]", 65535, 0, "历史符文"),
            [SampleTemplate] = new(SampleTemplate, ItemKind.Equipment, 15, 1, 45, 1, 1, 0, 1, "[free]", 65535, 0, "残缺的牛皮背心")
            {
                ShopPrice = new(5_000, 1_000, [], null)
            }
        };

        public void Dispose()
        {
            Owner.Dispose();
            TestFiles.DeleteDirectory(root, true);
        }
    }
}
