using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Events;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class PumpkinballAmplifierTcpTests
{
    static InventorySlot Bag(short index) => new(InventoryListType.Main, index);

    public static async Task RunAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        PumpkinballAmplifierTests.RunResources(resources);
        var r = resources.ItemResources;
        const int equipment = PumpkinballAmplifierTests.EquipmentId;
        var core = InventoryRewardGrantService.Create(r.Items.Get(equipment)) with { Attr = 0xE0, AmplifyType = 3, AmplifyValue = 6, ExpireTime = 0 };
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "pumpkinball-amplifier"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var created = repository.Create(owner, new("PumpkinTcp", PumpkinballAmplifierTests.Machine(resources), resources.Towns.InitialReturn)
            {
                Job = 0, Level = 95, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills,
                Inventory = new([new(0, Bag(19), core), new(0, Bag(20), core with { Attr = 0xFF }),
                    new(0, Bag(121), InventoryRewardGrantService.Create(r.Items.Get(490013732), 99) with { ExpireTime = 0 }),
                    new(0, Bag(122), InventoryRewardGrantService.Create(r.Items.Get(490013717), 100) with { ExpireTime = 0 })], Gold: 100_000_000)
            });
            new ServerEventService(new ServerEventRepository(fixture.Database)).Override(2522, true);
            PumpkinballAmplifierTests.VerifyCommit(resources, fixture.Database, owner, created);
        }
        await fixture.StartAsync();
        string Snapshot() => fixture.Snapshot() + fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM character_inventory_slots ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM inventory_audit_log ORDER BY audit_id") + fixture.Snapshot("SELECT * FROM item_purchase_counts");
        using (var peer = Connect())
        {
            peer.Select(resumeTown: true, room: false); peer.Barrier();
            string before = Snapshot();
            peer.Send(80, EnhancementTests.Request(1, 0, 20, equipment, 121, []));
            peer.Expect(1, 80, [0,13,0]); peer.Barrier();
            That(Snapshot() == before, "真实机器+31封顶拒绝，完整资产及审计不变");
            fixture.Sql("CREATE TRIGGER fail_pumpkin_late BEFORE INSERT ON inventory_audit_log " +
                "WHEN NEW.action_name='equipment_amplification_pumpkinball' BEGIN SELECT RAISE(ABORT,'pumpkin rollback'); END");
            peer.Send(80, EnhancementTests.Request(1, 0, 19, equipment, 121, [])); peer.Closed();
            That(Snapshot() == before, "机器目标、材料及金币写入后SQL失败整笔回滚，不提前成功");
            fixture.Sql("DROP TRIGGER fail_pumpkin_late");
        }
        using (var peer = Connect())
        {
            peer.Select(resumeTown: true, room: false); peer.Barrier();
            peer.Send(80, EnhancementTests.Request(1, 0, 19, equipment, 121, []));
            var ack = peer.Expect(1,80).Body;
            That(ack.Length == 27 && ack[0] == 1 && U32(ack,4) == 98 && ack[11] == 0 && ack[12] == 0 && ack[13] == 1,
                "原生机器使用mode1和专用材料，首级成功回包余量98及新等级1");
            peer.Expect(0,14); peer.Barrier();
            var saved = JsonSerializer.Deserialize<ItemCore>((string)fixture.Query("SELECT item_core FROM character_inventory_items " +
                "WHERE json_extract(item_core,'$.ItemId')=$p0 AND json_extract(item_core,'$.Attr')=225", equipment).Single()[0])!;
            That(saved == core with { Attr = 0xE1 }, "真实机器保存完整装备核心，只修改增幅等级");
            peer.Send(21, Build(writer => { writer.Write(490013733); writer.Write(1); writer.Write(400000099); writer.Write(400001108); }));
            That(peer.Expect(1,21).Body[0] == 1, "旧版权能碎片通过原生商店请求兑换材料礼盒");
            peer.Expect(0,14); peer.Barrier();
            That(fixture.Query("SELECT count FROM item_purchase_counts WHERE item_id=490013733") is [[1L]],
                "旧版兑换同时保存原账号累计限购，不另建奖励或材料系统");
        }
        TcpPeer Connect()
        {
            var peer = Open(fixture);
            peer.ExpectedOpenEvents = [282,2449,414,181,2522,2532,266];
            peer.ExpectedActiveEvents = [2522,2395];
            return peer;
        }
    }
}
