using System.Buffers.Binary;
using DfoServer.Development.Dungeons;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Creatures;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Characters;
using DfoServer.Persistence;
using PvfLib;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class FormalDungeonTcpTests
{
    public static async Task RunEquipmentMovesAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DungeonEntryProbeMode.Disabled },
            Path.Combine(root, "dungeon-equipment-moves"), gm: true, resources: resources, clock: new FixedElapsedClock());
        await fixture.StartAsync();
        VerifyDungeonEquipmentMoves(fixture, resources);
        VerifyDungeonRegisteredEquipmentMoves(fixture, resources);
    }

    static void VerifyDungeonEquipmentMoves(TcpTestFixture fixture, TcpTestResources resources)
    {
        var profile = resources.Characters.Get(0);
        var talisman = PvfScript.List(resources.Archive.ReadText("equipment/equipment.lst"))
            .Where(row => row.Value.StartsWith("character/common/talisman/", StringComparison.OrdinalIgnoreCase))
            .Select(row => resources.ItemResources.Items.Talisman(row.Key))
            .First(definition => definition is not null && definition.AllowsUse(95, 0, 1))!.Item.Id;
        var families = new (string Name, InventoryListType Bag, short Worn, int First, int Second)[]
        {
            ("宠物", InventoryListType.Pet, 26, 63000, 63001),
            ("宠物幻化", InventoryListType.Pet, 33, 63000, 63023),
            ("武器", InventoryListType.Main, 12, profile.Equipment.Single(item => item.Slot == 12).Template.Id, 101010438),
            ("称号", InventoryListType.Main, 13, 26596, 26597),
            ("防具", InventoryListType.Main, 17, profile.Equipment.Single(item => item.Slot == 17).Template.Id, profile.Equipment.Single(item => item.Slot == 17).Template.Id),
            ("装扮", InventoryListType.Avatar, 0, 101550507, 101550507),
            ("真实光环", InventoryListType.Avatar, 9, 401590036, 401590037),
            ("光环外观", InventoryListType.Avatar, 11, 401590036, 401590037),
            ("宠物装备", InventoryListType.Pet, 28, 2680000, 2680000),
            ("勋章", InventoryListType.GuildMedal, 32, 100380044, 100380044)
        };
        Character character;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var repository = new CharacterRepository(fixture.Database);
            var catalog = resources.Learning;
            var learning = SkillLearning.Initialize(0, profile.Skills, catalog).State! with
            { Experience = SelfTestCatalogs.Growth(resources.Archive, catalog).GetLevelStartExperience(95) };
            learning = SkillPointLedger.Synchronize(0, 1, 95, learning, catalog);
            character = repository.Create(owner, new("EquipRoomTcp", resources.Towns.Room, resources.Towns.InitialReturn)
            { Level = 95, GrowType = 1, AcceptedStoryLevel = 1, Skills = profile.Skills, InitialLearning = learning, EquipmentSlotFlags = 40,
                DungeonState = CharacterDungeonState.NewOrdinary });
            var items = resources.ItemResources;
            var inventory = new InventoryService(items.Items, items.GoldLimits, items.EpicPieces);
            character = InventoryService.Commit(repository, owner, character,
                inventory.Grant(character, families.SelectMany(family => new[] { new InventoryReward(family.First, 1), new InventoryReward(family.Second, 1) })
                    .Concat([new InventoryReward(63000, 1), new InventoryReward(talisman, 1),
                        new InventoryReward(90001, 1)]).ToArray()));
            var medal = character.Inventory.Items.First(item => item.Core.ItemId == 100380044);
            var decorated = medal with { Core = medal.Core with { GuardianGemKeys = 2 } };
            character = repository.CommitInventory(owner, character, new(character.Inventory, character.Inventory with
            {
                Items = character.Inventory.Items.Replace(medal, decorated)
            }, "test_dungeon_medal_with_guardian_gem"));
        }
        string assets = Assets();
        using (var peer = Open(fixture))
        {
            peer.Select(character.Slot);
            EntryTown(peer);
            short stoneBag = character.Inventory.Items.Single(item => item.Core.ItemId == talisman).Position.Index;
            const short stoneSlot = ItemSlotBoundService.TalismanEquipmentStart;
            byte[] StoneMove(bool equip) => Build(writer =>
            {
                writer.Write((byte)(equip ? InventoryListType.Talisman : InventoryListType.Equipment));
                writer.Write(equip ? stoneBag : stoneSlot); writer.Write(talisman); writer.Write(1);
                writer.Write((byte)(equip ? InventoryListType.Equipment : InventoryListType.Talisman));
                writer.Write(equip ? stoneSlot : stoneBag); writer.Write(0);
                writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
            });
            void TownStoneMove(bool equip)
            {
                peer.Send(19, StoneMove(equip));
                That(peer.Expect(1, 19).Body[0] == 1, "城镇允许穿脱同一枚护石");
                InventoryDeltaTestChecks.Read(peer, 46, stoneBag, equip ? 0 : talisman);
                That(peer.Expect(0, 2).Body[0] == 0 && peer.Expect(0, 2).Body[0] == 1, "城镇护石穿脱保留原生角色同步顺序");
                peer.Barrier();
            }
            TownStoneMove(true);
            string savedPreset = fixture.Snapshot(
                "SELECT avatar_preset_state FROM characters WHERE id=$p0", peer.Id);
            SelectMap(peer);
            short mapSelectPet = Convert.ToInt16(fixture.Query("""
                SELECT s.slot_index FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                WHERE s.character_id=$p0 AND s.list_type=7 AND json_extract(i.item_core,'$.ItemId')=63000 ORDER BY s.slot_index
                """, peer.Id)[0][0]);
            CreatureChange(mapSelectPet, 63000, 0, 0);
            short skinBag = Convert.ToInt16(fixture.Query("""
                SELECT s.slot_index FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                WHERE s.character_id=$p0 AND s.list_type=7 AND json_extract(i.item_core,'$.ItemId')=63023
                """, peer.Id)[0][0]);
            SkinChange(skinBag, 63023, 0, 0, 63000);
            CreatureChange(mapSelectPet, 0, 63000, 0);
            SkinChange(skinBag, 0, 63023, 0, 0);
            That(Assets() == assets, "选图阶段合法穿脱宠物保持状态0及原UID、核心和详情");
            byte[] selection = Selection();
            BinaryPrimitives.WriteUInt32LittleEndian(selection.AsSpan(16), 0);
            peer.Send(16, selection); peer.Expect(0, 28);
            byte[] map = peer.Expect(0, 29).Body;
            Load(peer, fatigue: false); peer.Expect(0, 36);
            peer.Send(19, StoneMove(false));
            peer.Expect(1, 19, [0, 1, 0, (byte)InventoryListType.Equipment, (byte)InventoryListType.Talisman]);
            // 穿戴护石为空符文也必须抵御常规删除与地图丢弃，拒绝后仍保留原实例。
            var deleteStone = Build(writer =>
            {
                writer.Write((byte)0x10); writer.Write7BitEncodedInt(stoneSlot);
                writer.Write((byte)0x18); writer.Write7BitEncodedInt(talisman);
                writer.Write((byte)0x20); writer.Write7BitEncodedInt(1);
            });
            peer.Send(18, Build(writer =>
            {
                writer.Write(4u + (uint)deleteStone.Length);
                writer.Write(new byte[] { 0x10, 3, 0x1a, (byte)deleteStone.Length });
                writer.Write(deleteStone);
            }));
            That(peer.Expect(1, 18).Body[0] == 0, "副本不能用背包删除命令卸掉护石");
            peer.Send(47, Build(writer =>
            {
                writer.Write((ushort)100); writer.Write((ushort)100);
                writer.Write((byte)InventoryListType.Equipment); writer.Write(stoneSlot); writer.Write(1u); writer.Write((byte)0);
            }));
            peer.Expect(1, 47, [0, 19, 0, (byte)InventoryListType.Equipment]);
            peer.Barrier();
            That(Assets() == assets, "副本拖拽和丢弃护石被拒绝且不改动真实物品");
            int room = 0;
            foreach (var family in families)
            {
                var missingCreatureDeclarations = new List<string>();
                var first = FindBag(family.First);
                var second = FindBag(family.Second, first.Uid);
                Move(first.Slot, family.First, 0);
                if (family.Worn == ItemSlotBoundService.GuildMedalEquipmentSlot)
                {
                    var gem = character.Inventory.Items.Single(item => item.Core.ItemId == 90001);
                    peer.Send(831, Build(writer =>
                    {
                        writer.Write(family.First);
                        writer.Write(gem.Position.Index);
                        writer.Write(gem.Core.ItemId);
                        writer.Write((byte)0);
                    }));
                    That(peer.Expect(1, 831).Body[0] == 0, "副本内拒绝单独更换守护珠");
                    peer.Barrier(packet => That(packet.Opcode is not (2 or 13 or 14 or 1681),
                        "拒绝插珠不触发角色或库存刷新"));
                }
                if (family.Worn == 13)
                {
                    string progress = fixture.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0", peer.Id);
                    foreach (bool take in new[] { false, true })
                    {
                        ushort opcode = take ? (ushort)413 : (ushort)412;
                        peer.Send(opcode, Build(writer =>
                        { writer.Write(3); writer.Write(13); writer.Write(family.First); writer.Write(4); writer.Write(10); }));
                        peer.Expect(1, opcode, Build(writer =>
                        { writer.Write((byte)1); writer.Write(3); writer.Write(13); writer.Write(4); writer.Write(10); }));
                        byte[] actor = peer.Expect(0, 2).Body;
                        int count = checked(133 + (int)U32(actor, 123));
                        That(actor[0] == 0 && U16(actor, 121) == peer.Id && actor[count - 1] == 1 && peer.Expect(0, 2).Body[0] == 1,
                            "副本称号簿ACK后发送成员状态1的本人Actor及Player，不改为城镇状态");
                        for (int category = 0; category < 5; category++)
                        {
                            var book = peer.Expect(0, 358).Body;
                            That(U16(book, 1) == 0 && U32(book, 3) == category, "副本称号簿仍完整刷新本人五类列表");
                        }
                        peer.Barrier();
                        That(fixture.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0", peer.Id) == progress &&
                            fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3 AND slot_index=13", peer.Id)
                                .Select(row => Convert.ToInt64(row[0])).SequenceEqual(take ? [first.Uid] : []),
                            "副本内称号簿穿脱安装实际UID并保持房间，回复后不因误用城镇成员广播断线");
                    }
                }
                if (family.Worn == 26)
                {
                    string unchanged = Assets();
                    peer.Send(19, Build(writer =>
                    {
                        writer.Write((byte)7); writer.Write(first.Slot); writer.Write(63000); writer.Write(1);
                        writer.Write((byte)3); writer.Write((short)26); writer.Write(0); writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
                    }));
                    peer.Expect(1, 19, [0, 23, 0, 7, 3]);
                    peer.Barrier();
                    peer.Send(19, Build(writer =>
                    {
                        writer.Write((byte)3); writer.Write((short)26); writer.Write(63000); writer.Write(1);
                        writer.Write((byte)3); writer.Write((short)26); writer.Write(63000); writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
                    }));
                    peer.Expect(1, 19, [1, 3, 26, 0, 0, 0, 0, 0, 3, 26, 0]);
                    peer.Barrier();
                    That(Assets() == unchanged, "副本重复穿戴拒绝与同槽零变化不发布Actor或差量，保持宠物资产");
                    var sameTemplate = FindBag(family.First, first.Uid);
                    Move(sameTemplate.Slot, family.First, family.First);
                    That(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3 AND slot_index=26", peer.Id)
                        is [[long sameWorn]] && sameWorn == sameTemplate.Uid, "副本同模板不同UID宠物交换仍发布实例变化声明");
                }
                Move(second.Slot, family.Second, family.First);
                That(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3 AND slot_index=$p1", peer.Id, family.Worn)
                    is [[long worn]] && worn == second.Uid, $"副本{family.Name}覆盖换装使用第二个真实实例UID");
                Move(first.Slot, 0, family.Second);
                Move(first.Slot, family.Second, 0);
                That(missingCreatureDeclarations.Count == 0,
                    $"副本宠物首次穿戴、替换与7→3空源卸装须在Player前声明真实模板/启用位；缺失：{string.Join(",", missingCreatureDeclarations)}");
                That(Assets() == assets, $"副本{family.Name}穿脱交换保留所有UID、核心和特殊详情");
                // 首两房先换装再清怪；后续回访的是已清缓存房间。
                if (room < 2) ClearRoom(map);
                byte[] move = new byte[100]; move[0] = room++ % 2 == 0 ? (byte)1 : (byte)0; move[1] = 1;
                peer.Send(45, move); peer.Expect(1, 45, [1]); map = peer.Expect(0, 29).Body;
                That(map[0] == move[0] && map[1] == move[1] && map[2] == 0 &&
                    (room == 1 ? map[13] == 1 && U32(map, 14) == 58549 :
                        map.Length == 16 && map[13] == 0 && map[14] == 0 && map[15] == byte.MaxValue),
                    $"副本{family.Name}换装后合成请求通过Handler45，已清房间沿缓存模式恢复");
                Load(peer, fatigue: false);
                peer.Expect(0, 36, [2, 0, 156, 0, 0, 0, 0, 0, 0, 0]);
                peer.Barrier();

                (short Slot, long Uid) FindBag(int id, long except = 0)
                {
                    var row = fixture.Query("""
                        SELECT s.slot_index,s.item_uid FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                        WHERE s.character_id=$p0 AND s.list_type=$p1 AND json_extract(i.item_core,'$.ItemId')=$p2 AND s.item_uid<>$p3 ORDER BY s.slot_index
                        """, peer.Id, (byte)family.Bag, id, except).First();
                    return (Convert.ToInt16(row[0]), Convert.ToInt64(row[1]));
                }
                void Move(short bag, int fromId, int toId)
                {
                    string progress = fixture.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0", peer.Id);
                    peer.Send(19, Build(writer =>
                    {
                        writer.Write((byte)family.Bag); writer.Write(bag); writer.Write(fromId); writer.Write(1);
                        writer.Write((byte)3); writer.Write(family.Worn); writer.Write(toId); writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
                    }));
                    peer.Expect(1, 19, Build(writer =>
                    { writer.Write((byte)1); writer.Write((byte)family.Bag); writer.Write(bag); writer.Write(1); writer.Write((byte)3); writer.Write(family.Worn); }));
                    if (family.Worn is 26 or 33) That(peer.Expect(0, 105).Body[0] == 5, "换真实或幻化宠物保留全部详情UID通知");
                    int deltas = family.Bag == InventoryListType.Avatar ? 0 : family.Worn is >= 26 and <= 29 ? 2 : 1;
                    for (int index = 0; index < deltas; index++)
                    {
                        byte list = index == 0 && deltas == 2 ? (byte)3 : (byte)family.Bag;
                        bool quietBag = list != 3 && family.Bag is InventoryListType.Main or InventoryListType.Avatar or InventoryListType.Pet
                            or InventoryListType.GuildMedal or InventoryListType.Talisman;
                        if (quietBag)
                        {
                            That(list != 0 || bag is < 3 or > 8, "副本普通装备夹具使用包裹格，快捷装备格保留独立全量合同");
                            byte[] filled = InventoryDeltaTestChecks.Read(peer, list, bag, toId);
                            if (family.Worn == ItemSlotBoundService.GuildMedalEquipmentSlot && toId != 0)
                            {
                                var returnedUid = Convert.ToInt64(fixture.Query("""
                                    SELECT item_uid FROM character_inventory_slots
                                    WHERE character_id=$p0 AND list_type=$p1 AND slot_index=$p2
                                    """, peer.Id, list, bag).Single()[0]);
                                ulong expectedKeys = character.Inventory.Items.Single(item => item.Uid == returnedUid).Core.GuardianGemKeys;
                                That(BinaryPrimitives.ReadUInt64LittleEndian(filled.AsSpan(104)) == expectedKeys,
                                    "副本勋章换下及互换的完整回填保留该实例原装守护珠");
                            }
                            continue;
                        }
                        const ushort opcode = 14;
                        var delta = peer.Expect(0, opcode).Body;
                        short slot = list == 3 ? family.Worn : bag;
                        int beforeId = list == 3 ? toId : fromId;
                        int afterId = list == 3 ? fromId : toId;
                        if (beforeId != 0 && afterId != 0 && beforeId != afterId)
                        {
                            That(delta[0] == list && U16(delta, 1) == 1 && U16(delta, 3) == slot && U32(delta, 5) == uint.MaxValue,
                                "穿戴槽模板覆盖先清再写；包裹侧独立同步变化槽");
                            delta = peer.Expect(0, opcode).Body;
                        }
                        That(delta[0] == list, "保留所属容器及宠物专属差量");
                        if (list == 3 && family.Worn == 26)
                            That(delta.Length == 126 && U16(delta, 1) == 1 && U16(delta, 3) == slot &&
                                U32(delta, 5) == (afterId == 0 ? uint.MaxValue : (uint)afterId), "宠物交换差量使用真实模板并清空卸下槽26");
                    }
                    // 下一条是角色同步，副本换装跳过橱窗通知。
                    byte[] player = peer.Expect(0, 2).Body;
                    if (family.Worn is 9 or 11 or 13 or 26 or 33)
                    {
                        if (player[0] != 0)
                            missingCreatureDeclarations.Add($"{fromId}/{toId}");
                        else
                        {
                            byte[] actor = player;
                            int nameWidth = checked((int)U32(actor, 123));
                            // 0267DF0B读取Level后第三字节到成员DTO+1C；原生45要求该状态非零。
                            byte memberState = actor[132 + nameWidth];
                            That(memberState == 1, "副本外观Actor须保留已加载成员状态1，不能关闭客户端45发送门禁");
                            if (family.Worn is 9 or 11 or 13)
                            {
                                int count = actor[133 + nameWidth];
                                int start = 134 + nameWidth;
                                var auraEntries = Enumerable.Range(0, count)
                                    .Select(index => (Slot: actor[start + index * 25], Id: U32(actor, start + index * 25 + 1)))
                                    .ToArray();
                                That(auraEntries.Where(entry => entry.Slot == family.Worn)
                                    .Select(entry => entry.Id).SequenceEqual(fromId == 0 ? [] : [(uint)fromId]),
                                    "副本Actor中9/11/13仅投影本次实际穿戴模板，卸下清对应外观槽");
                                if (family.Worn == 11)
                                {
                                    uint realAura = Convert.ToUInt32(fixture.Query("""
                                        SELECT json_extract(i.item_core,'$.ItemId') FROM character_inventory_slots s
                                        JOIN character_inventory_items i USING(item_uid)
                                        WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=9
                                        """, peer.Id).Single()[0]);
                                    That(auraEntries.Any(entry => entry.Slot == 9 && entry.Id == realAura),
                                        "11变化保留独立真实9声明，同屏外观不覆盖真光环");
                                }
                            }
                            else
                            {
                                int creatureOffset = 156 + nameWidth + actor[133 + nameWidth] * 25;
                                uint real = family.Worn == 33 ? 63001u : (uint)fromId;
                                int creatureNameWidth = checked((int)U32(actor, creatureOffset + 4));
                                string creatureName = CharacterName.Encoding.GetString(actor, creatureOffset + 8, creatureNameWidth);
                                That(U16(actor, 121) == peer.Id && U32(actor, creatureOffset) == real &&
                                    creatureName == "" && creatureNameWidth == 0 &&
                                    actor[creatureOffset + 8 + creatureNameWidth] == (real == 0 ? 0 : 1) &&
                                    U32(actor, 94) == (family.Worn == 33 ? (uint)fromId : 0u),
                                    "副本Actor分别投影真实26与独立幻化；幻化穿脱不覆盖真实宠物模板和启用位");
                            }
                            player = peer.Expect(0, 2).Body;
                        }
                    }
                    That(player[0] == 1 && U16(player, 22) == peer.Id && player[126] == Convert.ToInt32(fixture.Query(
                        "SELECT count(*) FROM character_inventory_slots WHERE character_id=$p0 AND list_type=3", peer.Id)[0][0]),
                        "副本换装保留已提交Player；真实/外观光环与宠物双槽变化先追加Actor声明");
                    if (family.Worn == ItemSlotBoundService.GuildMedalEquipmentSlot && fromId != 0)
                    {
                        var wornUid = Convert.ToInt64(fixture.Query("""
                            SELECT item_uid FROM character_inventory_slots
                            WHERE character_id=$p0 AND list_type=3 AND slot_index=32
                            """, peer.Id).Single()[0]);
                        ulong keys = character.Inventory.Items.Single(item => item.Uid == wornUid).Core.GuardianGemKeys;
                        byte[] medalHeader = Build(writer =>
                        {
                            writer.Write((byte)family.Worn);
                            writer.Write(fromId);
                        });
                        var wornBody = player.AsSpan(127);
                        int offset = wornBody.IndexOf(medalHeader);
                        // 这里的勋章没有异界、徽章和随机属性。原生尾部的第二个 RAW 块携带守护珠。
                        That(offset >= 0 && wornBody.Length - offset >= 65 &&
                             wornBody[offset + 26] == 0 && wornBody[offset + 31] == 0 && wornBody[offset + 34] == 0 &&
                             BinaryPrimitives.ReadUInt32LittleEndian(wornBody[(offset + 53)..]) == 8 &&
                             BinaryPrimitives.ReadUInt64LittleEndian(wornBody[(offset + 57)..]) == keys,
                            "副本换上勋章时本人数据携带该实例的完整守护珠字段");
                    }
                    peer.Barrier();
                    That(fixture.Snapshot("SELECT avatar_preset_state FROM characters WHERE id=$p0", peer.Id) == savedPreset,
                        "副本真实穿脱已提交，城镇预设原样保存");
                    That(fixture.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0", peer.Id) == progress,
                        "换装不改副本attempt、怪物key和清房状态");
                }
            }
            // 复用当前普通实例到Boss，取得真实Settlement阶段，不另建副本fixture。
            foreach (var target in new (byte X, byte Y)[] { (1, 1), (1, 0), (1, 1), (2, 1), (2, 0), (3, 0) })
            {
                if (map[0] == target.X && map[1] == target.Y) continue;
                byte[] move = new byte[100]; move[0] = target.X; move[1] = target.Y;
                peer.Send(45, move); peer.Expect(1, 45, [1]); map = peer.Expect(0, 29).Body;
                Load(peer, fatigue: false); peer.Expect(0, 36);
                if (map.Length > 16) ClearRoom(map);
            }
            That(U32(map, 14) == 58553, "真实普通Boss房清图后进入结算阶段");
            var auraBags = fixture.Query("""
                SELECT s.slot_index FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                WHERE s.character_id=$p0 AND s.list_type=1 AND json_extract(i.item_core,'$.ItemId')=401590036
                ORDER BY s.slot_index
                """, peer.Id).Select(row => Convert.ToInt16(row[0])).ToArray();
            That(auraBags.Length >= 2, "结算9/11具备两件独立光环实例");
            SettlementAura(9, 102, 0, 401590037);
            SettlementAura(9, auraBags[0], 401590036, 0);
            SettlementAura(11, 103, 0, 401590037);
            SettlementAura(11, auraBags[1], 401590036, 0);
            SettlementAura(11, auraBags[1], 0, 401590036);
            SettlementAura(9, auraBags[0], 0, 401590036);
            SettlementAura(9, 102, 401590037, 0);
            SettlementAura(11, 103, 401590037, 0);
            SkinChange(138, 0, 63023, 1, 63001);
            CreatureChange(139, 0, 63001, 1);
            SkinChange(138, 63023, 0, 1, 0);
            CreatureChange(139, 63001, 0, 1);
            SkinChange(138, 0, 63023, 1, 63001);
            SkinChange(138, 63023, 0, 1, 63001);
            That(Assets() == assets, "结算穿脱保留原UID、核心和详情");
            peer.Send(42); peer.Expect(1, 42, [1]); peer.Expect(0,3,[1,(byte)peer.Id,(byte)(peer.Id >> 8),0]); peer.Expect(0, 24); peer.Expect(0, 21); peer.Expect(0, 356); peer.Barrier();
            TownStoneMove(false);
            TownStoneMove(true);

            void SettlementAura(short wornSlot, short bag, int fromId, int toId)
            {
                peer.Send(19, Build(writer =>
                {
                    writer.Write((byte)1); writer.Write(bag); writer.Write(fromId); writer.Write(1);
                    writer.Write((byte)3); writer.Write(wornSlot); writer.Write(toId);
                    writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
                }));
                byte[] ack = peer.Expect(1, 19).Body;
                byte[] expectedAck = Build(writer =>
                { writer.Write((byte)1); writer.Write((byte)1); writer.Write(bag); writer.Write(1);
                    writer.Write((byte)3); writer.Write(wornSlot); });
                That(ack.SequenceEqual(expectedAck), $"结算光环ACK: {wornSlot}, {fromId}->{toId}, actual={Convert.ToHexString(ack)}, expected={Convert.ToHexString(expectedAck)}");
                // 原光环实例由ACK交换，结算阶段也不重复销毁包裹对象。
                byte[] actor = peer.Expect(0, 2).Body;
                int nameWidth = checked((int)U32(actor, 123));
                int count = actor[133 + nameWidth];
                int start = 134 + nameWidth;
                var entries = Enumerable.Range(0, count)
                    .Select(index => (Slot: actor[start + index * 25], Id: U32(actor, start + index * 25 + 1)))
                    .ToArray();
                That(actor[0] == 0 && actor[132 + nameWidth] == 1 &&
                    entries.Where(entry => entry.Slot == wornSlot).Select(entry => entry.Id)
                        .SequenceEqual(fromId == 0 ? [] : [(uint)fromId]),
                    "结算9/11穿脱先发布保留成员状态1的Actor及实际槽模板");
                if (wornSlot == 11)
                {
                    var realAura = fixture.Query("""
                        SELECT json_extract(i.item_core,'$.ItemId') FROM character_inventory_slots s
                        JOIN character_inventory_items i USING(item_uid)
                        WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=9
                        """, peer.Id);
                    uint expectedReal = realAura.Length == 0 ? 0 : Convert.ToUInt32(realAura.Single()[0]);
                    That(entries.Where(entry => entry.Slot == 9).Select(entry => entry.Id)
                        .SequenceEqual(expectedReal == 0 ? [] : [expectedReal]),
                        "结算11变化不覆盖真实9的Actor声明");
                }
                That(peer.Expect(0, 2).Body[0] == 1, "结算光环Actor后才发布Player");
                peer.Barrier();
            }

            void CreatureChange(short bag, int fromId, int toId, byte sceneState)
            {
                peer.Send(19, CreatureMove(bag, fromId, toId));
                peer.Expect(1, 19, [1, 7, (byte)bag, (byte)(bag >> 8), 1, 0, 0, 0, 3, 26, 0]);
                peer.Expect(0, 105); peer.Expect(0, 14);
                InventoryDeltaTestChecks.Read(peer, 7, bag, toId);
                byte[] actor = peer.Expect(0, 2).Body;
                int nameWidth = checked((int)U32(actor, 123));
                int creatureOffset = 156 + nameWidth + actor[133 + nameWidth] * 25;
                That(actor[0] == 0 && actor[132 + nameWidth] == sceneState && U32(actor, creatureOffset) == (uint)fromId,
                    "真实选图/结算回执宠物Actor保留对应成员状态及提交后模板");
                That(peer.Expect(0, 2).Body[0] == 1, "宠物Actor之后才发Player");
                peer.Barrier();
            }

            void SkinChange(short bag, int fromId, int toId, byte sceneState, uint real)
            {
                peer.Send(19, Build(writer =>
                {
                    writer.Write((byte)7); writer.Write(bag); writer.Write(fromId); writer.Write(1);
                    writer.Write((byte)3); writer.Write((short)33); writer.Write(toId); writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
                }));
                peer.Expect(1, 19, Build(writer =>
                { writer.Write((byte)1); writer.Write((byte)7); writer.Write(bag); writer.Write(1); writer.Write((byte)3); writer.Write((short)33); }));
                peer.Expect(0, 105);
                InventoryDeltaTestChecks.Read(peer, 7, bag, toId);
                byte[] actor = peer.Expect(0, 2).Body;
                int nameWidth = checked((int)U32(actor, 123));
                int creatureOffset = 156 + nameWidth + actor[133 + nameWidth] * 25;
                That(actor[0] == 0 && actor[132 + nameWidth] == sceneState && U32(actor, creatureOffset) == real &&
                    U32(actor, 94) == (real == 0 ? 0u : (uint)fromId), "选图及结算幻化保留成员状态；无真宠时清外观而不清幻化资产");
                That(peer.Expect(0, 2).Body[0] == 1, "33独立外观声明之后才发Player");
                peer.Barrier();
            }

            byte[] CreatureMove(short bag, int fromId, int toId) => Build(writer =>
            {
                writer.Write((byte)7); writer.Write(bag); writer.Write(fromId); writer.Write(1);
                writer.Write((byte)3); writer.Write((short)26); writer.Write(toId); writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
            });

            void ClearRoom(byte[] roomMap)
            {
                var rows = Enumerable.Range(0, roomMap[18]).Select(index => 19 + index * 22)
                    .Where(offset => roomMap[offset + 13] != 9 && roomMap[offset + 14] == 0)
                    .OrderBy(offset => roomMap[offset + 13] == 3);
                foreach (int offset in rows)
                {
                    ushort key = U16(roomMap, offset + 6);
                    bool boss = roomMap[offset + 13] == 3;
                    byte[] report = Death(key, peer.Id, roomMap[offset + 12]);
                    if (boss) { report[55] = 1; SealDeath(report); }
                    peer.Send(39, report);
                    peer.Expect(0, 38);
                    // 满级角色停发 NOTI37（见 CharacterExperienceNotice.ShouldPublish），本夹具角色为满级。
                    if (character.Level < CharacterGrowthCatalog.MaximumSupportedLevel) peer.Expect(0, 37);
                    ExpectAdventureProgress(fixture, resources, peer);
                    if (boss) { peer.Expect(0, 115, [1, 1, (byte)key, (byte)(key >> 8)]); peer.Expect(0, 31, []); }
                }
                peer.Barrier();
            }
        }
        using (var peer = Open(fixture))
        {
            var entry = peer.Select(character.Slot);
            That(entry[3].Body[126] == families.Length + 1 && entry[3].Body[21] == 1 && U32(entry[2].Body, 94) == 63023 && Assets() == assets,
                "重登恢复普通穿戴、真实宠物与幻化，保留开通位及完整UID、核心和详情");
            That(fixture.Query("SELECT i.item_core FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) " +
                "WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=$p1 AND json_extract(i.item_core,'$.ItemId')=$p2",
                peer.Id, ItemSlotBoundService.TalismanEquipmentStart, talisman).Length == 1, "城镇穿上的护石随角色恢复");
            peer.Barrier();

            const ushort skillEntryOpcode = Network.Builders.Inventory.SkillSwitchInventoryPackets.DungeonEntryOpcode;
            ushort skill = SwitchingSupportSkillCatalog.Load(resources.Archive).Skills(0, 1).Order().First();
            peer.Send(0x0595, Build(writer =>
            {
                writer.Write(skill);
                writer.Write((byte)36);
                writer.Write((byte)47);
                writer.Write(ushort.MaxValue);
            }));
            peer.Expect(1, 0x0595, []);
            peer.Expect(0, 0x055D);
            peer.Barrier();

            const ulong requestNonce = 0x1020304050607080;
            byte[] Query(ushort characterId, ulong nonce = requestNonce) => Build(writer =>
            {
                writer.Write("DSW1"u8);
                writer.Write(characterId);
                writer.Write(nonce);
            });
            byte[] ownRequest = Query(peer.Id);
            peer.Send(skillEntryOpcode, ownRequest);
            peer.Barrier(); // 城镇和选图还没有本次副本入场结果。

            EntryTown(peer);
            SelectMap(peer);
            byte[] nextSelection = Selection();
            BinaryPrimitives.WriteUInt32LittleEndian(nextSelection.AsSpan(16), 0);
            peer.Send(16, nextSelection);
            peer.Expect(0, 28);
            peer.Expect(0, 29);

            byte[] otherRequest = Query(peer.Id == ushort.MaxValue ? (ushort)1 : (ushort)(peer.Id + 1));
            peer.Send(skillEntryOpcode, otherRequest);
            peer.Send(skillEntryOpcode, ownRequest[..^1]);
            peer.Send(skillEntryOpcode, Query(peer.Id, 0));
            peer.Barrier();

            peer.Send(skillEntryOpcode, ownRequest);
            byte[] frozen = peer.Expect(0, skillEntryOpcode).Body;
            That(frozen.AsSpan(0, 4).SequenceEqual("DSW1"u8) && U16(frozen, 4) == peer.Id &&
                 U16(frozen, 6) == skill && new Guid(frozen.AsSpan(8, 16)) != Guid.Empty &&
                 frozen[46] > 0 && frozen[47] == 0 &&
                 BinaryPrimitives.ReadUInt64LittleEndian(frozen.AsSpan(50)) == requestNonce,
                "本人可取只选技能且有入场穿戴的完整副本快照");
            peer.Send(skillEntryOpcode, ownRequest);
            peer.Expect(0, skillEntryOpcode, frozen);
            peer.Barrier();
        }
        string Assets() => fixture.Snapshot("SELECT item_uid,json_remove(item_core,'$.SealFlag') FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", character.Id) +
            fixture.Snapshot("SELECT * FROM inventory_avatar_details WHERE item_uid IN (SELECT item_uid FROM character_inventory_items WHERE character_id=$p0) ORDER BY item_uid", character.Id) +
            fixture.Snapshot("SELECT * FROM inventory_creature_details WHERE item_uid IN (SELECT item_uid FROM character_inventory_items WHERE character_id=$p0) ORDER BY item_uid", character.Id);
    }

    static void VerifyDungeonRegisteredEquipmentMoves(TcpTestFixture fixture, TcpTestResources resources)
    {
        var profile = resources.Characters.Get(0);
        var support = DfoServer.GameWorld.Characters.SwitchingSupportSkillCatalog.Load(resources.Archive);
        var (growType, supportSkills) = Enumerable.Range(1, 5)
            .Select(grow => ((byte)grow, support.Skills(profile.Job, (byte)grow)))
            .First(pair => pair.Item2.Count > 0);
        ushort buffSkill = supportSkills.Order().First();
        var unboundShoes = profile.Equipment.Single(item => item.Slot == 17).Template;
        var boundPants = profile.Equipment.Single(item => item.Slot == 16).Template;
        var sealedShoes = PvfScript.List(resources.Archive.ReadText("equipment/equipment.lst"))
            .Where(row => row.Value.Contains("/shoes/", StringComparison.OrdinalIgnoreCase))
            .Select(row => resources.ItemResources.Items.TryGet(row.Key, out var item) ? item : null)
            .First(item => item is not null && item.Kind == DfoServer.GameWorld.Items.ItemKind.Equipment && item.EquipmentSlot == 17 &&
                item.Id != unboundShoes.Id && item.AttachType.Contains("[sealing]", StringComparison.OrdinalIgnoreCase) &&
                item.AllowsUse(95, profile.Job))!;

        Character registeredCharacter;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var repository = new CharacterRepository(fixture.Database);
            var catalog = resources.Learning;
            var learning = SkillLearning.Initialize(0, profile.Skills, catalog).State! with
            { Experience = SelfTestCatalogs.Growth(resources.Archive, catalog).GetLevelStartExperience(95) };
            learning = SkillPointLedger.Synchronize(profile.Job, growType, 95, learning, catalog);
            registeredCharacter = repository.Create(owner, new("BuffSwap", resources.Towns.Room, resources.Towns.InitialReturn)
            { Level = 95, GrowType = growType, AcceptedStoryLevel = 1, Skills = profile.Skills, InitialLearning = learning, EquipmentSlotFlags = 40,
                DungeonState = CharacterDungeonState.NewOrdinary });
            var items = resources.ItemResources;
            var inventory = new InventoryService(items.Items, items.GoldLimits, items.EpicPieces);
            registeredCharacter = InventoryService.Commit(repository, owner, registeredCharacter,
                inventory.Grant(registeredCharacter, [new(unboundShoes.Id, 1), new(boundPants.Id, 1), new(sealedShoes.Id, 1)]));
        }

        short unboundSlot = registeredCharacter.Inventory.Items.Single(item => item.Core.ItemId == unboundShoes.Id).Position.Index;
        short boundSlot = registeredCharacter.Inventory.Items.Single(item => item.Core.ItemId == boundPants.Id).Position.Index;
        var sealedItem = registeredCharacter.Inventory.Items.Single(item => item.Core.ItemId == sealedShoes.Id);
        short sealedSlot = sealedItem.Position.Index;
        That(sealedItem.Core.SealFlag == 1, "可封印鞋子初始SealFlag=1");

        using var peer = Open(fixture);
        peer.Select(registeredCharacter.Slot);
        EntryTown(peer);

        // 城镇开启Buff强化并登记裤子(16)，随后入图测试未登记/解封/已登记/反向拖拽。
        peer.Send(0x0595, Build(w => { w.Write(buffSkill); w.Write((byte)36); w.Write((byte)47); w.Write(ushort.MaxValue); }));
        peer.Expect(1, 0x0595, []);
        peer.Expect(0, 0x055D);
        peer.Barrier();
        peer.Send(0x0595, Build(w => { w.Write(buffSkill); w.Write((byte)16); w.Write((byte)0); w.Write((ushort)boundSlot); }));
        peer.Expect(1, 0x0595, []);
        peer.Expect(0, 0x055C);
        peer.Barrier();

        SelectMap(peer);
        byte[] selection = Selection();
        BinaryPrimitives.WriteUInt32LittleEndian(selection.AsSpan(16), 0);
        peer.Send(16, selection);
        peer.Expect(0, 28);
        peer.Expect(0, 29);
        Load(peer, fatigue: false);
        peer.Expect(0, 36);
        peer.Barrier();

        // 未登记防具照常发布库存差量和本人数据。登记位置未变，后续不会收到1372。
        peer.Send(19, Build(w =>
        {
            w.Write((byte)0); w.Write(unboundSlot); w.Write(unboundShoes.Id); w.Write(1);
            w.Write((byte)3); w.Write((short)17); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
        }));
        peer.Expect(1, 19, [1, 0, (byte)unboundSlot, (byte)(unboundSlot >> 8), 1, 0, 0, 0, 3, 17, 0]);
        InventoryDeltaTestChecks.Read(peer, 0, unboundSlot, 0);
        That(peer.Expect(0, 2).Body[0] == 1, "未登记防具穿戴后刷新本人数据");
        peer.Barrier();

        // 覆盖穿戴可封印装备后核对实际解封和快照中的目标模板。
        peer.Send(19, Build(w =>
        {
            w.Write((byte)0); w.Write(sealedSlot); w.Write(sealedShoes.Id); w.Write(1);
            w.Write((byte)3); w.Write((short)17); w.Write(unboundShoes.Id); w.Write(0); w.Write(-1); w.Write((ushort)0);
        }));
        peer.Expect(1, 19, [1, 0, (byte)sealedSlot, (byte)(sealedSlot >> 8), 1, 0, 0, 0, 3, 17, 0]);
        InventoryDeltaTestChecks.Read(peer, 0, sealedSlot, unboundShoes.Id);
        That(peer.Expect(0, 2).Body[0] == 1 &&
            fixture.Query("SELECT json_extract(item_core,'$.SealFlag') FROM character_inventory_items WHERE item_uid=$p0", sealedItem.Uid) is [[0L]],
            "副本装备覆盖后以完整Player同步，并在提交时解封目标实例");
        peer.Barrier();

        // 已登记装备穿戴后，完整本人数据之后同步登记位置。
        peer.Send(19, Build(w =>
        {
            w.Write((byte)0); w.Write(boundSlot); w.Write(boundPants.Id); w.Write(1);
            w.Write((byte)3); w.Write((short)16); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
        }));
        peer.Expect(1, 19, [1, 0, (byte)boundSlot, (byte)(boundSlot >> 8), 1, 0, 0, 0, 3, 16, 0]);
        InventoryDeltaTestChecks.Read(peer, 0, boundSlot, 0);
        That(peer.Expect(0, 2).Body[0] == 1, "已登记装备穿戴后仍刷新本人数据");
        var switchDelta = peer.Expect(0, 0x055C).Body;
        That(switchDelta is [1, 1, 16, 3, 16, 0], "副本穿戴已登记装备时1372精确投影到(list=3,slot=16)");
        peer.Barrier();

        // 反向卸装后，登记位置和物品一同回到背包原格。
        peer.Send(19, Build(w =>
        {
            w.Write((byte)3); w.Write((short)16); w.Write(boundPants.Id); w.Write(1);
            w.Write((byte)0); w.Write(boundSlot); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
        }));
        peer.Expect(1, 19, [1, 3, 16, 0, 1, 0, 0, 0, 0, (byte)boundSlot, (byte)(boundSlot >> 8)]);
        InventoryDeltaTestChecks.Read(peer, 0, boundSlot, boundPants.Id);
        That(peer.Expect(0, 2).Body[0] == 1, "副本卸装刷新本人数据");
        peer.Expect(0, 0x055C, Build(writer =>
        { writer.Write((byte)1); writer.Write((byte)1); writer.Write((byte)16); writer.Write((byte)0); writer.Write((ushort)boundSlot); }));
        peer.Barrier();
    }
}
