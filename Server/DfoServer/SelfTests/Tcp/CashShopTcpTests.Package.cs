using DfoServer.Game.Accounts;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Services;
using DfoServer.Persistence;
using static DfoServer.Testing.CashMileageTcpChecks;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class CashShopTcpTests
{
    static async Task SelectionOnlyPackageAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var product = resources.ItemResources.CashShop.Product(5159)!;
        var body = Convert.FromHexString(Inventory.CashShopTests.FatePackageFrame);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "selection-only-package"), resources: resources);
        var repo = new CharacterRepository(fixture.Database);
        var owners = new AccountOwners();
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var role = repo.Create(owner, new("FatePackage", resources.Towns.Room, resources.Towns.InitialReturn)
            {
                Job = 0, Level = 95, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills
            });
            InventoryService.Commit(repo, owner, role,
                new CurrencyService(resources.ItemResources.GoldLimits).Grant(role, CurrencyKind.Cera, product.CeraPrice));
        }
        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            string before = PurchaseSnapshot(fixture);
            fixture.Sql("CREATE TRIGGER fail_fate_package BEFORE INSERT ON currency_audit_log " +
                "WHEN NEW.action_name='cash_shop_buy' BEGIN SELECT RAISE(ABORT,'fate package failure'); END");
            peer.Send(64, body); peer.Closed();
            That(before == PurchaseSnapshot(fixture), "纯选择礼包晚期SQL失败整笔回滚扣款、子礼盒、UID及审计");
            fixture.Sql("DROP TRIGGER fail_fate_package");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            string before = PurchaseSnapshot(fixture);
            var invalidSelection = (byte[])body.Clone();
            invalidSelection[19] = 1;
            foreach (var invalid in new[] { invalidSelection, body[..^1] })
            {
                peer.Send(64, invalid); peer.Expect(1, 64, [0, 0, 0]); peer.Barrier();
                That(before == PurchaseSnapshot(fixture), "现场Fate错选或截断不扣款、不发子礼盒，连接保持可用");
            }
            var mileage = MileageBefore(fixture, ExpectedCashMileage(product));
            peer.Send(64, body);
            var ack = peer.Expect(1, 64).Body;
            That(ack.Length == 24 && ack[0] == 1 && U32(ack, 6) == 5159, "现场Fate报文购买成功并回显真实商品号");
            var delta = peer.Expect(0, 14).Body;
            That(U16(delta, 1) == 1, "Fate只交付一个所选子礼盒，不展开其中职业装扮");
            BoosterTcpTests.Entry(delta, 65, 2683028, 1);
            That(U32(peer.Expect(0, 53).Body, 1) == 0, "Fate实际只扣30000点券并发布余额");
            MileageAfter(peer, fixture, mileage);
            peer.Barrier();
            before = PurchaseSnapshot(fixture);
            peer.Send(64, body); peer.Expect(1, 64, [0, 0, 0]); peer.Barrier();
            That(before == PurchaseSnapshot(fixture), "余额耗尽后的重复Fate购买不再发货或推进审计");
        }
        await fixture.StopAsync();
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var role = repo.List(owner).Single();
            That(role.Inventory.Items is [{ Core.ItemId: 2683028, Core.Count: 1 }] &&
                role.Inventory.AccountWallet.Get(CurrencyKind.Cera) == 0,
                "重读存储保留一次扣款及一件所选Fate子礼盒");
        }
    }
}
