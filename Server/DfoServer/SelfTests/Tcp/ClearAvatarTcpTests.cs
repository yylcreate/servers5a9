using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class ClearAvatarTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        ClearAvatarTests.RunResources(resources.Characters, resources.ItemResources.Items);
        var weaponTemplates = ClearAvatarTests.RunAllSourceTemplates(resources.Archive, resources.ItemResources.Items);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "clear-avatar"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        int originalCoat = resources.Characters.Get(0).DefaultAvatarEquipment[3];
        var cases = new List<(string Name, short Slot, int Clone, int Original, byte Grow)>
        { ("ClearCoat", 3, 101500878, originalCoat, 0),
            ("ClearEmpty", 3, 101500878, 0, 0),
            ("ClearAura", 9, 113590006, 101590068, 0),
            ("ClearAwaken", 3, 101500878, 0, 0x11),
            ("ClearSecond", 3, 101500878, 0, 0x21) };
        var weaponTemplate = ClearAvatarTests.SelectEmptyWeaponTemplate(weaponTemplates);
        if (weaponTemplate is null)
            TestCheck.Skip("clear-avatar.weapon-template-missing", "空武器装扮TCP：真实名册中没有适配职业0、95级、无所需技能的槽10克隆模板；槽10真实TCP未执行，核心合成规则不替代该覆盖");
        else
        {
            cases.Add(("ClearWeapon", 10, weaponTemplate.Id, 0, 0));
            const int ordinaryWeaponAvatar = 101600226;
            That(resources.ItemResources.Items.Get(ordinaryWeaponAvatar) is
                { Kind: ItemKind.Avatar, EquipmentSlot: 10, CloneAvatar: false },
                "实物回归使用名册中已登记的普通武器装扮");
            cases.Add(("WeaponSwap", 10, weaponTemplate.Id, ordinaryWeaponAvatar, 0));
            Console.WriteLine($"Clear weapon TCP fixture: template={weaponTemplate.Id}, slot=10, job=0, level=95, minimumLevel={weaponTemplate.MinimumLevel}, jobs={weaponTemplate.Jobs}, requiredSkill={weaponTemplate.RequiredSkill}");
        }
        var roles = new List<Character>();
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
            foreach (var row in cases)
            {
                var items = new List<InventoryItem> { Item(0, new(InventoryListType.Avatar, 0), row.Clone) };
                if (row.Original != 0) items.Add(Item(0, new(InventoryListType.Equipment, row.Slot), row.Original));
                if (row.Name == "ClearCoat") items.Add(Item(0, new(InventoryListType.Avatar, 3), row.Original) with
                    { Avatar = new() { Color1 = 3, Color2 = 4 } });
                if (row.Slot == 10)
                {
                    var weapon = resources.Characters.Get(0).Equipment.Single(item => item.Slot == 12).Template;
                    items.Add(InventoryRewardGrantService.CreateItem(weapon, new(InventoryListType.Equipment, 12),
                        InventoryRewardGrantService.Create(weapon) with { SealFlag = 0 }));
                }
                roles.Add(repository.Create(owner, new(row.Name, resources.Towns.Room, resources.Towns.InitialReturn)
                    { Level = 95, GrowType = row.Grow, AcceptedStoryLevel = 1, Inventory = new([.. items]) }));
                if (row.Slot == 10)
                {
                    var role = roles[^1];
                    var clone = role.Inventory.Find(new(InventoryListType.Avatar, 0))!;
                    That(role.Job == 0 && role.Level == 95 && role.GrowType == 0 &&
                        role.Inventory.Skins.Selected == 0 && role.Inventory.AccountSkins.Selected == 0 &&
                        clone.Avatar is { ClearAvatarId: 0, ClearAvatarSourceUid: 0 } &&
                        (role.Inventory.Find(new(InventoryListType.Equipment, 10))?.Core.ItemId ?? 0) == row.Original &&
                        role.Inventory.Find(new(InventoryListType.Equipment, 12)) is not null &&
                        InventoryMoveService.Allows(role, new(InventoryListType.Equipment, 10), clone.Core, resources.ItemResources.Items),
                        "克隆可供原角色穿戴且初始无来源，武器装扮槽符合夹具配置，真实武器独立存在");
                }
            }
        await fixture.StartAsync();
        for (int index = 0; index < cases.Count; index++)
        {
            var row = cases[index];
            int appearance = row.Original;
            ushort color = row.Original == 0 ? (ushort)0 : (ushort)7;
            using (var peer = Open(fixture))
            {
                peer.Select(roles[index].Slot); peer.Barrier();
                peer.Send(19, Move(row.Clone, row.Slot, row.Original));
                peer.Expect(1, 19, Build(w => { w.Write((byte)1); w.Write((byte)1); w.Write((short)0);
                    w.Write(1); w.Write((byte)3); w.Write(row.Slot); }));
                // 返回包裹的原件内容未变，ACK后直接进入来源/橱窗同步，不销毁重建。
                if (row.Original != 0)
                {
                    peer.Expect(0, 1449, Sources(row.Slot, 0));
                }
                // 换装改变1号橱窗内容：投影在Actor前按槽补发0x063F，客户端装扮栏缓存跟随新穿戴。
                That(peer.Expect(0, 0x063F).Body[0] == 0, "换装后补发1号橱窗单条，记录槽位不变");
                var actor = peer.Expect(0, 2).Body;
                var player = peer.Expect(0, 2).Body;
                Verify(actor, player, row.Name, row.Slot, row.Clone, appearance, color);
                peer.Barrier();
            }
            using (var peer = Open(fixture))
            {
                var packets = peer.Select(roles[index].Slot);
                Verify(packets[2].Body, packets[3].Body, row.Name, row.Slot, row.Clone, appearance, color);
                Bytes(peer.CloneAvatarSources, Sources(row.Slot, row.Original == 0 ? -1 : 0),
                    "重登来源表使用原件当前包裹格，无原件的默认外观不伪造来源");
                peer.Barrier();
                if (index == 0)
                {
                    peer.Send(19, Build(w =>
                    {
                        w.Write((byte)1); w.Write((short)0); w.Write(row.Original); w.Write(1);
                        w.Write((byte)1); w.Write((short)2); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
                    }));
                    peer.Expect(1, 19, Build(w => { w.Write((byte)1); w.Write((byte)1); w.Write((short)0);
                        w.Write(1); w.Write((byte)1); w.Write((short)2); }));
                    peer.Expect(0, 1449, Sources(row.Slot, 2));
                    peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681),
                        "时装同容器整件移格只回ACK和来源表，不把已有原件标成新物品"));
                    peer.Barrier();
                }
            }
            var detail = JsonSerializer.Deserialize<AvatarDetail>((string)fixture.Query("""
                SELECT a.detail FROM inventory_avatar_details a JOIN character_inventory_slots s ON s.item_uid=a.item_uid
                WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=$p1
                """, roles[index].Id, row.Slot).Single().Single()!)!;
            That(detail.ClearAvatarId == appearance && detail.Color1 == color && detail.Color2 == (color == 0 ? 0 : 8),
                "CMD19提交后的来源、染色和重登wire一致，空槽及觉醒空槽不保存固定默认EQU");
            if (row.Original == 0)
                That(detail.ClearAvatarSourceUid == 0 && fixture.Query(
                    "SELECT COUNT(*) FROM character_inventory_slots WHERE character_id=$p0 AND list_type IN (1,3)",
                    roles[index].Id).Single().Single() is long count && count == (row.Slot == 10 ? 2 : 1),
                    "空槽克隆只保存真实实例，不发放或存储基础外观替代物品");
            if (row.Original != 0)
                That(fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=1 AND slot_index=$p1",
                    roles[index].Id, index == 0 ? 2 : 0).Single().Single() is long uid && uid == detail.ClearAvatarSourceUid,
                    "来源绑定退回的真实原件UID，来源移格不修改克隆详情或角色revision之外的资产");
        }
        await fixture.StopAsync(); await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            peer.Select(roles[0].Slot);
            Bytes(peer.CloneAvatarSources, Sources(3, 2), "服务实例重建后仍绑定已移格原件");
            peer.Barrier();
            peer.Send(19, Build(w =>
            {
                w.Write((byte)3); w.Write((short)3); w.Write(cases[0].Clone); w.Write(1);
                w.Write((byte)1); w.Write((short)1); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
            }));
            peer.Expect(1, 19, Build(w => { w.Write((byte)1); w.Write((byte)3); w.Write((short)3);
                w.Write(1); w.Write((byte)1); w.Write((short)1); }));
            InventoryDeltaTestChecks.Read(peer, 1, 1, cases[0].Clone);
            peer.Expect(0, 1449, Sources(3, -1));
            That(peer.Expect(0, 0x063F).Body[0] == 0, "脱下装扮同样补发1号橱窗单条");
            peer.Expect(0, 2); peer.Expect(0, 2);
            peer.Barrier();
        }
        // 原件仍在包裹中时，手动脱下再穿到空槽也必须解除克隆。
        using (var peer = Open(fixture))
        {
            peer.Select(roles[0].Slot); peer.Barrier();
            peer.Send(19, MoveFrom(1, cases[0].Clone, 0));
            peer.Expect(1, 19); peer.Expect(0, 0x063F);
            Verify(peer.Expect(0, 2).Body, peer.Expect(0, 2).Body, cases[0].Name, 3, cases[0].Clone, 0, 0);
            peer.Barrier();
            var detail = JsonSerializer.Deserialize<AvatarDetail>((string)fixture.Query("""
                SELECT a.detail FROM inventory_avatar_details a JOIN character_inventory_slots s ON s.item_uid=a.item_uid
                WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=3
                """, roles[0].Id).Single().Single()!)!;
            That(detail is { ClearAvatarId: 0, ClearAvatarSourceUid: 0, Color1: 0, Color2: 0 } &&
                fixture.Query("SELECT COUNT(*) FROM character_inventory_slots WHERE character_id=$p0 AND list_type=1 AND slot_index=2",
                    roles[0].Id) is [[1L]], "脱下重穿持久化初始外观，仍持有原件不会自动重新克隆");
            peer.Send(19, Build(w =>
            {
                w.Write((byte)3); w.Write((short)3); w.Write(cases[0].Clone); w.Write(1);
                w.Write((byte)1); w.Write((short)1); w.Write(0); w.Write(0); w.Write(-1); w.Write((ushort)0);
            }));
            peer.Expect(1, 19); peer.Expect(0, 0x063F);
            peer.Expect(0, 2); peer.Expect(0, 2); peer.Barrier();
        }
        // 已有克隆卸下后覆盖另一真实实例，必须重采样该实例，而不是沿用旧来源UID。
        using (var peer = Open(fixture))
        {
            peer.Select(roles[0].Slot); peer.Barrier();
            peer.Send(19, MoveFrom(3, cases[0].Original, 0));
            peer.Expect(1, 19); peer.Expect(0, 0x063F); peer.Expect(0, 2); peer.Expect(0, 2); peer.Barrier();
            peer.Send(19, MoveFrom(1, cases[0].Clone, cases[0].Original));
            peer.Expect(1, 19);
            peer.Expect(0, 1449, Sources(3, 1)); peer.Expect(0, 0x063F); peer.Expect(0, 2); peer.Expect(0, 2); peer.Barrier();
            var detail = JsonSerializer.Deserialize<AvatarDetail>((string)fixture.Query("""
                SELECT a.detail FROM inventory_avatar_details a JOIN character_inventory_slots s ON s.item_uid=a.item_uid
                WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=3
                """, roles[0].Id).Single().Single()!)!;
            That(detail.ClearAvatarId == cases[0].Original && fixture.Query(
                "SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=1 AND slot_index=1",
                roles[0].Id) is [[var sourceUid]] && Equals(sourceUid, detail.ClearAvatarSourceUid),
                "重穿克隆后来源更新到本次被退回的真实实例UID，1449与存档一致");
            // #819：交换已提交，客户端下一次穿戴仍把实际占用的目标回显为0。
            string instances = fixture.Snapshot("SELECT item_uid,item_core,detail FROM character_inventory_items JOIN inventory_avatar_details USING(item_uid) WHERE character_id=$p0 ORDER BY item_uid", peer.Id);
            foreach (int id in new[] { cases[0].Original, cases[0].Clone })
            {
                peer.Send(19, MoveFrom(1, id, 0));
                peer.Expect(1, 19, Build(w => { w.Write((byte)1); w.Write((byte)1); w.Write((short)1);
                    w.Write(1); w.Write((byte)3); w.Write((short)3); }));
                if (id == cases[0].Original)
                    InventoryDeltaTestChecks.Read(peer, 1, 1, cases[0].Clone);
                peer.Expect(0, 1449); peer.Expect(0, 0x063F); peer.Expect(0, 2); peer.Expect(0, 2);
                peer.Barrier();
            }
            That(fixture.Snapshot("SELECT item_uid,item_core,detail FROM character_inventory_items JOIN inventory_avatar_details USING(item_uid) WHERE character_id=$p0 ORDER BY item_uid", peer.Id) == instances,
                "零目标回显往返交换保留全部实例UID、核心、染色及克隆来源详情");
            string stable = fixture.Snapshot("SELECT * FROM character_inventory_slots WHERE character_id=$p0 ORDER BY list_type,slot_index", peer.Id);
            peer.Send(19, MoveFrom(1, cases[0].Clone, 0));
            peer.Expect(1, 19, [0, 23, 0, 1, 3]);
            peer.Barrier();
            That(fixture.Snapshot("SELECT * FROM character_inventory_slots WHERE character_id=$p0 ORDER BY list_type,slot_index", peer.Id) == stable,
                "旧源模板重放仍拒绝，不能用零目标回显交换错误实例");
        }
        using (var peer = Open(fixture))
        {
            var packets = peer.Select(roles[0].Slot);
            Verify(packets[2].Body, packets[3].Body, cases[0].Name, 3, cases[0].Clone, cases[0].Original, 3, 4);
            Bytes(peer.CloneAvatarSources, Sources(3, 1), "零目标回显交换后重连恢复真实穿戴及原件关联");
            peer.Barrier();
            // CMD18的protobuf：装扮包裹1、来源格1、剩余秒数0、数量1。
            peer.Send(18, Build(w =>
            {
                w.Write(10u); w.Write(new byte[] { 0x10, 1, 0x1a, 6, 0x10, 1, 0x18, 0, 0x20, 1 });
            }));
            peer.Expect(1, 18); peer.Expect(0, 14); peer.Expect(0, 1449, Sources(3, -1)); peer.Barrier();
        }
        using (var peer = Open(fixture))
        {
            var packets = peer.Select(roles[0].Slot);
            Verify(packets[2].Body, packets[3].Body, cases[0].Name, 3, cases[0].Clone, 0, 0);
            Bytes(peer.CloneAvatarSources, Sources(3, -1), "删除源装扮后重选角色清除来源表");
            peer.Barrier();
            That(fixture.Query("""
                SELECT json_extract(a.detail,'$.ClearAvatarId'),COALESCE(json_extract(a.detail,'$.ClearAvatarSourceUid'),0),
                    json_extract(a.detail,'$.Color1'),json_extract(a.detail,'$.Color2')
                FROM inventory_avatar_details a JOIN character_inventory_slots s ON s.item_uid=a.item_uid
                WHERE s.character_id=$p0 AND s.list_type=3 AND s.slot_index=3
                """, roles[0].Id) is [[0L, 0L, 0L, 0L]] &&
                fixture.Query("SELECT COUNT(*) FROM character_inventory_slots WHERE character_id=$p0 AND list_type=1 AND slot_index=2",
                    roles[0].Id) is [[1L]], "重选清理外观与染色并落库，同模板另一实例仍保留但不能冒充来源");
        }
        using (var peer = Open(fixture))
        {
            var packets = peer.Select(roles[1].Slot);
            Verify(packets[2].Body, packets[3].Body, cases[1].Name, 3, 101500878, 0, 0);
            peer.Barrier();
        }
        int weaponSwap = cases.FindIndex(entry => entry.Slot == 10 && entry.Original > 0);
        if (weaponSwap >= 0)
        {
            var row = cases[weaponSwap];
            using var peer = Open(fixture);
            peer.Select(roles[weaponSwap].Slot);
            peer.Barrier();
            // 城镇脱下当前克隆，穿普通武器装扮，再换穿克隆。
            peer.Send(19, Build(writer =>
            {
                writer.Write((byte)3); writer.Write(row.Slot); writer.Write(row.Clone); writer.Write(1);
                writer.Write((byte)1); writer.Write((short)1); writer.Write(0);
                writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
            }));
            peer.Expect(1, 19);
            InventoryDeltaTestChecks.Read(peer, 1, 1, row.Clone);
            peer.Expect(0, 1449, Sources(row.Slot, -1));
            peer.Expect(0, 0x063F);
            peer.Expect(0, 2);
            peer.Expect(0, 2);
            peer.Barrier();
            peer.Send(19, Move(row.Original, row.Slot, 0));
            peer.Expect(1, 19);
            peer.Expect(0, 0x063F);
            Verify(peer.Expect(0, 2).Body, peer.Expect(0, 2).Body, row.Name, row.Slot, row.Original, 0, 7);
            peer.Barrier();
            peer.Send(19, Move(row.Clone, row.Slot, row.Original, source: 1));
            peer.Expect(1, 19);
            peer.Expect(0, 1449, Sources(row.Slot, 1));
            peer.Expect(0, 0x063F);
            Verify(peer.Expect(0, 2).Body, peer.Expect(0, 2).Body, row.Name, row.Slot, row.Clone, row.Original, 7);
            peer.Barrier();
            That(fixture.Query("""
                SELECT json_extract(a.detail,'$.ClearAvatarId'),json_extract(a.detail,'$.ClearAvatarSourceUid'),source.item_uid
                FROM inventory_avatar_details a JOIN character_inventory_slots worn ON worn.item_uid=a.item_uid
                JOIN character_inventory_slots source ON source.character_id=worn.character_id
                WHERE worn.character_id=$p0 AND worn.list_type=3 AND worn.slot_index=10
                  AND source.list_type=1 AND source.slot_index=1
                """, peer.Id) is [[long sourceId, long sourceUid, long bagUid]] &&
                sourceId == row.Original && sourceUid == bagUid,
                "按城镇换穿流程保留克隆本体、刚被替换的真实武器装扮及其实例关联");
        }

        static InventoryItem Item(long uid, InventorySlot position, int id) =>
            new(uid, position, new(id, ItemKind.Avatar, checked((int)uid))) { Avatar = new() { Color1 = 7, Color2 = 8 } };
        static byte[] Move(int id, short slot, int original, short source = 0) => Build(w =>
        {
            w.Write((byte)1); w.Write(source); w.Write(id); w.Write(1); w.Write((byte)3); w.Write(slot);
            w.Write(original); w.Write(0); w.Write(-1); w.Write((ushort)0);
        });
        static byte[] MoveFrom(short source, int id, int original) => Build(w =>
        {
            w.Write((byte)1); w.Write(source); w.Write(id); w.Write(1); w.Write((byte)3); w.Write((short)3);
            w.Write(original); w.Write(0); w.Write(-1); w.Write((ushort)0);
        });
        static byte[] Sources(short linkedSlot, int bagSlot) => Build(w =>
        {
            w.Write((byte)11);
            for (byte slot = 0; slot < 11; slot++)
            {
                w.Write(slot);
                w.Write((ushort)(slot == linkedSlot && bagSlot >= 0 ? bagSlot + 12 : 0));
            }
        });
        static void Verify(byte[] actor, byte[] player, string name, short slot, int physical, int appearance, ushort color, ushort secondColor = 8)
        {
            int at = 134 + NameWidth(name);
            That(actor[at - 1] == (slot == 10 ? 2 : 1) && actor[at] == slot && U32(actor, at + 1) == physical &&
                U32(actor, at + 16) == appearance && player[126] == (slot == 10 ? 2 : 1) && player[127] == slot &&
                U32(player, 128) == physical && U32(player, 141) == appearance,
                "Actor及Player保持真实克隆模板，只传真实覆盖来源，空槽由客户端选择基础外观");
            if (slot == 10)
                That(actor[at + 25] == 12 && U32(actor, at + 26) > 0 && U32(actor, at + 41) == 0,
                    "空武器克隆与实际武器独立传输，二者均不伪造克隆来源");
            That(U32(actor, at + 5) == 4 && U16(actor, at + 9) == color && U16(actor, at + 11) == (color == 0 ? 0 : secondColor),
                "Actor借用染色与关联编号来自同一已提交详情");
            int sockets = slot == 9 ? 187 : 153;
            That(U32(player, sockets) == 30 && U32(player, sockets + 34) == 4 &&
                U16(player, sockets + 38) == color && U16(player, sockets + 40) == (color == 0 ? 0 : secondColor),
                "Player装扮孔位和染色保持完整；9槽的前置RAW30不挤占实例扩展");
            if (slot == 9)
                That(U32(actor, at + 20) == 30 && U32(player, 145) == 30,
                    "关联光环在附魔前携带额外RAW30，不能沿普通装扮宽度截断");
        }
    }
}
