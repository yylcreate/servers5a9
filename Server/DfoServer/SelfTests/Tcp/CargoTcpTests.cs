using static DfoServer.Testing.CashMileageTcpChecks;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class CargoTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var itemResources = resources.ItemResources;
        Inventory.CargoTests.RunCore();
        Inventory.CargoTests.Run(resources.Towns, resources.Characters, itemResources);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "cargo"), resources: resources);
        var characters = resources.Characters;
        var towns = resources.Towns;
        var owners = new AccountOwners();
        var repo = new CharacterRepository(fixture.Database);
        int weaponId = characters.Get(0).Equipment.Single(item => item.Slot == 12).Template.Id;
        long weaponUid;
        string weaponCore;
        long mirrorUid;
        const int beadId = 10094768;
        long beadUid;
        short beadSlot;
        short stepSlot;
        string beadCore;
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var current = repo.Create(owner, new("CargoTcp", towns.Room, towns.InitialReturn)
            {
                Level = 60, AcceptedStoryLevel = 1, Skills = characters.Get(0).Skills,
                Inventory = InventoryRewardGrantService.CreateStarter(characters.Get(0))
            });
            var items = new InventoryService(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
            current = InventoryService.Commit(repo, owner, current, items.Grant(current, [new(0, 20_000_000), new(3299, 600)]));
            // 模拟旧存档中的工具；新获得入口会立即扩容，不再产生此实体。
            current = repo.CommitInventory(owner, current, new(current.Inventory, current.Inventory with
                { Items = current.Inventory.Items.Add(new(0, new(InventoryListType.Main, 65), new(6, GameWorld.Items.ItemKind.Consumable, 1))) }, "legacy_cargo_tool_fixture"));
            current = InventoryService.Commit(repo, owner, current, items.Grant(current, [new(10007903, 1)]));
            stepSlot = current.Inventory.Items.Single(item => item.Core.ItemId == 10007903).Position.Index;
            That(current.Inventory.CargoCapacity == 8, "逐档券沿普通获取入口生成实体，不在获取时提前扩容");
            current = InventoryService.Commit(repo, owner, current, items.Grant(current, [new(beadId, 2)]));
            var bead = current.Inventory.Items.Single(item => item.Core.ItemId == beadId);
            beadUid = bead.Uid;
            beadSlot = bead.Position.Index;
            beadCore = JsonSerializer.Serialize(bead.Core);
            current = InventoryService.Commit(repo, owner, current, new CurrencyService(itemResources.GoldLimits).Grant(current, CurrencyKind.Cera, 5000));
            var weapon = current.Inventory.Find(new(InventoryListType.Equipment, 12))!;
            var core = weapon.Core with { Attr = 11, Rune = 3, AmplifyValue = 25, Random0 = new(1, 2, 3), Extension114 = new(1, 222) };
            current = repo.CommitInventory(owner, current, new(current.Inventory,
                current.Inventory with { Items = current.Inventory.Items.Replace(weapon, weapon with { Core = core }) }, "cargo_fixture"));
            current = InventoryService.Commit(repo, owner, current, items.Move(current,
                new(new(InventoryListType.Equipment, 12), weaponId, 1, new(InventoryListType.Main, 9), 0, 0, -1, 0, 0)));
            weaponUid = weapon.Uid;
            weaponCore = JsonSerializer.Serialize(core);
            current = repo.CommitInventory(owner, current, new(current.Inventory,
                current.Inventory with { Items = current.Inventory.Items.Add(new(0, new(InventoryListType.Main, 13), core)) }, "cargo_echo_fixture"));
            mirrorUid = current.Inventory.Find(new(InventoryListType.Main, 13))!.Uid;
            repo.Create(owner, new("CargoSibling", towns.Room, towns.InitialReturn) { AcceptedStoryLevel = 1 });
            var couponCore = InventoryRewardGrantService.Create(itemResources.Items.Get(490705134));
            var couponHolder = repo.Create(owner, new("CargoCoupon", towns.Room, towns.InitialReturn)
            {
                Level = 1, AcceptedStoryLevel = 1,
                Inventory = new([new(0, new(InventoryListType.Main, 65), couponCore), new(0, new(InventoryListType.Main, 66), couponCore)])
            });
            That(couponHolder.Inventory.Items.Length == 2 && couponHolder.Inventory.Items.All(item => item.Core.Count == 1),
                "按真实stack limit逐槽准备两张独立工具，不忽略超上限发奖拒绝");
        }
        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            var entered = peer.Select();
            Bytes(entered[6].Body, [2, 8, 0, 0, 0, 0], "Client personal cargo includes its auxiliary count after the empty list");
            Bytes(entered[7].Body, [12, 0, 0, 0, 0, 0, 0, 0, 0], "closed account cargo initializes zero money and no items");
            peer.Send(305);
            peer.Expect(1, 305, [1]);
            ExpectGold(peer, 19_900_000);
            Cargo(peer.Expect(0, 13).Body, 12, 1, 0, 0);
            peer.Barrier();
            That(fixture.Query("SELECT capacity FROM account_cargo") is [[1L]],
                "305开通一格并同步实际费用与权威容量");
            peer.Send(305);
            peer.Expect(1, 305, [0, 20, 0]);
            peer.Barrier();
            peer.Send(306);
            peer.Expect(1, 306, [1]);
            ExpectGold(peer, 17_900_000);
            Cargo(peer.Expect(0, 13).Body, 12, 8, 0, 0);
            peer.Barrier();
            That(fixture.Query("SELECT capacity FROM account_cargo") is [[8L]],
                "原生306由客户端推进八格，随后的第七格存取无需重选角色");
            peer.Send(307, Build(w => w.Write(1000)));
            peer.Expect(1, 307, [1, 232, 3, 0, 0]);
            ExpectGold(peer, 17_899_000);
            peer.Send(308, Build(w => w.Write(250)));
            peer.Expect(1, 308, [1, 238, 2, 0, 0]);
            ExpectGold(peer, 17_899_250);
            peer.Send(308, Build(w => w.Write(751)));
            peer.Expect(1, 308, [0, 10, 0]);
            peer.Barrier();
            Transfer(peer, 0, 121, 3299, 2, 2, 1, 0, 2);
            That(U32(peer.Expect(0, 14).Body, 9) == 598 && peer.Expect(0, 14).Body[0] == 2,
                "个人仓库先保存两件真实材料，不改变后续账号仓库流程余额");
            Transfer(peer, 2, 1, 1, 2, 0, 121, 0, 2);
            That(U32(peer.Expect(0, 14).Body, 9) == 600 && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "个人自动取出已占用同模板Main且目标编号0，ACK与实际差量恢复600并清源");
            Transfer(peer, 0, 9, weaponId, 1, 2, 7, 7, 1);
            var main = peer.Expect(0, 14).Body;
            That(main[0] == 0 && U32(main, 5) == uint.MaxValue, "personal deposit clears original physical slot");
            var personal = peer.Expect(0, 14).Body;
            That(personal[0] == 2 && U16(personal, 3) == 7 && U32(personal, 5) == weaponId && personal.Length == 126,
                "personal deposit uses complete 123-byte entry");
            int personalSwapNotices = VerifyCargoSwap(peer, 2, personal[3..]);
            SortPersonal(peer, weaponId);
            peer.Send(20, Convert.FromHexString("06000000100218142000"));
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 2, 16, 0]); peer.Barrier();
            That(fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", weaponUid) is [[var sortedCore]] && Equals(sortedCore, weaponCore),
                "个人仓库真实整理与重复整理保持完整物品核心及UID");
            Transfer(peer, 2, 0, weaponId, 1, 12, 7, 7, 1);
            That(peer.Expect(0, 14).Body[0] == 2, "cross cargo move clears personal");
            var account = peer.Expect(0, 14).Body;
            That(account[0] == 12, "cross cargo move updates account");
            That(fixture.Query("SELECT character_id,item_core FROM character_inventory_items WHERE item_uid=$p0", weaponUid) is [[DBNull, var saved]] &&
                Equals(saved, weaponCore), "account storage changes owner while preserving complete core and UID");
            int accountSwapNotices = VerifyCargoSwap(peer, 12, account[3..]);
            That(personalSwapNotices == 0 && accountSwapNotices == 0,
                $"两仓整件互换仅由ACK19搬移已有物品，不补14/1681获得通知：个人{personalSwapNotices}，账号{accountSwapNotices}");
            peer.Send(20, Build(w => { w.Write(8); w.Write(new byte[] { 8, 20, 16, 12, 24, 0, 32, 0 }); }));
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 12, 16, 0]);
            var sorted = peer.Expect(0, 13).Body;
            Cargo(sorted, 12, 8, 750, 1);
            That(U16(sorted, 9) == 0 && U32(sorted, 11) == weaponId,
                "账号仓库整理用NOTI13把武器落到槽0，不发14/1681新物品标记");
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "账号仓库整理之后不再补差量"));
            Transfer(peer, 0, 121, 3299, 17, 12, 1, 1, 17);
            That(peer.Expect(0, 14).Body[0] == 0 && peer.Expect(0, 14).Body[0] == 12, "partial deposit updates both stacks");
            Transfer(peer, 0, 121, 3299, 2, 12, 7, 0, 2, actualTargetSlot: 1);
            That(peer.Expect(0, 14).Body[0] == 0 && U32(peer.Expect(0, 14).Body, 9) == 19,
                "deposit into an empty requested slot merges into existing account stack");
            That(fixture.Query("SELECT COUNT(*) FROM character_inventory_slots WHERE list_type=12 AND slot_index=7") is [[0L]],
                "automatic merge does not allocate requested target slot seven");
            Transfer(peer, 12, 1, 1, 0, 0, 121, 0, 19);
            That(U32(peer.Expect(0, 14).Body, 9) == 600 && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "partial withdrawal merges full quantity and clears account stack");
            // #1308：取出拖到已占用背包格与反向存入一致——同模板自动堆叠，否则改投第一个可用背包格。
            var occupiedMainSlots = () => fixture.Query(
                    "SELECT slot_index FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0", peer.Id)
                .Select(row => checked((short)(long)row[0])).ToHashSet();
            var occupiedBefore = occupiedMainSlots();
            short takeoutTarget = (short)Enumerable.Range(3, 5).First(index => !occupiedBefore.Contains((short)index));
            const string mainValue = "SELECT json_extract(i.item_core,'$.Value') FROM character_inventory_items i " +
                "JOIN character_inventory_slots s USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=0 AND s.slot_index=$p1";
            void DrainMoveDeltas() => peer.Barrier(packet => That(packet.Kind == 0 && packet.Opcode is 13 or 14 or 1681,
                $"取出及其恢复的移格只补快捷栏投影、库存差量或新堆获得播报；实际kind={packet.Kind} opcode={packet.Opcode} bytes={packet.Body.Length}"));
            Transfer(peer, 0, beadSlot, beadId, 1, 12, takeoutTarget, takeoutTarget, 1);
            DrainMoveDeltas();
            Transfer(peer, 0, 121, 3299, 5, 0, takeoutTarget, 0, 5);
            DrainMoveDeltas();
            That(fixture.Query(mainValue, peer.Id, takeoutTarget) is [[5L]], "同模板堆先落位到目标背包格");
            Transfer(peer, 0, 121, 3299, 7, 12, 1, 1, 7);
            DrainMoveDeltas();
            // 取出发送器029E10D0按目标格号从源仓库读模板回显，此处客户端写账号仓库同号格的宝珠编号。
            Transfer(peer, 12, 1, 1, 7, 0, takeoutTarget, beadId, 7);
            That(U32(peer.Expect(0, 14).Body, 9) == 12 && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "取出拖到已有相同物品格接受源仓库同号格模板回显并自动堆叠");
            Transfer(peer, 12, takeoutTarget, takeoutTarget, 1, 0, beadSlot, 0, 1);
            That(U32(peer.Expect(0, 14).Body, 9) == 2 && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "回显格中的不同物品按0编号正常取回并合堆");
            Transfer(peer, 0, takeoutTarget, 3299, 12, 0, 121, 3299, 12);
            DrainMoveDeltas();
            That(fixture.Query(mainValue, peer.Id, 121) is [[600L]], "目标格材料回合并入原堆恢复夹具");
            // 已有同模板堆时，取出拖到不同物品占用格并入已有堆而非目标格。
            Transfer(peer, 0, 121, 3299, 4, 12, 1, 1, 4);
            DrainMoveDeltas();
            Transfer(peer, 12, 1, 1, 4, 0, 13, 0, 4, actualTargetSlot: 121);
            DrainMoveDeltas();
            That(fixture.Query(mainValue, peer.Id, 121) is [[600L]] &&
                fixture.Query("SELECT COUNT(*) FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=13",
                    peer.Id) is [[1L]],
                "取出拖到不同物品占用格并入已有同模板堆，不覆盖被占目标格");
            // 无同模板可并的装备改投第一个可用背包格；ACK19回写实际落点。
            peer.Send(19, Build(w =>
            {
                w.Write((byte)12); w.Write((short)0); w.Write(weaponId); w.Write(1);
                w.Write((byte)0); w.Write((short)13); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
            }));
            var relocatedAck = peer.Expect(1, 19).Body;
            That(relocatedAck[0] == 1 && relocatedAck[1] == 12 && U16(relocatedAck, 2) == 0 &&
                U32(relocatedAck, 4) == 1 && relocatedAck[8] == 0 && U16(relocatedAck, 9) != 13,
                "无同模板可取物拖到占用格不再拒绝，ACK19回写改投的实际落点");
            short relocated = checked((short)U16(relocatedAck, 9));
            DrainMoveDeltas();
            That(fixture.Query("SELECT COUNT(*) FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=$p1",
                    peer.Id, relocated) is [[1L]] &&
                fixture.Query("SELECT character_id FROM character_inventory_items WHERE item_uid=$p0", weaponUid) is [[long _]],
                "装备改投后落在ACK回写格，UID与完整核心归属不变");
            Transfer(peer, 0, relocated, weaponId, 1, 12, 0, 0, 1);
            DrainMoveDeltas();
            That(fixture.Query("SELECT COUNT(*) FROM character_inventory_slots WHERE list_type=12 AND slot_index=0") is [[1L]],
                "武器放回账号仓库槽0恢复夹具");
            peer.Send(408, Build(w => w.Write(stepSlot)));
            peer.Expect(1, 408, [1]);
            That(U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue, "逐档券成功后清空真实来源槽");
            peer.Expect(0, 66, [1, 0, 24, 0]);
            Cargo(peer.Expect(0, 13).Body, 2, 24, 0, 0);
            peer.Send(408, Build(w => w.Write(stepSlot)));
            peer.Expect(1, 408, [0, 17, 0]);
            peer.Send(408, [65, 0]);
            peer.Expect(1, 408, [1]);
            That(U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue, "personal upgrade consumes the requested tool");
            peer.Expect(0, 66, [1, 0, 40, 0]);
            Cargo(peer.Expect(0, 13).Body, 2, 40, 0, 0);
            peer.Send(408, [65, 0]);
            peer.Expect(1, 408, [0, 17, 0]);
            peer.Barrier();
            peer.Send(713, [12, 0, 0]);
            peer.Expect(1, 713, [1, 12, 0, 0]);
            var mileage = MileageBefore(fixture, ExpectedCashMileage(itemResources.CashShop.Product(100534)!));
            peer.Send(64, CargoPurchaseTcpTests.Purchase(100534));
            That(peer.Expect(1, 64).Body[0] == 1, "付费仓库档经真实商城商品购买");
            peer.Expect(0, 53, [1, 184, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            MileageAfter(peer, fixture, mileage);
            Cargo(peer.Expect(0, 13).Body, 12, 16, 750, 1);
            peer.Expect(1, 713, [1, 12, 0, 0]);
            peer.Send(306);
            peer.Expect(1, 306, [1]);
            That(U32(peer.Expect(0, 14).Body, 9) == 350, "material upgrade charges 250 from inventory");
            Cargo(peer.Expect(0, 13).Body, 12, 24, 750, 1);
            peer.Expect(1, 713, [1, 12, 0, 0]);
            peer.Barrier();
            That(fixture.Query("SELECT capacity,gold FROM account_cargo") is [[24L,750L]] &&
                fixture.Query("SELECT count(*) FROM character_inventory_slots WHERE list_type=12") is [[1L]],
                "材料扩容发布实际材料及容量，保留已有仓库物品、金币并恢复锁");
            Transfer(peer, 0, 121, 3299, 1, 12, 13, weaponId, 1);
            That(peer.Expect(0, 14).Body[0] == 0 && peer.Expect(0, 14).Body[0] == 12,
                "升级同连接立即存入仓库槽13，接受源Main槽13的装备编号回显");
            peer.Barrier();
            That(fixture.Query("SELECT json_extract(item_core,'$.ItemId'),json_extract(item_core,'$.Value') FROM character_inventory_items " +
                "JOIN character_inventory_slots USING(item_uid) WHERE list_type=12 AND slot_index=13") is [[3299L,1L]] &&
                fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", mirrorUid) is [[var mirrorCore]] && Equals(mirrorCore, weaponCore),
                "真正入库的是请求材料，不误移动或修改被回显的主背包装备及其完整属性");
            Transfer(peer, 12, 13, 13, 1, 0, 121, 3299, 1);
            That(U32(peer.Expect(0, 14).Body, 9) == 350 && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "回显存入后仍可取回并合堆，源仓库槽清空且数量守恒");
            peer.Barrier();
            peer.Send(7);
            peer.Expect(1, 7, [1]);
            peer.Expect(0, 2);
            var sibling = peer.Select(1, inventoryNotices: [(1, 713)]);
            Cargo(sibling[6].Body, 2, 8, 0, 0);
            Cargo(sibling[7].Body, 12, 24, 750, 1);
            Transfer(peer, 12, 0, weaponId, 1, 0, 3, 0, 1);
            That(peer.Expect(0, 13).Body[0] == 0 && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "装备取入快捷栏发布已提交主背包全量，账号仓库源槽清空");
            peer.Expect(1, 714, [1, 0, 3, 0]);
            peer.Send(308, Build(w => w.Write(750)));
            peer.Expect(1, 308, [1, 0, 0, 0, 0]);
            ExpectGold(peer, 750);
            peer.Barrier();
            That(fixture.Query("SELECT character_id,item_core FROM character_inventory_items WHERE item_uid=$p0", weaponUid) is [[long id, var core]] &&
                id == peer.Id && Equals(core, weaponCore), "sibling becomes sole owner of same UID and complete core");
        }
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(1);
            That(U32(entry[4].Body, 376) == weaponId && U16(entry[4].Body, 374) == 3, "reconnect restores sibling equipment in quick bar");
            Cargo(entry[7].Body, 12, 24, 0, 0);
            peer.Barrier();
            Transfer(peer, 0, 3, weaponId, 1, 2, 7, 7, 1);
            That(U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue && peer.Expect(0, 13).Body[0] == 0,
                "装备离开快捷栏先清空格再发布已提交主背包全量");
            peer.Expect(0, 14);
            SortPersonal(peer, weaponId);
        }
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(1);
            Cargo(entry[6].Body, 2, 8, 0, 1);
            That(U16(entry[6].Body, 5) == 0 && U32(entry[6].Body, 7) == weaponId,
                "重登回放个人仓库整理后的槽0，不恢复旧槽7");
            using var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { });
            var restored = repo.LoadCharacter(owner, 1).Inventory.Find(new(InventoryListType.PersonalCargo, 0));
            That(restored?.Uid == weaponUid && JsonSerializer.Serialize(restored.Core) == weaponCore,
                "个人仓库整理后重登保持同一UID及完整属性");
            peer.Barrier();
        }
        using (var peer = Open(fixture))
        {
            peer.Select(0);
            Transfer(peer, 0, beadSlot, beadId, 2, 12, 0, 0, 2);
            That(U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue && U32(peer.Expect(0, 14).Body, 5) == beadId,
                "真实宝珠10094768从背包存入账号仓库，成功后清空源槽并发布完整目标");
            peer.Barrier();
            That(fixture.Query("SELECT character_id,item_core FROM character_inventory_items WHERE item_uid=$p0", beadUid) is [[DBNull, var stored]] &&
                Equals(stored, beadCore), "宝珠入库仅改变owner，同一UID、数量和完整核心不变");
        }
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(1);
            Cargo(entry[7].Body, 12, 24, 0, 1);
            That(U32(entry[7].Body, 11) == beadId, "同账号另一角色重登后可见原宝珠，而非只刷新当前界面");
            Transfer(peer, 12, 0, beadId, 2, 0, 65, 0, 2);
            That(U32(peer.Expect(0, 14).Body, 5) == beadId && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "另一角色可取出同一宝珠，账号源槽清空");
            peer.Barrier();
            That(fixture.Query("SELECT character_id,item_core FROM character_inventory_items WHERE item_uid=$p0", beadUid) is [[long id, var taken]] &&
                id == peer.Id && Equals(taken, beadCore), "宝珠跨角色取回仍只有一个owner，交易次数、数量和完整核心保持");
        }
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(1);
            Cargo(entry[7].Body, 12, 24, 0, 0);
            using var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { });
            var restored = repo.LoadCharacter(owner, 1).Inventory.Find(new(InventoryListType.Main, 65));
            That(restored?.Uid == beadUid && JsonSerializer.Serialize(restored.Core) == beadCore,
                "宝珠取回后再次登录保持同一UID及完整核心，不在账号仓库重复出现");
            peer.Barrier();
        }
        byte[] AccountToolUse(short slot, uint argument = 0) => Build(w =>
        {
            w.Write(slot); w.Write((byte)0); w.Write(0u); w.Write(149u); w.Write(argument); w.Write(0u);
        });
        string ToolState() => string.Join('\n', new[] { "characters", "account_cargo", "character_inventory_items", "inventory_audit_log", "cargo_audit_log", "account_wallets" }
            .Select(table => fixture.Snapshot("SELECT * FROM " + table)));
        fixture.Sql("CREATE TRIGGER reject_account_tool BEFORE UPDATE OF capacity ON account_cargo WHEN NEW.capacity>OLD.capacity BEGIN SELECT RAISE(ABORT,'account tool rollback'); END");
        string beforeTool;
        using (var peer = Open(fixture))
        {
            peer.Select(2); peer.Barrier(); beforeTool = ToolState();
            peer.Send(515, AccountToolUse(65)); peer.Closed();
        }
        That(ToolState() == beforeTool, "真实SQL扩容失败时工具、容量、版本和审计同事务回滚，不发布成功");
        fixture.Sql("DROP TRIGGER reject_account_tool");
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(2);
            Cargo(entry[7].Body, 12, 24, 0, 0);
            peer.Barrier();
            string fees = fixture.Snapshot("SELECT * FROM account_wallets") + fixture.Snapshot("SELECT gold FROM characters WHERE id=$p0", peer.Id);
            string unchanged = ToolState();
            peer.Send(515, AccountToolUse(65, 1));
            peer.Expect(1, 515, [0, 0, 0, 65, 0, 0, 149]);
            peer.Barrier();
            That(ToolState() == unchanged, "149非零参数不消费或改动资产");
            foreach (var (slot, capacity) in new (short, ushort)[] { (65, 32), (66, 40) })
            {
                peer.Send(515, AccountToolUse(slot));
                peer.Expect(1, 515, Build(w => { w.Write((byte)1); w.Write(slot); w.Write((byte)0); w.Write(149u); }));
                Cargo(peer.Expect(0, 13).Body, 12, capacity, 0, 0);
                peer.Barrier(packet => That(packet.Opcode != 14, "149成功ACK已扣源，不再重复发送源14或费用差量"));
                That(fixture.Query("SELECT capacity FROM account_cargo") is [[long savedCapacity]] && savedCapacity == capacity,
                    "账号逐档券免费推进材料档及付费档，容量真实落库");
                string committed = ToolState();
                peer.Send(515, AccountToolUse(slot));
                peer.Expect(1, 515, Build(w => { w.Write((byte)0); w.Write((ushort)0); w.Write(slot); w.Write((byte)0); w.Write((byte)149); }));
                peer.Barrier();
                That(ToolState() == committed, "源耗尽后的重复请求不消费另一槽券或再次扩容");
            }
            That(fees == fixture.Snapshot("SELECT * FROM account_wallets") + fixture.Snapshot("SELECT gold FROM characters WHERE id=$p0", peer.Id),
                "账号逐档券不扣角色金币、材料或账号点券");
            That(fixture.Query("SELECT count(*) FROM character_inventory_items WHERE character_id=$p0 AND json_extract(item_core,'$.ItemId')=490705134", peer.Id)
                is [[0L]], "两张工具均只消费一次，重复请求不扩大金库");
        }
        using (var peer = Open(fixture))
        {
            Cargo(peer.Select(1)[7].Body, 12, 40, 0, 0);
            peer.Barrier();
        }
        short silverKitSlot, silverTicketSlot, goldSlot;
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var items = new InventoryService(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
            var current = repo.LoadCharacter(owner, 0);
            var granted = items.Grant(current, [new(490001422, 1), new(490705126, 1), new(490705125, 1)]);
            That(granted.Accepted, "发放银质升级工具、黄金扩展券与银质扩展券");
            current = InventoryService.Commit(repo, owner, current, granted);
            silverKitSlot = current.Inventory.Items.Single(item => item.Core.ItemId == 490001422).Position.Index;
            goldSlot = current.Inventory.Items.Single(item => item.Core.ItemId == 490705126).Position.Index;
            silverTicketSlot = current.Inventory.Items.Single(item => item.Core.ItemId == 490705125).Position.Index;
        }
        using (var peer = Open(fixture))
        {
            var entered = peer.Select(0);
            Cargo(entered[6].Body, 2, 40, 0, 0);
            peer.Barrier();
            byte[] BoosterOpen(short slot) => Build(w => { w.Write(slot); w.Write(1); });
            byte[] BoosterAck(int itemId, short slot, int rewardId) => Build(w =>
            {
                w.Write((byte)1); w.Write((byte)0); w.Write(itemId); w.Write(slot);
                w.Write(0); w.Write(0); w.Write((ushort)1); w.Write(rewardId); w.Write(1);
            });
            peer.Send(160, BoosterOpen(silverKitSlot));
            peer.Expect(1, 160, BoosterAck(490001422, silverKitSlot, 110));
            var clearSilverKit = peer.Expect(0, 14).Body;
            That(clearSilverKit[0] == 0 && U16(clearSilverKit, 3) == silverKitSlot && U32(clearSilverKit, 5) == uint.MaxValue,
                "已达40格时使用银质金库升级工具正常消费消失，不报未知错误或留下110实体");
            peer.Barrier(packet => That(packet.Opcode is not (66 or 13), "容量未变化时不重发个人仓库扩容通知"));
            peer.Send(160, BoosterOpen(goldSlot));
            peer.Expect(1, 160, BoosterAck(490705126, goldSlot, 68));
            That(U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue, "黄金金库扩展券消费后清空源槽");
            peer.Expect(0, 66, [1, 0, 72, 0]);
            Cargo(peer.Expect(0, 13).Body, 2, 72, 0, 0);
            peer.Barrier();
            peer.Send(160, BoosterOpen(silverTicketSlot));
            peer.Expect(1, 160, BoosterAck(490705125, silverTicketSlot, 110));
            That(U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue, "仓库等级超过银质金库扩展券时使用仍正常消失且不回退容量");
            peer.Barrier(packet => That(packet.Opcode is not (66 or 13), "高于目标档位使用低阶扩展券保持72格且不重发扩容通知"));
            That(fixture.Query("SELECT cargo_capacity FROM characters WHERE id=$p0", peer.Id) is [[72L]] &&
                fixture.Query("SELECT count(*) FROM character_inventory_items WHERE character_id=$p0 AND json_extract(item_core,'$.ItemId') IN (490001422,490705125,490705126,110,68)", peer.Id) is [[0L]],
                "金库扩展券在已达或超过目标档位时消费落库，保持72格且不残留内层服务项");
        }
        await fixture.StopAsync();
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "warehouse transactions preserve database integrity");

        int VerifyCargoSwap(TcpPeer peer, byte list, byte[] weaponEntry)
        {
            Transfer(peer, 0, 121, 3299, 6, list, 1, 0, 6);
            var main = peer.Expect(0, 14).Body;
            var material = peer.Expect(0, 14).Body;
            That(main[0] == 0 && material[0] == list,
                "互换前真实存入材料，跨容器原通知保持");
            peer.Barrier();
            var originalSlots = fixture.Query("SELECT slot_index,item_uid FROM character_inventory_slots WHERE list_type=$p0 AND slot_index IN (1,7) ORDER BY slot_index", list);
            That(originalSlots is [[1L, long], [7L, long originalWeaponUid]] && originalWeaponUid == weaponUid,
                "两仓互换使用真实材料和完整武器实例，不伪造客户端槽位");
            string Assets() => fixture.Snapshot("SELECT item_uid,character_id,account,item_core FROM character_inventory_items ORDER BY item_uid") +
                fixture.Snapshot("SELECT gold FROM characters ORDER BY id") + fixture.Snapshot("SELECT capacity,gold FROM account_cargo") +
                fixture.Snapshot("SELECT * FROM account_wallets");
            string assets = Assets();
            int notices = 0;
            // 两个仓库都实际往返后统一断言，失败信息保留双方重复通知数量。
            foreach (var (source, target) in new[] { ((short)7, (short)1), ((short)1, (short)7) })
            {
                Transfer(peer, list, source, weaponId, 1, list, target, 3299, 1);
                peer.Barrier(packet => { if (packet.Kind == 0 && packet.Opcode is 14 or 1681) notices++; });
                var positions = fixture.Query("SELECT slot_index,item_uid FROM character_inventory_slots WHERE list_type=$p0 AND slot_index IN (1,7) ORDER BY slot_index", list);
                That(positions.Length == 2 && Equals(positions[0][1], originalSlots[target == 1 ? 1 : 0][1]) &&
                    Equals(positions[1][1], originalSlots[target == 1 ? 0 : 1][1]) && Assets() == assets,
                    "仓内手动互换精确交换两侧UID位置，完整核心、归属、数量和钱包保持");
            }
            foreach (var (source, target) in new[] { ((short)7, (short)6), ((short)6, (short)7) })
            {
                Transfer(peer, list, source, weaponId, 1, list, target, 0, 1);
                peer.Barrier(packet => That(packet.Kind != 0 || packet.Opcode is not (13 or 14 or 1681),
                    "仓内整件移空格仅ACK，不重建或播报获得"));
                That(fixture.Query("SELECT slot_index FROM character_inventory_slots WHERE item_uid=$p0", weaponUid) is [[long slot]] &&
                    slot == target && Assets() == assets, "仓内移空格保留唯一UID、完整核心、归属及数量资产");
            }
            string State() => fixture.Snapshot() + Assets() +
                fixture.Snapshot("SELECT * FROM character_inventory_slots ORDER BY character_id,list_type,slot_index") +
                fixture.Snapshot("SELECT * FROM inventory_audit_log ORDER BY audit_id") + fixture.Snapshot("SELECT * FROM cargo_audit_log") +
                fixture.Snapshot("SELECT * FROM account_cargo");
            string before = State();
            Transfer(peer, list, 1, 3299, 0, list, 1, 3299, 0);
            peer.Barrier(packet => That(packet.Kind != 0 || packet.Opcode is not (13 or 14 or 1681), "仓内同格零变化只有ACK"));
            That(State() == before, "仓内同格零变化不写库或推进revision");
            peer.Send(19, Build(w =>
            {
                w.Write(list); w.Write((short)1); w.Write(3298); w.Write(1);
                w.Write(list); w.Write((short)3); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
            }));
            peer.Expect(1, 19, [0, 23, 0, list, list]);
            peer.Barrier(packet => That(packet.Kind != 0 || packet.Opcode is not (13 or 14 or 1681), "错误源模板拒绝后不发布物品"));
            That(State() == before, "仓内过时源模板拒绝，不改变数据库或数量资产");
            peer.Send(713, [list, 7, 0]);
            peer.Expect(1, 713, [1, list, 7, 0]);
            peer.Barrier();
            // 普通123B条目offset95为排序锁；独立基准只更新刚设置的锁位。
            var lockedWeaponEntry = (byte[])weaponEntry.Clone();
            lockedWeaponEntry[95] = 1;
            var lockedWeapon = fixture.Snapshot("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", weaponUid);
            long materialUid = (long)originalSlots[0][1];
            Transfer(peer, list, 1, 3299, 2, list, 3, 0, 2);
            FullCounts(4, 2);
            var splitUid = fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE list_type=$p0 AND slot_index=3", list)[0][0];
            That(!Equals(splitUid, materialUid), "仓内拆堆仅新分堆取得新UID");
            Transfer(peer, list, 3, 3299, 1, list, 1, 3299, 1);
            FullCounts(5, 1);
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE list_type=$p0 AND slot_index=3", list)[0][0], splitUid),
                "部分合堆保留源UID");
            Transfer(peer, list, 3, 3299, 0, list, 1, 3299, 1);
            var empty = peer.Expect(0, 14).Body;
            That(empty.Length == 126 && empty[0] == list && U16(empty, 1) == 1 && U16(empty, 3) == 3 && U32(empty, 5) == uint.MaxValue,
                "合堆耗尽仅清仓库源槽，不以正数差量补获目标");
            FullCounts(6, 0);
            That(fixture.Query("SELECT count(*) FROM character_inventory_items WHERE item_uid=$p0", splitUid) is [[0L]],
                "耗尽合堆回收分堆UID，不保留孤儿核心");
            peer.Send(714, [list, 7, 0]);
            peer.Expect(1, 714, [1, list, 7, 0]);
            peer.Barrier();
            That(Assets() == assets, "仓内拆合与锁恢复后完整核心、归属、总数量及钱包回到原值");
            // 仓内拆出多堆后执行 SORT_ITEM，自动合并兼容堆并恢复后续夹具位置。
            Transfer(peer, list, 1, 3299, 2, list, 3, 0, 2);
            peer.Expect(0, 13);
            Transfer(peer, list, 1, 3299, 1, list, 5, 0, 1);
            peer.Expect(0, 13);
            peer.Send(20, Build(w => { w.Write(6); w.Write(new byte[] { 0x10, list, 0x18, 20, 0x20, 0 }); }));
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, list, 16, 0]);
            var coalescedCargo = peer.Expect(0, 13).Body;
            Cargo(coalescedCargo, list, 8, list == 12 ? 750u : 0, 2);
            int coalescedHeader = list == 12 ? 9 : 5;
            That(U16(coalescedCargo, coalescedHeader) == 0 && U32(coalescedCargo, coalescedHeader + 2) == weaponId &&
                U16(coalescedCargo, coalescedHeader + 123) == 1 && U32(coalescedCargo, coalescedHeader + 123 + 2) == 3299 &&
                U32(coalescedCargo, coalescedHeader + 123 + 6) == 6 &&
                fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE list_type=$p0 AND slot_index=1", list) is [[long mergedUid]] &&
                mergedUid == materialUid,
                "仓库整理自动合并分散兼容堆并保留首堆UID " + list);
            peer.Barrier(packet => That(packet.Kind != 0 || packet.Opcode is not (14 or 1681), "仓库整理合并只发NOTI13，不发14/1681"));
            Transfer(peer, list, 0, weaponId, 1, list, 7, 0, 1);
            peer.Barrier();
            Transfer(peer, list, 1, 3299, 6, 0, 121, 3299, 6);
            That(U32(peer.Expect(0, 14).Body, 9) == 600 && U32(peer.Expect(0, 14).Body, 5) == uint.MaxValue,
                "互换回原位后材料正常取回并清仓库源，不改变原后续夹具余额");

            void FullCounts(uint first, uint third)
            {
                var full = peer.Expect(0, 13).Body;
                Cargo(full, list, 8, list == 12 ? 750u : 0, (ushort)(third == 0 ? 2 : 3));
                int offset = list == 12 ? 9 : 5;
                var entries = new List<(short Slot, uint Count)> { (1, first) };
                if (third != 0) entries.Add((3, third));
                foreach (var (slot, count) in entries)
                {
                    var expected = material[3..];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(expected, slot);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(6), count);
                    Bytes(full.AsSpan(offset, 123), expected, "仓内数量重载保留材料完整123字节，仅改变槽位与数量");
                    offset += 123;
                }
                Bytes(full.AsSpan(offset, 123), lockedWeaponEntry, "仓库全量完整保留未移动武器的全部123字节及排序锁");
                peer.Expect(1, 713, [1, list, 7, 0]);
                peer.Barrier(packet => That(packet.Kind != 0 || packet.Opcode is not (13 or 14 or 1681),
                    "数量全量后不补获得通知，未移动武器的排序锁已恢复"));
                That(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE list_type=$p0 AND slot_index=1", list) is [[long uid]] && uid == materialUid &&
                    fixture.Query("SELECT SUM(json_extract(item_core,'$.Value')) FROM character_inventory_items WHERE json_extract(item_core,'$.ItemId')=3299") is [[600L]] &&
                    fixture.Snapshot("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", weaponUid) == lockedWeapon,
                    "拆合堆保留目标UID、材料总量和未移动武器完整带锁核心");
            }
            peer.Barrier();
            return notices;
        }
    }

    static void SortPersonal(TcpPeer peer, int weaponId)
    {
        // 双端实收CMD20，长度前缀6，protobuf字段2=2、3=20、4=0。
        peer.Send(20, Convert.FromHexString("06000000100218142000"));
        peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 2, 16, 0]);
        var sorted = peer.Expect(0, 13).Body;
        Cargo(sorted, 2, 8, 0, 1);
        That(U16(sorted, 5) == 0 && U32(sorted, 7) == weaponId,
            "个人仓库整理回放完整结果，原槽7由全量重载清除");
        peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "个人整理沿全量与锁恢复路径，不重复差量或获得播报"));
    }

    internal static void Transfer(TcpPeer peer, byte source, short sourceSlot, int sourceId, int count, byte target, short targetSlot, int targetId, int moved, short? actualTargetSlot = null)
    {
        peer.Send(19, Build(w =>
        {
            w.Write(source); w.Write(sourceSlot); w.Write(sourceId); w.Write(count);
            w.Write(target); w.Write(targetSlot); w.Write(targetId); w.Write(0); w.Write(-1); w.Write((ushort)0);
        }));
        peer.Expect(1, 19, Build(w =>
        {
            w.Write((byte)1); w.Write(source); w.Write(sourceSlot); w.Write(moved); w.Write(target); w.Write(actualTargetSlot ?? targetSlot);
        }));
    }
    static void Cargo(byte[] body, byte list, ushort capacity, uint gold, ushort count)
    {
        int header = list == 12 ? 9 : 5;
        int tail = list == 2 ? 1 : 0;
        That(body[0] == list && U16(body, 1) == capacity && U16(body, header - 2) == count && body.Length == header + 123 * count + tail,
            "independent cargo capacity, count and complete entry widths");
        if (list == 12)
            That(U32(body, 3) == gold, "account cargo money precedes count");
        else
            That(body[header + 123 * count] == 0, "personal cargo auxiliary count follows all physical entries");
    }
    static void ExpectGold(TcpPeer peer, uint expected)
    {
        var delta = peer.Expect(0, 14).Body;
        That(delta.Length == 126 && delta[0] == 0 && U16(delta, 1) == 1 && U16(delta, 3) == 0 && U32(delta, 9) == expected,
            "gold delta is committed absolute balance");
    }
}
