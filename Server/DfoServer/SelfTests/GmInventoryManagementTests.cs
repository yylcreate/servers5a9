using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GmInventoryManagementTests
{
    public static async Task RunAsync()
    {
        using var f = new MailboxPersistenceTests.Fixture();
        const int weapon = 70001;
        var items = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
        items.PrefillTemplates(new Dictionary<int, ItemTemplate>
        {
            [weapon] = new(weapon, ItemKind.Equipment, 12, 1, 50, 1, 1, 2, 1, "[free]", ushort.MaxValue, 0, "测试武器")
        });
        var limits = new GoldLimitCatalog("[gold limit from level]\n0 1000000000\n[/gold limit from level]");
        var pieces = new EpicPieceCatalog("[piece list]\n50000 50001\n[/piece list]");
        var inventory = new InventoryService(items, limits, pieces);
        var mailbox = new MailboxService(f.Repository, items, limits, pieces);
        var point = new Location(38, 1, 450, 234);
        var towns = new TownCatalog(new(), point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
        var online = new OnlineSessionDirectory();
        var session = new GameSession(f.Repository, towns, f.ReceiverOwner);
        online.Register(f.ReceiverOwner, session);
        var management = new GmInventoryManagement(f.Repository, f.Owners, online, inventory, mailbox);
        GmInventoryChange Request(string op, bool first = false) => new("receiver", "Receiver", f.Receiver.Id, op, first);
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        async Task<JsonElement> Write(GmInventoryChange change) => Json(await management.WriteAsync(change));
        async Task RejectWrite(GmInventoryChange change, string message)
        {
            bool rejected = false;
            try { await management.WriteAsync(change); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException) { rejected = true; }
            That(rejected, message);
        }
        Character Seed(ImmutableArray<InventoryItem> rows)
        {
            var before = f.ReadReceiver();
            return f.Repository.CommitInventory(f.ReceiverOwner, before, new(before.Inventory,
                before.Inventory with { Items = rows }, "fixture_gm_inventory"));
        }
        InventoryItem Weapon(short slot, InventoryListType list = InventoryListType.Main) =>
            new(0, new(list, slot), new(weapon, ItemKind.Equipment, 500000000) { Durability = 33, EnchantCardId = 88 });
        uint Deliver(ImmutableArray<InventoryItem> attachments, uint gold = 0) => mailbox.Deliver(new(
            "gm-actions:" + Guid.NewGuid().ToString("N"), f.Repository.FindMailRecipient("Receiver")!, "系统", "GM适配",
            gold, attachments, DateTimeOffset.UtcNow.ToUnixTimeSeconds())).MailId;

        var empty = await Write(Request("claim") with { All = true });
        That(empty.GetProperty("claimed").GetInt32() == 0 && empty.GetProperty("remaining").GetInt32() == 0 &&
            empty.GetProperty("characterId").GetInt32() == f.Receiver.Id && !empty.GetProperty("partial").GetBoolean(),
            "空邮箱全部领取返回完整真实零变化，不造领取资格");
        uint first = 0;
        for (int i = 0; i < 24; i++) { uint id = Deliver([], 1); if (i == 0) first = id; }
        That(mailbox.Inspect(f.ReceiverOwner, f.Receiver.Id, DateTimeOffset.UtcNow).NotLoaded > 0, "构造真实超过20封的邮箱分页");
        var all = await Write(Request("claim") with { All = true });
        That(all.GetProperty("claimed").GetInt32() == 24 && all.GetProperty("remaining").GetInt32() == 0 &&
            f.ReadReceiver().Inventory.Gold == 24, "全部领取覆盖未显示页，金币与完整资格共事务到账");
        for (int i = 0; i < 101; i++) Deliver([], 1);
        var pending = mailbox.PendingIds(f.ReceiverOwner, f.Receiver.Id, DateTimeOffset.UtcNow);
        bool nativeLimit = false;
        try { mailbox.PlanClaim(f.ReceiverOwner, f.ReadReceiver(), pending, DateTimeOffset.UtcNow, out _); }
        catch (InvalidDataException) { nativeLimit = true; }
        That(nativeLimit && pending.Length == 101, "普通邮件领取仍保留100条上限，GM不修改原生请求资格");
        long beforeAll = f.ReadReceiver().Revision;
        var large = await Write(Request("claim") with { All = true });
        That(large.GetProperty("claimed").GetInt32() == 101 && large.GetProperty("remaining").GetInt32() == 0 &&
            f.ReadReceiver().Inventory.Gold == 125 && f.ReadReceiver().Revision == beforeAll + 1,
            "GM全部领取超过100封仍以完整同一事务提交，不拆成隐含部分提交");
        string stable = f.Snapshot();
        await RejectWrite(Request("claim") with { Ids = [first] }, "已领取邮件重复请求不再次入账");
        That(f.Snapshot() == stable, "重复领取不推进库存、邮件资格或审计");
        await RejectWrite(Request("claim") with { CharacterId = f.Other.Id, All = true }, "同名目标仍核对角色ID");

        int equipmentCapacity = 32 + f.Receiver.Inventory.Expansion;
        Seed(Enumerable.Range(9, equipmentCapacity - 1).Select(i => Weapon((short)i)).ToImmutableArray());
        uint partialId = Deliver([Weapon(9), Weapon(10)]);
        stable = f.Snapshot();
        f.Execute("CREATE TRIGGER gm_claim_fail BEFORE UPDATE OF state ON mailbox_messages BEGIN SELECT RAISE(ABORT,'gm claim failure'); END");
        bool rolled = false;
        try { await management.WriteAsync(Request("claim") with { Ids = [partialId] }); }
        catch (SqliteException) { rolled = true; }
        That(rolled && f.Snapshot() == stable, "部分领取规划遇晚期SQL失败，资产UID、金币、资格与审计完整回滚");
        f.Execute("DROP TRIGGER gm_claim_fail");
        var partial = await Write(Request("claim") with { Ids = [partialId] });
        That(partial.GetProperty("claimed").GetInt32() == 1 && partial.GetProperty("partial").GetBoolean() &&
            partial.GetProperty("remaining").GetInt32() == 1 && partial.GetProperty("failures").GetArrayLength() == 1 &&
            f.ReadReceiver().Inventory.Items.Length == equipmentCapacity, $"容量不足遵循原可领取前缀，准确返回部分成功和余留邮件：{partial}");
        stable = f.Snapshot();
        await RejectWrite(Request("claim") with { Ids = [partialId] }, "容量已满时剩余附件保留且明确拒绝");
        That(f.Snapshot() == stable, "全满拒绝不丢剩余附件也不改前面已提交事实");

        var seeded = Seed([Weapon(12, InventoryListType.Equipment), Weapon(18), Weapon(14)]);
        var worn = seeded.Inventory.Find(new(InventoryListType.Equipment, 12))!;
        var unequip = Request("unequip") with { Slot = 12, ItemId = weapon, Uid = worn.Uid };
        await RejectWrite(unequip with { Uid = worn.Uid + 1 }, "迟到实例UID不卸下同槽新物品");
        var removed = await Write(unequip);
        var stored = f.ReadReceiver().Inventory.Items.Single(item => item.Uid == worn.Uid);
        That(removed.GetProperty("changed").GetBoolean() && stored.Position == new InventorySlot(InventoryListType.Main, 9) &&
            stored.Core == worn.Core, "真实Move卸下至首个合法空格，保留原UID和附魔完整核心");
        await RejectWrite(unequip, "重复卸下不移动同模板背包物品");
        long revision = f.ReadReceiver().Revision;
        var sorted = await Write(Request("sort"));
        var ordered = f.ReadReceiver();
        That(sorted.GetProperty("changed").GetBoolean() && ordered.Revision == revision + 1 &&
            ordered.Inventory.Items.Select(item => item.Position.Index).Order().SequenceEqual(new short[] { 9, 10, 11 }),
            "多页整理以真实分类规则紧凑入格并仅提交一次revision");
        revision = ordered.Revision;
        var noChange = await Write(Request("sort"));
        That(!noChange.GetProperty("changed").GetBoolean() && f.ReadReceiver().Revision == revision,
            "重复整理无变化时保留真实零变化语义");

        var full = Seed([Weapon(12, InventoryListType.Equipment), .. Enumerable.Range(9, equipmentCapacity).Select(i => Weapon((short)i))]);
        worn = full.Inventory.Find(new(InventoryListType.Equipment, 12))!;
        stable = f.Snapshot();
        await RejectWrite(unequip with { Uid = worn.Uid }, "对应背包满时不卸装也不覆盖原物品");
        That(f.Snapshot() == stable, "卸下容量拒绝完整保留穿戴与背包");

        Seed([Weapon(18)]);
        session.Select(0); session.MarkReady();
        stable = f.Snapshot();
        await RejectWrite(Request("sort"), "游戏中未确认小退不得执行管理动作");
        That(session.Selected?.Id == f.Receiver.Id && f.Snapshot() == stable, "未确认不小退、不改资产");
        session.ReturnToSelectionGuardedRequested = _ => Task.FromResult(false);
        await RejectWrite(Request("sort", true), "取消或失效的小退回调不继续执行");
        That(session.Selected?.Id == f.Receiver.Id && f.Snapshot() == stable, "取消仍保留当前角色和原始资产");
        session.ReturnToSelectionGuardedRequested = guard =>
        {
            session.ReturnToRoster(); session.Select(0); session.MarkReady();
            That(!guard(), "命令队列等待期间换角后原纪元确认已失效");
            return Task.FromResult(false);
        };
        await RejectWrite(Request("sort", true), "旧纪元确认不得小退后来选中的同名角色");
        session.ReturnToSelectionGuardedRequested = guard =>
        {
            if (!guard()) return Task.FromResult(false);
            session.ReturnToRoster(); return Task.FromResult(true);
        };
        var returned = await Write(Request("sort", true));
        That(returned.GetProperty("returned").GetBoolean() && session.Selected is null &&
            f.ReadReceiver().Inventory.Find(new(InventoryListType.Main, 9)) is not null,
            "明确确认后先真实小退再由原owner提交整理，无伪造游戏会话");
        using (var replacement = f.Owners.Acquire("receiver", static () => { }))
        {
            stable = f.Snapshot();
            await RejectWrite(Request("sort"), "目录遗留的旧generation不得写入接管账号");
            That(f.Snapshot() == stable, "旧owner拒绝不影响新owner数据");
        }
        online.Remove("receiver", session);
        var offline = await Write(Request("sort"));
        That(!offline.GetProperty("changed").GetBoolean(), "无在线会话时使用拒绝接管租约复用同一规则");
        f.Integrity();
    }
}
