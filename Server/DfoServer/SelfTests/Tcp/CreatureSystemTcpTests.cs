using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Creatures;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class CreatureSystemTcpTests
{
    public static async Task RunAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        CreatureResourceSafetyTests.Run(resources);
        await CreatureResourceSafetyTests.RunTcpAsync(options, root, resources);
        CreatureSessionTests.Run(resources.Towns, resources.Characters);
        DungeonSettlementTests.RunCreatures(resources.Archive, resources.ItemResources);
        CreatureQuestTests.Run(resources);
        var catalog = resources.ItemResources.Creatures;
        var belz = catalog.Get(63032)!;
        That(belz is { Species: 12, EvolutionLevel: 20, MaximumLevel: 50 } &&
            catalog.Get(63033) is { Species: 13, EvolutionQuest: true, EvolutionSpecies: 14 } &&
            catalog.Evolution(belz, 13)?.ItemId == 63033 && catalog.Level(283, belz) == 19 && catalog.Level(315, belz) == 20,
            "原版PVF普通宠物经验表、等级及两段进化资格");
        That(catalog.Get(63407) is { Name: "", UsesExperienceItems: true, ItemsPerLevel: 10,
            SelectiveGrowth: { ItemA: 10098003, ItemB: 10098002, ExperienceItem: 10098004 } },
            "原版CRE嵌套成长类型和每级喂食次数可被正式解析器读取");
        That(catalog.ExperienceItem(10005895) is { Kind: 1, Amount: 50 } &&
            catalog.ExperienceItem(10005896) is { Kind: 2, Amount: 1, CoolTime: 1000 } &&
            catalog.ExperienceItem(10005898) is { Kind: 3, Amount: 50 } && !catalog.RenameCard(10005895),
            "当前PVF三种普通宠物经验道具按标签注册，不再落入恢复药或改名卡路径");
        var clock = new ConsumableUseSessionTests.FakeClock();
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "creature-system"), resources: resources, clock: clock);
        var repository = new CharacterRepository(fixture.Database);
        ushort id;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var candidate = CharacterCreation.Prepare("PetTcp", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            var created = repository.Create(owner, candidate with { Inventory = candidate.Inventory with { Items = candidate.Inventory.Items
                .Add(new(0, CreatureRules.EquippedSlot, new(63032, ItemKind.Creature, 0)) { Creature = new() { Satiety = 14 } })
                .Add(new(0, new(InventoryListType.Pet, 189), new(24, ItemKind.CreatureConsumable, 4)))
                .Add(new(0, new(InventoryListType.Pet, 190), new(25, ItemKind.CreatureConsumable, 2)))
                .Add(new(0, new(InventoryListType.Pet, 191), new(10005895, ItemKind.CreatureConsumable, 2)))
                .Add(new(0, new(InventoryListType.Pet, 192), new(490004549, ItemKind.CreatureConsumable, 2))) } });
            id = created.Id;
            repository.Create(owner, candidate with { Name = "PetGrow", Inventory = candidate.Inventory with { Items = candidate.Inventory.Items
                .Add(new(0, CreatureRules.EquippedSlot, new(63407, ItemKind.Creature, 0))
                    { Creature = new() { Mode = 1, Mode1Field0 = 10, Mode1Field1 = 5, Experience = 199, Level = 20 } })
                .Add(new(0, new(InventoryListType.Main, 65), new(10098003, ItemKind.Consumable, 1)))
                .Add(new(0, new(InventoryListType.Main, 66), new(10098004, ItemKind.Consumable, 1)))
                .Add(new(0, new(InventoryListType.Main, 67), new(10098002, ItemKind.Consumable, 3))) } });
            repository.Create(owner, candidate with { Name = "PetExp", Inventory = candidate.Inventory with { Items = candidate.Inventory.Items
                .Add(new(0, CreatureRules.EquippedSlot, new(63407, ItemKind.Creature, 0))
                    { Creature = new() { Mode = 1, Mode1Field0 = 10, Mode1Field1 = 5, Experience = 195, Level = 20 } })
                .Add(new(0, new(InventoryListType.Main, 66), new(10098004, ItemKind.Consumable, 2))) } });
        }
        await fixture.StartAsync();
        long uid = ReadPet().Uid;
        using (var peer = Open(fixture))
        {
            peer.Select();
            peer.Barrier();
            That(ReadPet().Creature!.Name == "" &&
                fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE action_name='creature_normalize' AND character_id=$p0", peer.Id) is [[0L]],
                "资源名非空的旧空名宠物选角不补名或额外保存");
            peer.Send(101, Build(writer => writer.Write(peer.Id)));
            peer.Expect(0, 104, Build(writer => writer.Write(peer.Id))); peer.Barrier();
            byte[] message = [3, 0, 0, .. Build(writer => writer.Write((int)peer.Id)), .. Name("你好")];
            peer.Send(122, message);
            peer.Expect(0, 119, [3, .. Build(writer => writer.Write(peer.Id)), 0, .. Name("你好")]); peer.Barrier();
            peer.Send(100, [190, 0, 7, .. Name("小伙伴")]);
            peer.Expect(1, 100, [1, 190, 0, 7]);
            peer.Expect(0, 101, [.. Build(writer => writer.Write(peer.Id)), .. Name("小伙伴")]); peer.Barrier();
            That(ReadPet().Uid == uid && ReadPet().Creature!.Name == "小伙伴" && Count(190) == 1,
                "真实100消费源换名卡，同UID名称及详情原子保存");
            foreach (uint check in new uint[] { 0x5306, 0x23FF })
            {
                peer.Send(44, Build(writer => { writer.Write((ushort)191); writer.Write((byte)7); writer.Write(check); writer.Write(10005895); writer.Write(0); }));
                peer.Expect(1, 44, Build(writer => { writer.Write((byte)1); writer.Write((ushort)191); writer.Write((byte)7); writer.Write(check); writer.Write(10005895); }));
                peer.Expect(0, 102, check == 0x5306 ? [1, 0, 1, 0, 0, 0] : [2, 0, 2, 0, 0, 0]);
                peer.Barrier();
            }
            That(Count(191) == 0 && ReadPet() is { Creature: { Level: 2, Experience: 2, Name: "小伙伴", Satiety: 14 } } capsulePet &&
                capsulePet.Uid == uid, "实收44校验值原样返回；先消费ACK再102，同UID经验跨级，最后一件不重复发送14扣源");
            byte[] Upgrade(uint check) => Build(writer => { writer.Write((ushort)192); writer.Write((byte)7); writer.Write(check); writer.Write(490004549); writer.Write(0); });
            peer.Send(44, Upgrade(3));
            peer.Expect(1, 44, [1, 192, 0, 7, 3, 0, 0, 0, .. Build(writer => writer.Write(490004549))]);
            peer.Expect(0, 102, [3, 0, .. Build(writer => writer.Write(catalog.ExperienceAtLevel(3)))]); peer.Barrier();
            peer.Send(479); peer.Expect(0, 21); peer.Expect(0, 356); peer.Barrier();
            byte[] Feed(uint check) => Build(writer => { writer.Write((ushort)189); writer.Write((byte)7); writer.Write(check); writer.Write(24); writer.Write(0); });
            void ExpectFeed(uint check, int satiety)
            {
                peer.Expect(1, 44, [1, 189, 0, 7, .. Build(writer => writer.Write(check)), 24, 0, 0, 0]);
                peer.Expect(0, 103, Build(writer => { writer.Write((int)uid); writer.Write(satiety); }));
                peer.Barrier();
            }
            void ExpectFeedRejected(uint check)
            {
                peer.Expect(1, 44, [0, 123, 0, 7, .. Build(writer => writer.Write(check)), 24, 0, 0, 0]);
                peer.Barrier();
            }
            peer.Send(44, Feed(0x77C9));
            ExpectFeed(0x77C9, 44);
            That(Count(189) == 3 && ReadPet().Creature is { Satiety: 44, FeedSkillRecoveryRate: -20 },
                "升级券后可立即喂食，只扣一次饲料，103按i32饱食同步且无获得动画");
            clock.Advance(TimeSpan.FromMilliseconds(235));
            peer.Send(44, Feed(0x498B));
            ExpectFeed(0x498B, 74);
            That(Count(189) == 2, "城镇饱食未满时接受现场第二次不同校验值的请求");
            peer.Send(44, Feed(0x77C9));
            ExpectFeedRejected(0x77C9);
            That(Count(189) == 2 && ReadPet().Creature is { Satiety: 74 },
                "下一次喂食成功后重放较早请求不扣件或增加饱食");
            clock.Advance(TimeSpan.FromMilliseconds(325));
            peer.Send(44, Feed(0x025B));
            ExpectFeed(0x025B, 100);
            peer.Send(44, Feed(0x4F16));
            ExpectFeedRejected(0x4F16);
            That(Count(189) == 1 && ReadPet().Creature is { Satiety: 100 },
                "同一选角内连续喂满，满饱食后仍遵守增益道具冷却");
            peer.Send(44, Upgrade(4));
            peer.Expect(1, 44, [0, 123, 0, 7, 4, 0, 0, 0, .. Build(writer => writer.Write(490004549))]); peer.Barrier();
            That(Count(192) == 1, "其它道具使用不清除升级券自身冷却，失败不扣件");
            clock.Advance(TimeSpan.FromSeconds(1));
            peer.Send(44, Upgrade(5));
            peer.Expect(1, 44, [1, 192, 0, 7, 5, 0, 0, 0, .. Build(writer => writer.Write(490004549))]);
            peer.Expect(0, 102, [4, 0, .. Build(writer => writer.Write(catalog.ExperienceAtLevel(4)))]); peer.Barrier();
            That(Count(192) == 0 && ReadPet().Creature is { Level: 4, Satiety: 100 }, "饲料十秒冷却不阻塞自身冷却已结束的升级券");
            peer.Send(44, Feed(0x025B));
            ExpectFeedRejected(0x025B);
            That(Count(189) == 1 && ReadPet().Creature is { Satiety: 100 },
                "跨道具后重复喂食请求仍在原窗口内被拒绝");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            That(ReadPet().Uid == uid && ReadPet().Creature is { Level: 4, Satiety: 100, Name: "小伙伴" } &&
                ReadPet().Creature!.Experience == catalog.ExperienceAtLevel(4),
                "重新连接保留胶囊经验、宠物名称和饱食，不自动再消费道具");
            peer.Send(100, [190, 0, 7, .. Name("")]);
            peer.Expect(1, 100, [1, 190, 0, 7]);
            peer.Expect(0, 101, [.. Build(writer => writer.Write(peer.Id)), .. Name("")]); peer.Barrier();
            That(ReadPet().Uid == uid && ReadPet().Creature!.Name == "" && Count(190) == 0,
                "空白改名真实消费一次卡并通知空DSTR，不重新填入CRE名");
            string before = State();
            fixture.Sql("CREATE TRIGGER pet_feed_abort AFTER INSERT ON inventory_audit_log WHEN NEW.action_name='creature_feed' " +
                "BEGIN SELECT RAISE(ABORT,'pet rollback'); END");
            peer.Send(44, Build(writer => { writer.Write((ushort)189); writer.Write((byte)7); writer.Write(1u); writer.Write(24); writer.Write(0); }));
            peer.Closed();
            That(State() == before && Count(189) == 1, "饲料与宠物详情已写后的SQL错误整笔回滚，无先行成功ACK");
            fixture.Sql("DROP TRIGGER pet_feed_abort");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            That(ReadPet().Uid == uid && ReadPet().Creature!.Name == "" && Count(190) == 0,
                "清除自定义名后重新连接保持空名和已提交扣卡");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(1);
            peer.Barrier();
            That(fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE action_name='creature_normalize' AND character_id=$p0", peer.Id) is [[0L]],
                "显式空CRE的已初始化成长宠物选角不补名、不写归一事务或发送多余改名通知");
            InventoryItem exchangeMaterial;
            using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
                exchangeMaterial = repository.LoadCharacter(owner, 1).Inventory.Find(new(InventoryListType.Main, 67))!;
            peer.Send(44, Build(writer => { writer.Write((ushort)65); writer.Write((byte)0); writer.Write(0u); writer.Write(10098003); writer.Write(0); }));
            peer.Expect(1, 44, Build(writer => { writer.Write((byte)1); writer.Write((ushort)65); writer.Write((byte)0); writer.Write(0u); writer.Write(10098003); }));
            peer.Expect(0, 102, [21, 1, 200, 0, 0, 0, 10, 6]);
            peer.Expect(0, 106, [131, 1, (byte)peer.Id, (byte)(peer.Id >> 8)]);
            peer.Expect(0, 105); peer.Expect(0, 14);
            peer.Barrier();
            using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
            {
                var saved = repository.LoadCharacter(owner, 1);
                var evolved = saved.Inventory.Find(CreatureRules.EquippedSlot)!;
                That(catalog.Get(evolved.Core.ItemId) is { Species: 387, UsesExperienceItems: true } &&
                    evolved.Creature is { Level: 21, Experience: 200, Mode1Field1: 6 } && saved.Inventory.Find(new(InventoryListType.Main, 65)) is null,
                    "原版PVF A类成长到21级，按亲密度进化387，只消费实际Main源");
                var retained = saved.Inventory.Find(new(InventoryListType.Main, 67));
                That(retained == exchangeMaterial, $"兑换材料完整实例不变：UID {exchangeMaterial.Uid}/{retained?.Uid}，" +
                    $"数量 {exchangeMaterial.Core.Count}/{retained?.Core.Count}，期限 {exchangeMaterial.ExpireTime}/{retained?.ExpireTime}");
            }
        }
        using (var peer = Open(fixture))
        {
            peer.Select(2);
            peer.Barrier();
            That(fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE action_name='creature_normalize' AND character_id=$p0", peer.Id) is [[0L]],
                "显式空CRE的已初始化成长宠物选角不补名、不写归一事务或发送多余改名通知");
            peer.Send(44, Build(writer => { writer.Write((ushort)66); writer.Write((byte)0); writer.Write(1u); writer.Write(10098004); writer.Write(0); }));
            peer.Expect(1, 44, Build(writer => { writer.Write((byte)1); writer.Write((ushort)66); writer.Write((byte)0); writer.Write(1u); writer.Write(10098004); }));
            peer.Expect(0, 102, [21, 1, 200, 0, 0, 0, 10, 5]);
            peer.Expect(0, 106, [128, 1, (byte)peer.Id, (byte)(peer.Id >> 8)]);
            peer.Expect(0, 105); peer.Expect(0, 14); peer.Barrier();
            using (var peerAgain = Open(fixture))
            {
                peer.Closed(); peerAgain.Select(2);
                peerAgain.Send(44, Build(writer => { writer.Write((ushort)66); writer.Write((byte)0); writer.Write(2u); writer.Write(10098004); writer.Write(0); }));
                peerAgain.Expect(1, 44, Build(writer => { writer.Write((byte)1); writer.Write((ushort)66); writer.Write((byte)0); writer.Write(2u); writer.Write(10098004); }));
                peerAgain.Expect(0, 102, [21, 1, 205, 0, 0, 0, 10, 5]); peerAgain.Barrier();
            }
        }
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "宠物使用、换名与恢复后数据库完整");

        InventoryItem ReadPet()
        {
            using var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { });
            return repository.LoadCharacter(owner, 0).Inventory.Find(CreatureRules.EquippedSlot)!;
        }
        int Count(short slot) => fixture.Query("SELECT item_core FROM character_inventory_items i JOIN character_inventory_slots s USING(item_uid) " +
            "WHERE s.character_id=$p0 AND s.list_type=7 AND s.slot_index=$p1", id, slot) is [var row]
            ? JsonSerializer.Deserialize<ItemCore>((string)row[0])!.Count : 0;
        string State() => fixture.Snapshot("SELECT * FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", id) +
            fixture.Snapshot("SELECT * FROM inventory_creature_details ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM character_inventory_slots WHERE character_id=$p0 ORDER BY item_uid", id);
    }
}
