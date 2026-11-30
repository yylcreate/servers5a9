using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class ShopTcpTests
{
    public static async Task RunCommonExchangeVouchersAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        const int shop = 1212, npc = 20045, box = 490711752, voucher = 490711733, wedding = 490712695;
        const int purchase = 490711765, spendRemainder = 490711773, physical = 490013716;
        const short sourceSlot = 65, physicalSlot = 0;
        var items = resources.ItemResources;
        That(items.CommonExchangeMaterials.Contains(voucher) && items.CommonExchangeMaterials.Contains(wedding) &&
            !items.CommonExchangeMaterials.Contains(physical) &&
            items.Shops.Allows(npc, shop, purchase) &&
            items.Items.Get(purchase).ShopPrice.Materials is [{ ItemId: voucher, Count: 100 }] &&
            items.Items.Get(spendRemainder).ShopPrice.Materials is [{ ItemId: voucher, Count: 25 }],
            "实际奇幻商店识别不同活动的共通兑换凭证，不将公共实体归为钱包投影");

        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "common-exchange-vouchers"), resources: resources);
        var repo = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var role = repo.Create(owner, new("VoucherTcp", resources.Towns.Room, resources.Towns.InitialReturn)
            {
                Level = 85, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills,
                Inventory = new([
                    new(0, new(InventoryListType.Main, sourceSlot), InventoryRewardGrantService.Create(items.Items.Get(box)))
                ])
            });
            var grant = InventoryRewardGrantService.TryGrantBatch(role, [new(physical, 7)], items.Items,
                items.GoldLimits, items.EpicPieces);
            That(grant.Accepted && grant.Plan!.After.Find(new(InventoryListType.AccountCommon, physicalSlot)) is { Core: { ItemId: physical } },
                "已有共通实体通过正式发放进入45，不在建角时初始化共享容器");
            var inventory = grant.Plan!.After;
            repo.CommitInventory(owner, role, new(role.Inventory, inventory with
                { AccountWallet = inventory.AccountWallet.SetMaterial(wedding, new(41)) }, "fixture_voucher_balance"));
        }

        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            peer.Select();
            List45(peer.SpecialContainers[^1].Body, (physical, 7), (wedding, 41));
            peer.Barrier();

            peer.Send(160, Build(writer => { writer.Write(sourceSlot); writer.Write(1); }));
            That(peer.Expect(1, 160).Body[0] == 1, "真实礼包的开箱请求成功");
            var notices = InventoryNotices(peer);
            That(notices.Any(frame => frame.Opcode == 563), "余额协议仍按原路径发放");
            List45(notices.Single(frame => frame.Opcode == 13 && frame.Body[0] == 45).Body,
                (physical, 7), (wedding, 41), (voucher, 125));
            CheckStored(125);
        }

        using (var peer = Open(fixture))
        {
            peer.Select();
            var slots = List45(peer.SpecialContainers[^1].Body, (physical, 7), (wedding, 41), (voucher, 125));
            peer.Barrier();
            Buy(peer, purchase, 1, shop, npc);
            That(peer.Expect(1, 21).Body[0] == 1, "重登后能用已有共通余额兑换真实商品");
            var notices = InventoryNotices(peer);
            var delta = notices.Single(frame => frame.Opcode == 1681 && frame.Body[0] == 45).Body;
            That(delta.Length == 126 && U16(delta, 1) == 1 && U16(delta, 3) == slots[voucher] &&
                U32(delta, 5) == voucher && U32(delta, 9) == 25,
                "扣除后在原生45原槽静默下发25个，不重放获得");
            CheckStored(25);

            Buy(peer, purchase, 1, shop, npc);
            peer.Expect(1, 21, [0, 10, 0]);
            peer.Barrier();
            CheckStored(25);

            Buy(peer, spendRemainder, 1, shop, npc);
            That(peer.Expect(1, 21).Body[0] == 1, "末25个仍可正常兑换");
            List45(InventoryNotices(peer).Single(frame => frame.Opcode == 13 && frame.Body[0] == 45).Body,
                (physical, 7), (wedding, 41));
            CheckStored(0);
        }

        using (var peer = Open(fixture))
        {
            peer.Select();
            List45(peer.SpecialContainers[^1].Body, (physical, 7), (wedding, 41));
            peer.Barrier();
        }

        void CheckStored(long count)
        {
            var balance = fixture.Query("SELECT balance FROM account_material_balances WHERE item_id=$p0", voucher);
            That((balance.Length == 0 ? 0 : Convert.ToInt64(balance.Single()[0])) == count &&
                fixture.Query("SELECT balance FROM account_material_balances WHERE item_id=$p0", wedding) is [[41L]] &&
                fixture.Query("SELECT count(*) FROM character_inventory_items WHERE json_extract(item_core,'$.ItemId') IN ($p0,$p1)",
                    voucher, wedding) is [[0L]], "数量只入既有账号余额，不发放或复制背包实例");
        }

        static List<WirePacket> InventoryNotices(TcpPeer peer)
        {
            var frames = new List<WirePacket>();
            peer.Barrier(frame =>
            {
                That(frame.Opcode is 13 or 14 or 563 or 1460 or 1461 or 1681, "凭证事务只同步确认过的库存和余额通知");
                frames.Add(frame);
            });
            return frames;
        }

        static Dictionary<int, ushort> List45(byte[] body, params (int Id, uint Count)[] expected)
        {
            That(body[0] == 45 && U16(body, 1) == expected.Length && body.Length == 3 + 123 * expected.Length,
                "原生共通物品栏全量只含独立的持有条目");
            var slots = new Dictionary<int, ushort>();
            for (int offset = 3; offset < body.Length; offset += 123)
            {
                int id = checked((int)U32(body, offset + 2));
                That(expected.Contains((id, U32(body, offset + 6))) && slots.TryAdd(id, U16(body, offset)),
                    "共通栏包含正确模板和绝对数量，重复条目或幽灵余额会被拒绝");
            }
            That(slots.ContainsKey(physical) && slots[physical] == physicalSlot && slots.Values.Distinct().Count() == slots.Count,
                "虚拟凭证不覆盖真实共通物品槽位");
            return slots;
        }
    }
}
