using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Skills;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using PvfLib;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class InventoryTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        VerifyMaterialSortConditions();
        var itemResources = resources.ItemResources;
        var clock = new InventoryTestClock();
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "inventory"), resources: resources, clock: clock);
        var characters = resources.Characters;
        var towns = resources.Towns;
        var owners = new AccountOwners();
        var repository = new CharacterRepository(fixture.Database);
        ItemTemplate stack, otherStack, material, quest, profession;
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var stacks = PvfScript.List(resources.Archive.ReadText("stackable/stackable.lst")).Keys.Where(id => id > 2)
                .Select(id => TryGet(id)).Where(item => item is { Kind: ItemKind.Consumable, StackLimit: >= 30,
                    IsPremiumService: false, HasAcquisitionEffect: false, Expiration: { AbsoluteTime: 0, Days: 0 } })
                .Take(2).ToArray();
            That(stacks.Length == 2, "背包移动夹具使用两种普通实体堆叠物品");
            stack = stacks[0]!;
            otherStack = stacks[1]!;
            material = PageItem(ItemKind.Material);
            quest = PageItem(ItemKind.Quest);
            profession = PageItem(ItemKind.Profession);
            var character = new GameSession(repository, towns, owner).CreateCharacter("BagStackTest", characters.Get(0));
            var inventory = new InventoryService(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
            var grant = inventory.Grant(character, [new(stack.Id, 20), new(otherStack.Id, 3), new(material.Id, 1), new(quest.Id, 1), new(profession.Id, 1), new(0, 1234)]);
            That(grant.Accepted, "背包移动夹具的实体堆叠与金币整笔发放成功");
            character = InventoryService.Commit(repository, owner, character, grant);
            InventoryService.Commit(repository, owner, character, inventory.Move(character,
                new(new(InventoryListType.Main, 66), otherStack.Id, 0, new(InventoryListType.Main, 67), 0, 0, -1, 0, 0)));
        }
        ItemTemplate? TryGet(int id)
        {
            try
            { return itemResources.Items.Get(id); }
            catch (InvalidDataException) { return null; }
        }
        ItemTemplate PageItem(ItemKind kind)
        {
            var found = PvfScript.List(resources.Archive.ReadText("stackable/stackable.lst")).Keys.Where(id => id > 2)
                .Select(id => TryGet(id)).FirstOrDefault(item => item is { IsPremiumService: false, HasAcquisitionEffect: false, Expiration: { AbsoluteTime: 0, Days: 0 } } &&
                    item.Kind == kind && item.StackLimit >= 1);
            That(found is not null, "背包页整理夹具能取到真实" + kind + "模板");
            return found!;
        }
        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            var entry = peer.Select();
            VerifyItemSpaceSynchronization(fixture, peer);
            That(entry[4].Body.Length == 2465 && U16(entry[4].Body, 3) == 20 && U16(entry[4].Body, 374) == 65 && U32(entry[4].Body, 380) == 20,
                "full inventory contains virtual balances and preseeded stacks");
            var stackUid = fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=65", peer.Id)[0][0];
            var split = MoveItem(0, 65, stack.Id, 7, 0, 66, 0);
            peer.Send(19, split);
            peer.Expect(1, 19, MoveAck(0, 65, 7, 0, 66));
            var full = peer.Expect(0, 13).Body;
            FullStack(full, 65, stack.Id, 13, 1234);
            FullStack(full, 66, stack.Id, 7, 1234);
            string before = Snapshot(fixture);
            peer.Send(19, split);
            peer.Expect(1, 19, [0, 23, 0, 0, 0]);
            peer.Barrier();
            That(Snapshot(fixture) == before, "replayed TCP split causes no duplicate core, audit or revision");
            peer.Send(19, MoveItem(0, 66, stack.Id, 0, 0, 65, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 66, 7, 0, 65));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 66, 0, 255, 255, 255, 255], "页内整堆合并只清空耗尽的源格，不重新标记目标物品");
            FullStack(peer.Expect(0, 13).Body, 65, stack.Id, 20, 1234);
            peer.Send(19, MoveItem(0, 65, stack.Id, 0, 0, 66, 0));
            peer.Expect(1, 19, MoveAck(0, 65, 20, 0, 66));
            peer.Barrier();
            peer.Send(19, MoveItem(0, 66, stack.Id, 0, 0, 67, otherStack.Id));
            peer.Expect(1, 19, MoveAck(0, 66, 1, 0, 67));
            peer.Barrier();
            That(fixture.Query("SELECT s.slot_index,json_extract(i.item_core,'$.ItemId'),json_extract(i.item_core,'$.Value') FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.list_type=0 AND json_extract(i.item_core,'$.Kind')=2 ORDER BY s.slot_index")
                is [[66L, long firstId, 3L], [67L, long secondId, 20L]] && firstId == otherStack.Id && secondId == stack.Id,
                "页内整堆移动及不同模板交换只有ACK，保留完整物品数量");
            peer.Send(19, MoveItem(0, 67, stack.Id, 0, 0, 66, otherStack.Id));
            peer.Expect(1, 19, MoveAck(0, 67, 1, 0, 66));
            peer.Barrier();
            peer.Send(19, MoveItem(0, 66, stack.Id, 0, 0, 65, 0));
            peer.Expect(1, 19, MoveAck(0, 66, 20, 0, 65));
            peer.Barrier();
            peer.Send(19, MoveItem(0, 65, stack.Id, 0, 0, 3, 0));
            peer.Expect(1, 19, MoveAck(0, 65, 20, 0, 3));
            peer.Barrier();
            That(fixture.Query("SELECT s.slot_index FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.list_type=0 AND json_extract(i.item_core,'$.Kind')=2 ORDER BY s.slot_index") is [[3L], [67L]],
                "consumable moves into quick slot without moving the other stack");
            peer.Send(19, MoveItem(0, 3, stack.Id, 0, 0, 67, otherStack.Id));
            peer.Expect(1, 19, MoveAck(0, 3, 1, 0, 67));
            peer.Barrier();
            That(fixture.Query("SELECT s.slot_index,json_extract(i.item_core,'$.ItemId'),json_extract(i.item_core,'$.Value') FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.list_type=0 AND json_extract(i.item_core,'$.Kind')=2 ORDER BY s.slot_index")
                is [[3L, long quickId, 3L], [67L, long pageId, 20L]] && quickId == otherStack.Id && pageId == stack.Id,
                "背包与快捷栏交换只有ACK，不清槽补回物品，并保持各自数量");
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE list_type=0 AND slot_index=67")[0][0], stackUid),
                "整堆移动和交换不重建实例UID");
            before = Snapshot(fixture);
            peer.Send(19, MoveItem(0, 67, stack.Id, 0, 0, 67, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 67, 0, 0, 67));
            peer.Barrier();
            That(Snapshot(fixture) == before, "同格零变化只有ACK，不发送物品差量或写库");
            peer.Send(19, MoveItem(0, 65, 0, 5, 0, 67, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 65, 5, 0, 67));
            full = peer.Expect(0, 13).Body;
            FullStack(full, 65, stack.Id, 5, 1234);
            FullStack(full, 67, stack.Id, 15, 1234);
            peer.Send(19, MoveItem(0, 65, stack.Id, 2, 0, 67, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 65, 2, 0, 67));
            full = peer.Expect(0, 13).Body;
            FullStack(full, 65, stack.Id, 3, 1234);
            FullStack(full, 67, stack.Id, 17, 1234);
            peer.Send(19, MoveItem(0, 65, stack.Id, 0, 0, 67, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 65, 3, 0, 67));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 65, 0, 255, 255, 255, 255], "页内部分合并后耗尽源堆时只清源格");
            FullStack(peer.Expect(0, 13).Body, 67, stack.Id, 20, 1234);
            peer.Barrier();
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE list_type=0 AND slot_index=67")[0][0], stackUid) &&
                fixture.Query("SELECT SUM(json_extract(item_core,'$.Value')) FROM character_inventory_items WHERE character_id=$p0 AND json_extract(item_core,'$.ItemId')=$p1", peer.Id, stack.Id) is [[20L]],
                "拆分合并保留目标UID及物品总量");
            peer.Send(19, MoveItem(0, 67, stack.Id, 7, 0, 4, 0));
            peer.Expect(1, 19, MoveAck(0, 67, 7, 0, 4));
            full = peer.Expect(0, 13).Body;
            FullStack(full, 4, stack.Id, 7, 1234);
            FullStack(full, 67, stack.Id, 13, 1234);
            peer.Send(19, MoveItem(0, 4, stack.Id, 2, 0, 67, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 4, 2, 0, 67));
            full = peer.Expect(0, 13).Body;
            FullStack(full, 4, stack.Id, 5, 1234);
            FullStack(full, 67, stack.Id, 15, 1234);
            peer.Send(19, MoveItem(0, 4, stack.Id, 0, 0, 67, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 4, 5, 0, 67));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 4, 0, 255, 255, 255, 255], "快捷栏合并耗尽只发送无获得效果的清槽条目");
            full = peer.Expect(0, 13).Body;
            FullStack(full, 67, stack.Id, 20, 1234);
            That(!Enumerable.Range(0, U16(full, 3)).Any(index => U16(full, 5 + 123 * index) == 4), "完整载入不保留合并耗尽的快捷栏源堆");
            peer.Barrier();
            peer.Send(19, MoveItem(0, 3, otherStack.Id, 0, 0, 8, 0));
            peer.Expect(1, 19, MoveAck(0, 3, 3, 0, 8));
            peer.Barrier();
            That(fixture.Query("SELECT s.slot_index,json_extract(i.item_core,'$.Value') FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.list_type=0 AND json_extract(i.item_core,'$.ItemId')=$p0", otherStack.Id) is [[8L, 3L]],
                "快捷栏格间整堆移动同样只有ACK，保持实际槽位和数量");
            var consumed = SortPage(peer, 2, 65, stack.Id, 20, "消耗品");
            FullStack(consumed, 8, otherStack.Id, 3, 1234);
            That(!PageSlot(consumed, 67), "消耗品整理把67紧凑到页首，不碰快捷栏");
            // 消耗品拆出多份后执行 SORT_ITEM，应自动合并兼容堆并保留首堆 UID。
            peer.Send(19, MoveItem(0, 65, stack.Id, 7, 0, 66, 0));
            peer.Expect(1, 19, MoveAck(0, 65, 7, 0, 66));
            peer.Expect(0, 13);
            peer.Send(19, MoveItem(0, 65, stack.Id, 5, 0, 68, 0));
            peer.Expect(1, 19, MoveAck(0, 65, 5, 0, 68));
            peer.Expect(0, 13);
            byte[] sortConsumable = [6, 0, 0, 0, 0x10, 0, 0x18, 2, 0x20, 0];
            peer.Send(20, sortConsumable);
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 0, 0x10, 0]);
            var coalescedMain = peer.Expect(0, 13).Body;
            FullStack(coalescedMain, 65, stack.Id, 20, 1234);
            That(!PageSlot(coalescedMain, 66) && !PageSlot(coalescedMain, 68) &&
                Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE list_type=0 AND slot_index=65")[0][0], stackUid),
                "Main消耗品整理自动合并分散兼容堆并保留首堆UID");
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "整理合并堆叠只发NOTI13，不发14/1681新物品标记"));
            peer.Send(20, sortConsumable);
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 0, 0x10, 0]);
            peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681), "整理合并后重复整理零变化"));
            SortPage(peer, 3, 121, material.Id, 1, "材料", 140);
            SortPage(peer, 4, 177, quest.Id, 1, "任务道具", 190);
            SortPage(peer, 10, 233, profession.Id, 1, "副职业", 250);
            peer.Send(19, MoveItem(0, 8, otherStack.Id, 1, 0, 7, 0));
            peer.Expect(1, 19, MoveAck(0, 8, 1, 0, 7));
            full = peer.Expect(0, 13).Body;
            FullStack(full, 8, otherStack.Id, 2, 1234);
            FullStack(full, 7, otherStack.Id, 1, 1234);
            peer.Send(19, MoveItem(0, 7, otherStack.Id, 0, 0, 8, otherStack.Id));
            peer.Expect(1, 19, MoveAck(0, 7, 1, 0, 8));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 7, 0, 255, 255, 255, 255], "快捷栏格间合并只清除耗尽源格");
            FullStack(peer.Expect(0, 13).Body, 8, otherStack.Id, 3, 1234);
            peer.Send(7);
            peer.Expect(1, 7, [1]);
            peer.Expect(0, 2);
            peer.Create("BagGearTest");
            long staminaUntil = fixture.UtcNow.ToUnixTimeSeconds() + 600;
            fixture.Sql("UPDATE characters SET stamina_until=$p0 WHERE name=$p1", staminaUntil, "BagGearTest");
            var selected = peer.Select(1);
            That(selected[3].Body[36 + 84] == 10, "已持久化虚弱的选角Player直接携带10%，不先重装100%");
            That(selected[2].Body[133 + NameWidth("BagGearTest")] == 5 && selected[3].Body[126] == 5, "created character actor and player include five PVF equipment items");
            int quality = 999999998;
            ushort characterId = peer.Id;
            int weaponId = characters.Get(0).Equipment.Single(item => item.Slot == 12).Template.Id;
            int pantsId = characters.Get(0).Equipment.Single(item => item.Slot == 17).Template.Id;
            var quickUid = fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3 AND slot_index=17", characterId)[0][0];
            // #819：入城五秒内的空格卸装必须真实提交，紧接着才能从该格穿回。
            peer.Send(19, MoveItem(0, 21, 0, 1, 3, 17, pantsId));
            peer.Expect(1, 19, MoveAck(0, 21, 1, 3, 17));
            DeltaAndAppearance(peer, 4);
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=21", characterId)[0][0], quickUid),
                "入城窗口内卸装提交原UID，不仅回成功却仍保留穿戴");
            peer.Send(19, MoveItem(0, 21, pantsId, 1, 3, 17, 0));
            peer.Expect(1, 19, MoveAck(0, 21, 1, 3, 17));
            DeltaAndAppearance(peer, 5);
            peer.Barrier();
            string loginSnapshot = Snapshot(fixture);
            peer.Send(19, MoveItem(0, 21, pantsId, 1, 3, 17, 0));
            peer.Expect(1, 19, [0, 23, 0, 0, 3]);
            peer.Barrier();
            That(Snapshot(fixture) == loginSnapshot, "立即重穿后重放旧穿戴请求仍拒绝，不能反向卸装");
            clock.Advance(TimeSpan.FromSeconds(5));
            peer.Barrier();
            peer.Send(19, MoveItem(0, 21, 0, 1, 3, 17, pantsId));
            peer.Expect(1, 19, MoveAck(0, 21, 1, 3, 17));
            var weakRefresh = DeltaAndAppearance(peer, 4);
            That(weakRefresh.Player[36 + 84] == 10 &&
                fixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", characterId) is [[long savedUntil]] && savedUntil == staminaUntil,
                "同epoch已通知10%后城镇脱装Actor/Player保持虚弱及原期限");
            var quickRequest = Convert.FromHexString("0003000000000000000000001500E047000000000000FFFFFFFF0000");
            peer.Send(19, quickRequest);
            peer.Expect(1, 19, Convert.FromHexString("0100030001000000001500"));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 21, 0, 255, 255, 255, 255],
                "装备移入快捷栏后清除背包源格");
            var quickList = peer.Expect(0, 13).Body;
            That(U32(quickList, MainEntry(quickList, 3) + 2) == pantsId, "装备移入快捷栏后全量同步实际模板");
            peer.Barrier();
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=3", characterId)[0][0], quickUid), "equipment quick slot retains persisted UID");
            string quickSnapshot = Snapshot(fixture);
            peer.Send(19, quickRequest);
            peer.Expect(1, 19, [0, 23, 0, 0, 0]);
            peer.Barrier();
            That(Snapshot(fixture) == quickSnapshot, "quick slot replay leaves stored equipment unchanged");
            peer.Send(20, Convert.FromHexString("080000000814100018012000"));
            peer.Expect(1, 20, Convert.FromHexString("010400000008001000"));
            peer.Barrier();
            That(Snapshot(fixture) == quickSnapshot, "equipment page sort keeps quick slot equipment unchanged");
            peer.Send(7);
            peer.Expect(1, 7, [1]);
            peer.Expect(0, 2);
            var reselected = peer.Select(1);
            clock.Advance(TimeSpan.FromSeconds(5));
            peer.Barrier();
            That(reselected[3].Body[126] == 4 && reselected[4].Body.Length == 1973 && U16(reselected[4].Body, 374) == 3 &&
                U32(reselected[4].Body, 376) == 18400, "reselect restores equipment in quick slot through full inventory");
            peer.Send(19, MoveItem(0, 3, pantsId, 1, 3, 17, 0));
            peer.Expect(1, 19, MoveAck(0, 3, 1, 3, 17));
            weakRefresh = DeltaAndAppearance(peer, 5, quickSlot: 3, clearQuick: true);
            That(weakRefresh.Player[36 + 84] == 10 &&
                fixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", characterId) is [[long refreshedUntil]] && refreshedUntil == staminaUntil,
                "同档反复穿装刷新仍保留10%，不依赖下一NOTI4档位或修改期限");
            peer.Send(19, MoveItem(0, 8, 0, 1, 3, 17, pantsId));
            peer.Expect(1, 19, MoveAck(0, 8, 1, 3, 17));
            DeltaAndAppearance(peer, 4, quickSlot: 8);
            peer.Send(19, MoveItem(0, 8, pantsId, 0, 0, 3, 0));
            peer.Expect(1, 19, MoveAck(0, 8, 1, 0, 3));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 8, 0, 255, 255, 255, 255],
                "快捷栏装备换格后清除旧快捷格");
            peer.Expect(0, 13);
            peer.Barrier();
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=3", characterId)[0][0], quickUid),
                "装备快捷栏首尾换格同步列表，并保留原实例UID");
            peer.Send(19, MoveItem(0, 3, pantsId, 1, 3, 17, 0));
            peer.Expect(1, 19, MoveAck(0, 3, 1, 3, 17));
            DeltaAndAppearance(peer, 5, quickSlot: 3, clearQuick: true);
            string beforeCaptured = Snapshot(fixture);
            peer.Send(19, MoveItem(0, 9, 0, 1, 3, 16, quality));
            peer.Expect(1, 19, [0, 23, 0, 0, 3]);
            peer.Barrier();
            That(Snapshot(fixture) == beforeCaptured, "quality echo rejects without mutation or area restriction error");
            var jacketUid = fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3 AND slot_index=16", characterId)[0][0];
            var captured = Convert.FromHexString("00090000000000010000000310007030000000000000FFFFFFFF0000");
            peer.Send(19, captured);
            peer.Expect(1, 19, Convert.FromHexString("0100090001000000031000"));
            DeltaAndAppearance(peer, 4);
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=9", characterId)[0][0], jacketUid), "captured empty-first unequip commits original jacket UID");
            string afterCaptured = Snapshot(fixture);
            peer.Send(19, captured);
            peer.Expect(1, 19, [0, 23, 0, 0, 3]);
            peer.Barrier();
            That(Snapshot(fixture) == afterCaptured, "replayed empty-first unequip cannot re-equip the jacket");
            peer.Send(19, MoveItem(0, 9, 12400, 1, 3, 16, 0));
            peer.Expect(1, 19, MoveAck(0, 9, 1, 3, 16));
            DeltaAndAppearance(peer, 5);
            var originalUid = fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3 AND slot_index=12", characterId)[0][0];
            peer.Send(19, MoveItem(0, 9, 0, 1, 3, 12, weaponId));
            peer.Expect(1, 19, MoveAck(0, 9, 1, 3, 12));
            DeltaAndAppearance(peer, 4);
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=9", characterId)[0][0], originalUid), "unequip persists original UID before ACK");
            peer.Send(20, Convert.FromHexString("080000000814100018012000"));
            peer.Expect(1, 20, Convert.FromHexString("010400000008001000"));
            peer.Barrier();
            peer.Send(19, MoveItem(0, 9, weaponId, 1, 3, 12, 0));
            peer.Expect(1, 19, MoveAck(0, 9, 1, 3, 12));
            DeltaAndAppearance(peer, 5);
            string beforeReplay = Snapshot(fixture);
            peer.Send(19, MoveItem(0, 9, weaponId, 1, 3, 12, 0));
            peer.Expect(1, 19, [0, 23, 0, 0, 3]);
            peer.Barrier();
            That(Snapshot(fixture) == beforeReplay, "replayed equip is read-only and keeps connection");
            peer.Send(19, MoveItem(0, 10, 0, 1, 3, 12, weaponId));
            peer.Expect(1, 19, MoveAck(0, 10, 1, 3, 12));
            DeltaAndAppearance(peer, 4);
            peer.Send(19, MoveItem(0, 12, 0, 1, 3, 17, pantsId));
            peer.Expect(1, 19, MoveAck(0, 12, 1, 3, 17));
            DeltaAndAppearance(peer, 3);
            peer.Send(20, Convert.FromHexString("06000000100018012000"));
            peer.Expect(1, 20, Convert.FromHexString("010400000008001000"));
            var slotSorted = peer.Expect(0, 13).Body;
            That(slotSorted[0] == 0 && slotSorted.Length == 5 + 123 * U16(slotSorted, 3) &&
                U32(slotSorted, MainEntry(slotSorted, 9) + 2) == 101010912 &&
                U32(slotSorted, MainEntry(slotSorted, 10) + 2) == 18400 && !PageSlot(slotSorted, 12),
                "装备按栏位整理(condition=0)用NOTI13保持原槽位先后向前紧凑填空，不发14/1681新物品标记");
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "装备栏位整理之后不再补差量"));
            string afterSlotSort = Snapshot(fixture);
            peer.Send(20, Convert.FromHexString("06000000100018012000"));
            peer.Expect(1, 20, Convert.FromHexString("010400000008001000"));
            peer.Barrier();
            That(Snapshot(fixture) == afterSlotSort, "已紧凑的装备页重复按栏位整理为零变化，仅回ACK");
            peer.Send(20, Convert.FromHexString("06000000100018012001"));
            peer.Expect(1, 20, Convert.FromHexString("010400000008001000"));
            var sorted = peer.Expect(0, 13).Body;
            That(sorted[0] == 0 && U32(sorted, MainEntry(sorted, 9) + 2) == 18400 &&
                U32(sorted, MainEntry(sorted, 10) + 2) == 101010912,
                "装备按品级整理(condition=1)用NOTI13交换两件，不发14/1681新物品标记");
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "装备品级整理之后不再补差量"));
            byte[] discard = DeleteItem(9, quality);
            peer.Send(18, discard);
            peer.Expect(1, 18, Convert.FromHexString("010C000000080012060809100118001800"));
            var removed = peer.Expect(0, 14).Body;
            That(U16(removed, 3) == 9 && U32(removed, 5) == uint.MaxValue, "protobuf discard clears exact main slot");
            beforeReplay = Snapshot(fixture);
            peer.Send(18, discard);
            peer.Expect(1, 18, Convert.FromHexString("000400000008001801"));
            peer.Barrier();
            That(Snapshot(fixture) == beforeReplay, "replayed discard does not mutate storage");
            peer.Send(19, MoveItem(0, 8, 0, 0, 0, 10, weaponId));
            peer.Expect(1, 19, MoveAck(0, 8, 1, 0, 10));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 10, 0, 255, 255, 255, 255],
                "重启前快捷栏移动清除源格");
            var beforeRestart = peer.Expect(0, 13).Body;
            That(U32(beforeRestart, MainEntry(beforeRestart, 8) + 2) == weaponId, "重启前快捷栏同步完整装备模板");
            peer.Barrier();
        }
        await fixture.StopAsync();
        // 复用既有重启及角色；槽位序、模板编号序和类型序三者不同，不能只按编号也通过。
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var character = repository.LoadCharacter(owner, 0);
            var crystal = itemResources.Items.Get(3037);
            var soul = itemResources.Items.Get(10158124);
            var invitation = itemResources.Items.Get(3330);
            That(new[] { crystal, soul, invitation }.All(item => item.Kind == ItemKind.Material) &&
                soul.StackableType == invitation.StackableType &&
                StringComparer.OrdinalIgnoreCase.Compare(invitation.StackableType, crystal.StackableType) < 0,
                "材料类型整理使用匹配PVF的两种不同声明，同类材料按模板编号保持稳定次序");
            repository.CommitInventory(owner, character, new(character.Inventory, character.Inventory with
            {
                Items = [.. character.Inventory.Items.Where(item => item.Position.List != InventoryListType.Main ||
                    item.Position.Index is < 121 or > 176),
                    new(0, new(InventoryListType.Main, 121), InventoryRewardGrantService.Create(crystal, 2)),
                    new(0, new(InventoryListType.Main, 123), InventoryRewardGrantService.Create(soul, 3)),
                    new(0, new(InventoryListType.Main, 125), InventoryRewardGrantService.Create(invitation, 4))]
            }, "fixture_material_type_sort"));
        }
        // 隔离子进程使用系统时钟，选角预期必须使用同一时钟，保留真实进程重启覆盖。
        clock.UseSystemTime = true;
        await fixture.StartAsync("reopened", isolatedProcess: true);
        using (var peer = Open(fixture))
        {
            var packets = peer.Select(1);
            That(packets[3].Body[126] == 3 && packets[4].Body.Length == 1973 && U16(packets[4].Body, 374) == 8 && U32(packets[4].Body, 376) == 101010912, "restart restores quick slot equipment without starter regrant");
        }
        using (var peer = Open(fixture))
        {
            var original = peer.Select()[4].Body;
            string cores = fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id);
            byte[] request = [6, 0, 0, 0, 0x10, 0, 0x18, 3, 0x20, 6];
            peer.Send(20, request);
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 0, 0x10, 0]);
            var sorted = peer.Expect(0, 13).Body;
            That(U32(sorted, MainEntry(sorted, 121) + 2) == 3330 &&
                U32(sorted, MainEntry(sorted, 122) + 2) == 10158124 &&
                U32(sorted, MainEntry(sorted, 123) + 2) == 3037,
                "材料按类型(condition=6)应将同声明的邀请函和史诗灵魂放在晶块之前，不是按原槽位或ItemId整理");
            foreach (var pair in new[] { (Before: (short)121, After: (short)123), (Before: (short)123, After: (short)122), (Before: (short)125, After: (short)121) })
                Bytes(sorted.AsSpan(MainEntry(sorted, pair.After) + 2, 121), original.AsSpan(MainEntry(original, pair.Before) + 2, 121),
                    "材料类型整理仅改变槽位，保留数量及完整实例条目");
            That(fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) == cores,
                "材料类型整理提交后保留全部UID与完整核心");
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "材料类型整理只发NOTI13，不重新标记获得图标"));
            string before = Snapshot(fixture);
            peer.Send(20, request);
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 0, 0x10, 0]);
            peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681), "已按类型整理的材料重复请求只回ACK"));
            That(Snapshot(fixture) == before, "材料重复整理不改数据库、审计或revision");
            peer.Send(7);
            peer.Expect(1, 7, [1]);
            peer.Expect(0, 2);
            Bytes(peer.Select()[4].Body, sorted, "材料类型整理后重选回读相同完整物品栏");
        }
        That(fixture.Query("SELECT count(*) FROM character_inventory_items WHERE character_id=2") is [[4L]], "deleted equipment never returns on restart");
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]], "TCP inventory database integrity");
        await fixture.StopAsync();
        await VerifyRulesAsync(source, Path.Combine(root, "inventory-rules"), characters, towns, stack, resources);
        await VerifyLocksAsync(source, Path.Combine(root, "inventory-locks"), characters, towns, resources);
        await VerifyRentalAsync(source, Path.Combine(root, "inventory-rental"), resources);
        Console.WriteLine("PASS C# TCP inventory: full list, split, merge, quick slot, equip, sort, discard, replay and restart");
    }

    static async Task VerifyRulesAsync(ServerOptions source, string root, CharacterCatalog characters, TownCatalog towns, ItemTemplate stack, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, root, resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var character = new GameSession(repository, towns, owner).CreateCharacter("BagRuleTest", characters.Get(0));
            var items = character.Inventory.Items.Select(item => item.Position.Index switch
            {
                12 => item with { Position = new(InventoryListType.Main, 20), Core = item.Core with { EquipmentLockId = 7 } },
                14 => item with { Position = new(InventoryListType.Main, 21), Core = item.Core with { EquipmentLockId = 8, SortLockFlag = 1, ExpireTime = 1 } },
                _ => item
            });
            InventoryItem[] stacks = [
                new(0, new(InventoryListType.Main, 65), InventoryRewardGrantService.Create(stack, 20) with { SortLockFlag = 1 }),
                new(0, new(InventoryListType.Main, 66), InventoryRewardGrantService.Create(stack, stack.StackLimit - 2))];
            repository.CommitInventory(owner, character, new(character.Inventory, new([.. items, .. stacks]), "fixture_inventory_rules"));
        }
        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(inventoryNotices: [(1, 713), (0, 251)]);
            Bytes(entry[8].Body, [1, 0, 65, 0], "sorting lock restored after item lists");
            Bytes(entry[9].Body, [1, 0, 0, 20, 0, 1], "only unexpired equipment lock restored");
            That(U16(entry[4].Body, 3) == 18 && fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE action_name='item_expired'") is [[1L]],
                "selection expires locked item before inventory projection");
            string before = Snapshot(fixture);
            peer.Send(19, MoveItem(0, 65, stack.Id, 5, 0, 66, stack.Id));
            peer.Expect(1, 19, [0, 23, 0, 0, 0]);
            peer.Barrier();
            That(Snapshot(fixture) == before, "insufficient merge space preserves all database rows and revision");
            peer.Send(19, MoveItem(0, 65, stack.Id, 2, 0, 66, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 65, 2, 0, 66));
            var merged = peer.Expect(0, 13).Body;
            FullStack(merged, 65, stack.Id, 18);
            FullStack(merged, 66, stack.Id, stack.StackLimit);
            int lockedOffset = Enumerable.Range(0, U16(merged, 3)).Select(index => 5 + 123 * index).Single(index => U16(merged, index) == 65);
            That(merged[lockedOffset + 95] == 1, "页内合并完整载入保留源堆排序锁字段");
            peer.Expect(1, 713, [1, 0, 65, 0]);
            peer.Expect(0, 251, [1, 0, 0, 20, 0, 1]);
            peer.Send(19, MoveItem(0, 65, stack.Id, 0, 0, 4, 0));
            peer.Expect(1, 19, MoveAck(0, 65, 18, 0, 4));
            peer.Expect(1, 714, [1, 0, 4, 0]);
            That(fixture.Query("SELECT json_extract(i.item_core,'$.SortLockFlag') FROM character_inventory_items i JOIN character_inventory_slots s USING(item_uid) WHERE s.list_type=0 AND s.slot_index=4") is [[0L]],
                "无动画整堆移动仍清除排序锁并同步专属锁通知");
            peer.Send(19, MoveItem(0, 4, stack.Id, 3, 0, 65, 0));
            peer.Expect(1, 19, MoveAck(0, 4, 3, 0, 65));
            var full = peer.Expect(0, 13).Body;
            FullStack(full, 4, stack.Id, 15);
            FullStack(full, 65, stack.Id, 3);
            peer.Expect(0, 251, [1, 0, 0, 20, 0, 1]);
            peer.Send(19, MoveItem(0, 65, stack.Id, 0, 0, 4, stack.Id));
            peer.Expect(1, 19, MoveAck(0, 65, 3, 0, 4));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 65, 0, 255, 255, 255, 255], "快捷栏合并只清除真正耗尽的源格");
            FullStack(peer.Expect(0, 13).Body, 4, stack.Id, 18);
            peer.Expect(0, 251, [1, 0, 0, 20, 0, 1]);
            peer.Send(20, Convert.FromHexString("0900000008141000180120FF01"));
            peer.Expect(1, 20, Convert.FromHexString("010400000008001000"));
            var sorted = peer.Expect(0, 13).Body;
            int lockedAt = MainEntry(sorted, 9);
            That(sorted[lockedAt + 96] == 7 && !PageSlot(sorted, 20),
                "fallback sort moves equipment safety lock without reviving expired item");
            peer.Expect(0, 251, [1, 0, 0, 9, 0, 1]);
            before = Snapshot(fixture);
            peer.Send(18, DeleteItem(9, InventoryRewardGrantService.InitialQuality));
            peer.Expect(1, 18, Convert.FromHexString("000400000008001801"));
            peer.Barrier();
            That(Snapshot(fixture) == before, "sorting does not release equipment deletion protection");
            peer.Send(18, DeleteItem(4, 18, 0));
            peer.Expect(1, 18, Convert.FromHexString("010C000000080012060804101218001800"));
            peer.Expect(0, 14);
            peer.Barrier();
            That(fixture.Query("SELECT count(*) FROM character_inventory_items") is [[5L]], "discard zero removes entire stack and expired item stays removed");
            peer.Send(18, DeleteItem(16, InventoryRewardGrantService.InitialQuality, 0, 3));
            peer.Expect(1, 18, Convert.FromHexString("010C000000080312060810100118001800"));
            var wearClear = peer.Expect(0, 14).Body;
            That(wearClear[0] == 3 && U16(wearClear, 3) == 16 && U32(wearClear, 5) == uint.MaxValue, "discard worn item clears equipment container");
            var actor = peer.Expect(0, 2).Body;
            var player = peer.Expect(0, 2).Body;
            That(actor[133 + NameWidth("BagRuleTest")] == 2 && player[126] == 2, "worn discard refreshes committed appearance");
            before = Snapshot(fixture);
            peer.Send(18, DeleteItem(16, InventoryRewardGrantService.InitialQuality, 0, 3));
            peer.Expect(1, 18, Convert.FromHexString("000400000008031801"));
            peer.Barrier();
            That(Snapshot(fixture) == before, "replayed worn discard does not write or refresh appearance");
        }
        await fixture.StopAsync();
        await fixture.StartAsync("reopened");
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(inventoryNotices: [(0, 251)]);
            That(entry[3].Body[126] == 2 && U16(entry[4].Body, 3) == 17 && U16(entry[4].Body, 374) == 9 && entry[4].Body[470] == 7,
                "restart preserves sorted equipment safety lock and remaining stack");
        }
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "inventory rule changes retain SQLite integrity and instance ownership");
        await fixture.StopAsync();
        var broom = resources.ItemResources.Items.Get(106040040);
        object broomUid;
        int broomSkillCount;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var profile = characters.Get(3);
            var learning = resources.Learning;
            var role = repository.Create(owner, new NewCharacter("BroomTest", towns.Room, towns.InitialReturn)
            {
                Job = 3, AcceptedStoryLevel = 1, Skills = profile.Skills,
                InitialLearning = SkillLearning.Initialize(3, profile.Skills, learning).State!,
                Inventory = InventoryRewardGrantService.CreateStarter(profile)
            });
            var reset = new CharacterProgressReset(characters, learning, SelfTestCatalogs.Growth(resources.Archive, learning));
            role = repository.ResetProgress(owner, reset.Prepare(role, new(CharacterProgressField.Level, owner.Account, role.Name, 15, 0)));
            role = repository.ResetProgress(owner, reset.Prepare(role, new(CharacterProgressField.Grow, owner.Account, role.Name, 5, 0)));
            broomSkillCount = role.Learning.Trees.Sum(tree => tree.Skills.Count);
            That(role.Skills.Any(skill => skill.Id == 368 && skill.Level > 0) && role.Skills.All(skill => skill.Id != 91),
                "real enchantress grants black magic broom without inventing witch mastery");
            var richBroom = InventoryRewardGrantService.Create(broom) with
            {
                Attr = 11, Durability = 17, EnchantCardId = 10309006, EnchantUpgrade = 2,
                AmplifyType = 2, AmplifyValue = 21, GenuineUpgrade = 4, Rune = 8,
                Random0 = new(1, 2, 3), Random1 = new(2, 4, 5), Random2 = new(3, 6, 7),
                RandomState = 1, RandomChangedIndex = 1, RandomChangeState = 1, RandomChange = new(4, 8, 9)
            };
            repository.CommitInventory(owner, role, new(role.Inventory, role.Inventory with
            {
                Items = [.. role.Inventory.Items,
                    new(0, new(InventoryListType.Main, 9), richBroom),
                    new(0, new(InventoryListType.Main, 11), richBroom with
                    { ItemId = profile.Equipment.Single(item => item.Slot == 12).Template.Id, Attr = 6, EnchantUpgrade = 3, GenuineUpgrade = 5 }),
                    new(0, new(InventoryListType.Main, 12), richBroom with
                    { Attr = 15, Durability = 13, AmplifyValue = 25, GenuineUpgrade = 7, RandomChange = new(5, 9, 10) })
                ]
            }, "fixture_enchantress_broom"));
            broomUid = fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=9", role.Id)[0][0]!;
        }
        await fixture.StartAsync("broom");
        byte[] originalBroom;
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(1);
            var full = entry[4].Body;
            int at = Enumerable.Range(0, U16(full, 3)).Select(index => 5 + index * 123).Single(index => U16(full, index) == 9);
            originalBroom = full.AsSpan(at, 123).ToArray();
            That(originalBroom[10] == 11 && U16(originalBroom, 11) == 17 && U32(originalBroom, 14) == 10309006 &&
                originalBroom[18] == 2 && originalBroom[19] == 2 && U16(originalBroom, 20) == 21 &&
                U16(originalBroom, 69) == 8 && originalBroom[87] == 4 &&
                originalBroom.AsSpan(71, 16).SequenceEqual(new byte[] { 3, 1, 2, 3, 2, 4, 6, 3, 5, 7, 1, 1, 1, 4, 8, 9 }),
                "真实入城完整条目保留强化、附魔、增幅、锻造、符文及随机属性/变换预览");
            int previousWeapon = characters.Get(3).Equipment.Single(item => item.Slot == 12).Template.Id;
            foreach (var target in new[] { (Slot: (short)11, Id: previousWeapon, Upgrade: (byte)6), (Slot: (short)12, Id: broom.Id, Upgrade: (byte)15) })
            {
                var originalTarget = BoosterSelectionTcpTests.EquipmentEntry(full, target.Slot, true);
                That(U32(originalTarget, 2) == target.Id && originalTarget[10] == target.Upgrade &&
                    !originalTarget.AsSpan(2).SequenceEqual(originalBroom.AsSpan(2)),
                    "交换目标使用独立非零属性实例，同模板也不能按模板编号代替实例");
                var targetUid = fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=$p1", peer.Id, target.Slot)[0][0];
                string cores = fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id);
                peer.Send(19, MoveItem(0, 9, broom.Id, 1, 0, target.Slot, target.Id));
                peer.Expect(1, 19, MoveAck(0, 9, 1, 0, target.Slot));
                peer.Barrier();
                That(fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) == cores &&
                    Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=9", peer.Id)[0][0], targetUid) &&
                    Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=$p1", peer.Id, target.Slot)[0][0], broomUid),
                    "物品栏内交换只发ACK，不清槽或增量载入，保留两件装备的原UID和全部核心属性");
                peer.Send(7);
                peer.Expect(1, 7, [1]);
                peer.Expect(0, 2);
                full = peer.Select(1)[4].Body;
                Bytes(BoosterSelectionTcpTests.EquipmentEntry(full, 9, true).AsSpan(2), originalTarget.AsSpan(2),
                    "重选后的目标装备121B完整内容仅随交换改变槽号，不丢强化、附魔或随机属性");
                Bytes(BoosterSelectionTcpTests.EquipmentEntry(full, target.Slot, true).AsSpan(2), originalBroom.AsSpan(2),
                    "重选后的原装备全部非槽位字节保留，同模板交换也不串用另一实例的属性");
                peer.Send(19, MoveItem(0, 9, target.Id, 1, 0, target.Slot, broom.Id));
                peer.Expect(1, 19, MoveAck(0, 9, 1, 0, target.Slot));
                peer.Barrier();
                That(fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) == cores &&
                    Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=9", peer.Id)[0][0], broomUid) &&
                    Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=$p1", peer.Id, target.Slot)[0][0], targetUid),
                    "交换回原槽仍无图标重载或属性变更，原UID恢复且不重新发放装备");
            }
            var previousInstance = fixture.Query("SELECT i.item_uid,i.item_core FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=12", peer.Id).Single();
            var wear = MoveItem(0, 9, broom.Id, 1, 3, 12, previousWeapon);
            peer.Send(19, wear);
            peer.Expect(1, 19, MoveAck(0, 9, 1, 3, 12));
            var update = DeltaAndAppearance(peer, 5, "BroomTest", broomSkillCount, extraEquipmentBytes: 15);
            var returnedWeapon = update.Main;
            int appearance = 134 + NameWidth("BroomTest");
            That(update.Actor[appearance] == 12 && U32(update.Actor, appearance + 1) == broom.Id &&
                update.Actor[appearance + 13] == 23 && update.Actor[appearance + 14] == 4 &&
                U32(update.Actor, appearance + 20) == 10309006 && update.Actor[appearance + 24] == 2,
                "穿戴后的Actor仍刷新原装备的强化/增幅标记、锻造和附魔信息");
            CheckBroomPlayer(update.Player);
            That(U16(returnedWeapon, 1) == 1 && U16(returnedWeapon, 3) == 9 &&
                U32(returnedWeapon, 5) == previousWeapon,
                "装备穿脱只用1681差量同步实际返回背包的武器，不重发整列");
            peer.Barrier();
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3 AND slot_index=12", peer.Id)[0][0], broomUid),
                "enchantress broom swap commits original UID before successful reply");
            That(fixture.Query("SELECT i.item_uid,i.item_core FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=0 AND s.slot_index=9", peer.Id).Single().SequenceEqual(previousInstance),
                "普通交换保留返回装备的原UID及完整核心，不重新发放实例");
            string before = Snapshot(fixture);
            peer.Send(19, wear);
            peer.Expect(1, 19, [0, 23, 0, 0, 3]);
            peer.Barrier();
            That(Snapshot(fixture) == before, "repeated broom swap preserves committed inventory");
        }
        using (var peer = Open(fixture))
        {
            CheckBroomPlayer(peer.Select(1)[3].Body);
            peer.Send(19, MoveItem(3, 12, broom.Id, 1, 0, 10, 0));
            peer.Expect(1, 19, MoveAck(3, 12, 1, 0, 10));
            var update = DeltaAndAppearance(peer, 4, "BroomTest", broomSkillCount);
            That(update.Main[0] == 0 && U16(update.Main, 1) == 1 && U16(update.Main, 3) == 10,
                "脱下后的Main只回放目标槽1681差量");
            int unequipAt = 3;
            var row = update.Main.AsSpan(unequipAt, 123);
            That(row.Slice(2, 11).SequenceEqual(originalBroom.AsSpan(2, 11)) &&
                row[13] == 0 && row[13] <= originalBroom[13] && row[14..].SequenceEqual(originalBroom.AsSpan(14)),
                "脱下后的1681完整核心逐字节保留，只有目标槽和合法穿戴解封标志可变");
            peer.Barrier();
            That(Equals(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=10", peer.Id)[0][0], broomUid),
                "reconnected enchantress restores and unequips the same broom instance");
        }
        using (var peer = Open(fixture))
        {
            var full = peer.Select(1)[4].Body;
            int at = Enumerable.Range(0, U16(full, 3)).Select(index => 5 + index * 123).Single(index => U16(full, index) == 10);
            var row = full.AsSpan(at, 123);
            That(row.Slice(2, 11).SequenceEqual(originalBroom.AsSpan(2, 11)) && row[14..].SequenceEqual(originalBroom.AsSpan(14)),
                "脱下重登的123B条目仍保留原强化、附魔、随机属性和全部扩展");
            peer.Barrier();
        }

        void CheckBroomPlayer(byte[] player)
        {
            const int at = 127;
            That(player[at] == 12 && U32(player, at + 1) == broom.Id && player[at + 9] == 11 && U16(player, at + 10) == 17 &&
                U32(player, at + 18) == 10309006 && player[at + 22] == 2 && player[at + 23] == 2 && U16(player, at + 24) == 21 &&
                U16(player, at + 32) == 8 && player[at + 50] == 4 &&
                player.AsSpan(at + 34, 16).SequenceEqual(new byte[] { 3, 1, 2, 3, 2, 4, 5, 3, 6, 7, 1, 1, 1, 4, 8, 9 }),
                "完整Player独立消费强化、附魔、增幅、锻造、符文和交错随机属性，包含变换预览");
        }
    }

    static void VerifyMaterialSortConditions()
    {
        foreach (var page in new[]
        {
            (List: InventoryListType.Main, Kind: ItemKind.Material, Start: (short)121, RequestKind: ItemKind.Material),
            (List: InventoryListType.Main, Kind: ItemKind.Profession, Start: (short)233, RequestKind: ItemKind.Profession),
            (List: InventoryListType.PersonalCargo, Kind: ItemKind.Material, Start: (short)0, RequestKind: (ItemKind)11),
            (List: InventoryListType.AccountCargo, Kind: ItemKind.Material, Start: (short)0, RequestKind: ItemKind.Material)
        })
        {
            var catalog = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
            catalog.PrefillTemplates(new Dictionary<int, ItemTemplate>
            {
                [1] = new(1, page.Kind, 0, 1, 0, 99, 0, 0, 0, "[free]", 1, 0, "分类乙", "[material] 2"),
                [2] = new(2, page.Kind, 0, 1, 0, 99, 0, 0, 0, "[free]", 1, 0, "分类甲一", "[material] 0"),
                [3] = new(3, page.Kind, 0, 1, 0, 99, 0, 0, 0, "[free]", 1, 0, "分类甲二", "[material] 0")
            });
            var before = new InventorySnapshot([
                new(1, new(page.List, page.Start), new(1, page.Kind, 2)),
                new(2, new(page.List, (short)(page.Start + 2)), new(3, page.Kind, 3)),
                new(3, new(page.List, (short)(page.Start + 4)), new(2, page.Kind, 4))
            ]) { AccountCargo = new(Capacity: 8) };
            var result = InventorySortService.Plan(before, page.RequestKind, 6, catalog, 0, page.List);
            bool materialPage = page.List == InventoryListType.Main && page.Kind == ItemKind.Material;
            int[] expected = materialPage ? [2, 3, 1] : page.List == InventoryListType.Main ? [1, 3, 2] : [1, 2, 3];
            That(result.Accepted && result.Plan!.After.Items.Select(item => item.Core.ItemId).SequenceEqual(expected),
                "condition6仅为Main材料启用类型键，副职业保槽、两仓库保留默认编号序 " + page.List + "/" + page.Kind);
            if (!materialPage)
                continue;
            var legacy = InventorySortService.Plan(before, ItemKind.Material, 3, catalog, 0);
            That(legacy.Accepted && result.Plan!.After.Items.SequenceEqual(legacy.Plan!.After.Items),
                "材料condition6与旧3复用相同类型键、完整实例及目标槽");
            foreach (byte condition in new byte[] { 0, 255 })
            {
                var fallback = InventorySortService.Plan(before, ItemKind.Material, condition, catalog, 0);
                That(fallback.Accepted && fallback.Plan!.After.Items.Select(item => item.Core.ItemId).SequenceEqual(new[] { 1, 3, 2 }),
                    "材料按栏位和未知条件仍仅压紧原槽位，不借类型或编号排序 " + condition);
            }
        }
    }

    static string Snapshot(TcpTestFixture fixture) => JsonSerializer.Serialize(new
    {
        Characters = fixture.Query("SELECT * FROM characters ORDER BY id"),
        Items = fixture.Query("SELECT * FROM character_inventory_items ORDER BY item_uid"),
        Slots = fixture.Query("SELECT * FROM character_inventory_slots ORDER BY character_id,list_type,slot_index"),
        Audit = fixture.Query("SELECT * FROM inventory_audit_log ORDER BY audit_id")
    });
    sealed class InventoryTestClock : TimeProvider
    {
        readonly Inventory.DailyBoosterTestClock controlled = new(DateTimeOffset.UtcNow);
        public bool UseSystemTime { get; set; }
        TimeProvider Current => UseSystemTime ? TimeProvider.System : controlled;
        public override DateTimeOffset GetUtcNow() => Current.GetUtcNow();
        public override long GetTimestamp() => Current.GetTimestamp();
        public override long TimestampFrequency => Current.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            Current.CreateTimer(callback, state, dueTime, period);
        public void Advance(TimeSpan elapsed) => controlled.Advance(elapsed);
    }

    static (byte[] Main, byte[] Actor, byte[] Player) DeltaAndAppearance(TcpPeer peer, byte count, string name = "BagGearTest", int totalSkills = 12,
        int extraEquipmentBytes = 0, short quickSlot = -1, bool clearQuick = false)
    {
        byte[] main;
        if (quickSlot >= 0)
        {
            if (clearQuick)
            {
                var clear = peer.Expect(0, 14).Body;
                That(clear.Length == 126 && clear[0] == 0 && U16(clear, 1) == 1 &&
                    U16(clear, 3) == quickSlot && U32(clear, 5) == uint.MaxValue,
                    "穿出快捷栏先精确清空旧格，再全量载入Main");
            }
            main = peer.Expect(0, 13).Body;
            That(main[0] == 0 && main.Length == 5 + 123 * U16(main, 3),
                "快捷栏装备移动仍用ITEM_LIST全量载入Main，避免旧快捷格残留");
        }
        else
        {
            main = peer.Expect(0, 1681).Body;
            That(main.Length == 126 && main[0] == 0 && U16(main, 1) == 1,
                "普通穿脱只用单槽1681差量，不重建整列");
        }
        var next = peer.Read();
        if (quickSlot < 0 && next is { Kind: 0, Opcode: 1681 })
        {
            var fill = next.Body;
            That(U32(main, 5) == uint.MaxValue && fill.Length == 126 && fill[0] == 0 &&
                U16(fill, 1) == 1 && U16(fill, 3) == U16(main, 3) && U32(fill, 5) != uint.MaxValue,
                "清空后只允许一次同一Main槽的完整回填，不能吞其他容器或额外差量");
            main = fill;
            next = peer.Read();
        }
        That(next is { Kind: 0, Opcode: 2 }, "穿脱差量之后才刷新Actor");
        var actor = next.Body;
        var player = peer.Expect(0, 2).Body;
        That(actor[133 + NameWidth(name)] == count && player[126] == count && player.Length == 167 + count * 88 + totalSkills * 3 + extraEquipmentBytes,
            "appearance and complete player skill tail agree after wear change");
        return (main, actor, player);
    }
    static byte[] SortPage(TcpPeer peer, byte kind, short home, int itemId, int count, string name, short gap = -1)
    {
        if (gap >= 0)
        {
            peer.Send(19, MoveItem(0, home, itemId, 0, 0, gap, 0));
            peer.Expect(1, 19, MoveAck(0, home, count, 0, gap));
            peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681), name + "页内整件移位只回ACK，不标记新物品"));
        }
        byte[] request = [6, 0, 0, 0, 0x10, 0, 0x18, kind, 0x20, 0];
        peer.Send(20, request);
        peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 0, 0x10, 0]);
        var sorted = peer.Expect(0, 13).Body;
        FullStack(sorted, home, itemId, count, 1234);
        if (gap >= 0)
            That(!PageSlot(sorted, gap), name + "整理后高位空槽不留在全量里");
        peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), name + "一键整理只发NOTI13，不发14/1681新物品标记"));
        peer.Send(20, request);
        peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 0, 0x10, 0]);
        peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681), name + "零变化整理只回ACK"));
        return sorted;
    }
    static bool PageSlot(byte[] body, short slot) =>
        Enumerable.Range(0, U16(body, 3)).Any(index => U16(body, 5 + 123 * index) == slot);
    static int MainEntry(byte[] body, short slot) =>
        Enumerable.Range(0, U16(body, 3)).Select(index => 5 + 123 * index).Single(index => U16(body, index) == slot);
    static void FullStack(byte[] body, short slot, int itemId, int count, uint gold = 0)
    {
        That(body[0] == 0 && U16(body, 1) == 24 && body.Length == 5 + 123 * U16(body, 3), "Main内数量变动使用完整载入头和条目");
        int offset = Enumerable.Range(0, U16(body, 3)).Select(index => 5 + 123 * index).Single(index => U16(body, index) == slot);
        That(U32(body, offset + 2) == itemId && U32(body, offset + 6) == count, "无图标获得动画载入保留实际模板与绝对数量");
        That(U16(body, 5) == 0 && U32(body, 11) == gold, "数量同步不改金币钱包或伪造金币获得");
    }
    static byte[] MoveItem(byte sourceList, short sourceSlot, int sourceItemId, int count, byte targetList, short targetSlot, int targetItemId) => Build(writer =>
    {
        writer.Write(sourceList);
        writer.Write(sourceSlot);
        writer.Write(sourceItemId);
        writer.Write(count);
        writer.Write(targetList);
        writer.Write(targetSlot);
        writer.Write(targetItemId);
        writer.Write(0);
        writer.Write(-1);
        writer.Write((ushort)0);
    });
    static byte[] MoveAck(byte sourceList, short sourceSlot, int count, byte targetList, short targetSlot) => Build(writer =>
    {
        writer.Write((byte)1);
        writer.Write(sourceList);
        writer.Write(sourceSlot);
        writer.Write(count);
        writer.Write(targetList);
        writer.Write(targetSlot);
    });
    static byte[] DeleteItem(short slot, int value, byte count = 1, byte list = 0)
    {
        var child = Build(writer => { writer.Write(new byte[] { 8, 0, 16, (byte)slot, 24 }); Varint(writer, (uint)value); writer.Write(new byte[] { 32, count }); });
        var payload = Build(writer => { writer.Write(new byte[] { 8, 18, 16, list, 26, (byte)child.Length }); writer.Write(child); writer.Write(new byte[] { 32, 0 }); });
        return Build(writer => { writer.Write(payload.Length); writer.Write(payload); });
    }
    static void Varint(BinaryWriter writer, uint value)
    {
        while (value >= 128)
        {
            writer.Write((byte)((value & 127) | 128));
            value >>= 7;
        }
        writer.Write((byte)value);
    }
}
