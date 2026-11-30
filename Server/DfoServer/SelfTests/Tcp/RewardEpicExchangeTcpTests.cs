using System.Buffers.Binary;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// CMD1572 的九字节原生包：mode0 且目标 0 保留源实例；mode1 且目标 0 兑换材料。
internal static class RewardEpicExchangeTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        Inventory.EpicExchangeTests.Run(resources.Towns, resources.Characters, resources.ItemResources);
        var itemResources = resources.ItemResources;
        var catalog = itemResources.Items;
        var config = itemResources.EpicExchanges;
        const int keepId = 100050817;
        int materialId = config.Groups[0].RewardItemIds[1];
        int lockedId = config.Groups[0].RewardItemIds[2];
        int expiredId = config.Groups[0].RewardItemIds[3];
        int cargoId = config.Groups[0].RewardItemIds[4];
        int weaponId = itemResources.Boosters.Get(10308715).Selection!.Categories.SelectMany(category => category.Rewards).First().ItemId;
        That(new[] { keepId, materialId, lockedId, expiredId, cargoId, weaponId, 10308715 }.Distinct().Count() == 7,
            "奖励交换夹具的源、材料和武器编号互不重叠");

        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "reward-epic-exchange"), resources: resources);
        var repo = new CharacterRepository(fixture.Database);
        var owners = new AccountOwners();
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var keepCore = InventoryRewardGrantService.Create(catalog.Get(keepId)) with
            {
                Attr = 7, Durability = 41, AmplifyType = 1, AmplifyValue = 12, GenuineUpgrade = 3,
                EnchantUpgrade = 2, Extension119 = 0x15, EmblemSocketCount = 1, Emblem1 = 100, Rune = 3,
                Random0 = new(1, 2, 3), DisjointForbidden = true, DestructionSoulForbidden = true,
                EpicExchangeOrigin = new(1, 10308715)
            };
            keepCore.Validate();
            repo.Create(owner, new("RewardEpic", resources.Towns.Room, resources.Towns.InitialReturn)
            {
                Job = 15, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(15).Skills,
                Inventory = new([
                    new(0, Bag(9), keepCore),
                    new(0, Bag(10), InventoryRewardGrantService.Create(catalog.Get(materialId))),
                    new(0, Bag(11), InventoryRewardGrantService.Create(catalog.Get(lockedId)) with { EquipmentLockId = 1 }),
                    new(0, Bag(12), InventoryRewardGrantService.Create(catalog.Get(expiredId)) with { ExpireTime = 1 }),
                    new(0, new(InventoryListType.PersonalCargo, 0), InventoryRewardGrantService.Create(catalog.Get(cargoId))),
                    new(0, Bag(65), new ItemCore(10308715, catalog.Get(10308715).Kind, 1))
                ])
            });
        }

        var keep = fixture.Query("""
            SELECT i.item_uid, i.item_core, s.list_type, s.slot_index
            FROM character_inventory_items i
            JOIN character_inventory_slots s ON s.item_uid=i.item_uid
            WHERE json_extract(i.item_core,'$.ItemId')=$p0
            """, keepId).Single();
        long keepUid = Convert.ToInt64(keep[0]);
        string keepCoreJson = (string)keep[1];
        That(Convert.ToInt32(keep[2]) == 0 && Convert.ToInt32(keep[3]) == 9, "保留源位于主背包槽位 9");

        await fixture.StartAsync();
        // 夹具保留锁定源；选角在 950 之前恢复 ITEM_LOCK_LIST，不改变后续 1572 断言。
        (byte, ushort)[] lockedSource = [(0, 251)];
        string baseline;
        using (var peer = Open(fixture))
        {
            peer.Select(inventoryNotices: lockedSource);
            peer.Barrier();
            baseline = Snapshot();
            Send(peer, keepId, 0, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 1 }), "保留装备的成功 ACK 只有 01");
            peer.Barrier();
            That(Snapshot() == baseline && SameKeep(), "保留不改原装备、审计、revision 和 UID 序列");
            Send(peer, keepId, 0, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 1 }), "重复原生保留仍然成功");
            peer.Barrier();
            That(Snapshot() == baseline && Rows(keepId) == 1, "重复保留不复制、不重建源装备");

            fixture.Sql("CREATE TRIGGER fail_reward_epic BEFORE INSERT ON inventory_audit_log BEGIN SELECT RAISE(ABORT,'reward epic rollback'); END");
            Send(peer, keepId, 0, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 1 }), "审计写入被拦截时保留仍然成功");
            peer.Barrier();
            That(Snapshot() == baseline, "保留路径没有插入库存审计");
            Send(peer, materialId, 1, 0);
            peer.Closed();
            That(Snapshot() == baseline, "材料兑换事务失败时不消耗源也不发放材料");
        }
        fixture.Sql("DROP TRIGGER fail_reward_epic");

        string committed;
        using (var peer = Open(fixture))
        {
            peer.Select(inventoryNotices: lockedSource);
            peer.Barrier();
            That(Snapshot() == baseline && SameKeep(), "回滚后重连仍是原来的源装备");
            Send(peer, materialId, 1, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 1 }), "mode1 且目标 0 的材料兑换成功");
            Drain(peer);
            That(Rows(materialId) == 0 && Material(10306750) == 48 && SameKeep() && Rows(keepId) == 1,
                "材料兑换只消耗对应源并发放 48 个 10306750，保留装备不变");
            Send(peer, 10308715, 0, weaponId);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 1 }), "mode0 选择另一件武器成功");
            if (itemResources.EpicCollectionNativeBox is null &&
                itemResources.EpicCollection?.Resolve(weaponId) is > 0 and var collectedId)
            {
                peer.Expect(0, 14);
                peer.Expect(0, 1030, [3, 0, 0, 0, 0, 0, 1, 0]);
                peer.Expect(0, 1030, [2, 0, 0, 0, 0, 0, 1, 0]);
                peer.Expect(0, 1030, [1, 0, 0, 0, 0, 0, 1, 1, .. Build(writer => writer.Write(collectedId))]);
            }
            Drain(peer);
            That(Rows(10308715) == 0 && Rows(weaponId) == 1 && SameKeep(), "武器选择消耗礼盒并保留原装备");

            committed = Snapshot();
            Send(peer, lockedId, 0, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 0, 4, 0 }), "锁定源拒绝");
            Send(peer, expiredId, 0, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 0, 4, 0 }), "过期源拒绝");
            Send(peer, cargoId, 1, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 0, 4, 0 }), "仓库中的源不能兑换");
            Send(peer, keepId, 0, 10400);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 0, 4, 0 }), "错误装备目标拒绝");
            Send(peer, config.Groups[1].RewardItemIds[0], 0, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 0, 4, 0 }), "背包中不存在的奖励编号拒绝");
            peer.Barrier();
            That(Snapshot() == committed && SameKeep() && Material(10306750) == 48 && Rows(weaponId) == 1,
                "拒绝不回滚已经提交的材料与武器，也不改保留装备");
            Send(peer, keepId, 0, 0);
            That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[] { 1 }), "材料与武器提交后再次保留仍然不新建");
            peer.Barrier();
            That(Snapshot() == committed && Rows(keepId) == 1, "再次保留不增加 UID");
            committed = Snapshot();
        }
        using (var peer = Open(fixture))
        {
            peer.Select(inventoryNotices: lockedSource);
            peer.Barrier();
            That(Snapshot() == committed && SameKeep() && Rows(keepId) == 1 && Material(10306750) == 48 && Rows(weaponId) == 1,
                "重连后保留装备、材料余额和所选武器都还在");
            peer.Send(1572, new byte[8]);
            peer.Closed();
            That(Snapshot() == committed, "截断的九字节请求关闭连接且不改资产");
        }
        await fixture.StopAsync();
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "奖励史诗交换 TCP 数据库完整性");

        string Snapshot() => JsonSerializer.Serialize(fixture.Query("SELECT revision FROM characters")) +
            JsonSerializer.Serialize(fixture.Query("""
                SELECT i.item_uid, s.list_type, s.slot_index, i.item_core
                FROM character_inventory_items i
                JOIN character_inventory_slots s ON s.item_uid=i.item_uid
                ORDER BY i.item_uid
                """)) +
            JsonSerializer.Serialize(fixture.Query("SELECT item_id,balance FROM account_material_balances ORDER BY item_id")) +
            JsonSerializer.Serialize(fixture.Query("SELECT count(*) FROM inventory_audit_log")) +
            JsonSerializer.Serialize(fixture.Query("SELECT count(*) FROM account_material_audit")) +
            JsonSerializer.Serialize(fixture.Query("SELECT seq FROM sqlite_sequence WHERE name='character_inventory_items'"));
        bool SameKeep()
        {
            var row = fixture.Query("""
                SELECT i.item_core, s.list_type, s.slot_index
                FROM character_inventory_items i
                JOIN character_inventory_slots s ON s.item_uid=i.item_uid
                WHERE i.item_uid=$p0
                """, keepUid).Single();
            return (string)row[0] == keepCoreJson && Convert.ToInt32(row[1]) == 0 && Convert.ToInt32(row[2]) == 9;
        }
        long Rows(int itemId) => Convert.ToInt64(fixture.Query(
            "SELECT count(*) FROM character_inventory_items WHERE json_extract(item_core,'$.ItemId')=$p0", itemId)[0][0]);
        long Material(int itemId)
        {
            long wallet = Convert.ToInt64(fixture.Query(
                "SELECT COALESCE(SUM(balance),0) FROM account_material_balances WHERE item_id=$p0", itemId)[0][0]);
            long stacks = Convert.ToInt64(fixture.Query(
                "SELECT COALESCE(SUM(json_extract(item_core,'$.Value')),0) FROM character_inventory_items WHERE json_extract(item_core,'$.ItemId')=$p0",
                itemId)[0][0]);
            return wallet + stacks;
        }
    }

    static InventorySlot Bag(short slot) => new(InventoryListType.Main, slot);
    static void Send(TcpPeer peer, int source, byte mode, int target)
    {
        byte[] body = new byte[9];
        BinaryPrimitives.WriteInt32LittleEndian(body, source);
        body[4] = mode;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(5), target);
        peer.Send(1572, body);
    }
    static void Drain(TcpPeer peer) => peer.Barrier(packet =>
        That(packet.Opcode is 14 or 563 or 1460 or 1461, "提交后的通知只应是背包差量或账号材料，实际 opcode=" + packet.Opcode));
}
