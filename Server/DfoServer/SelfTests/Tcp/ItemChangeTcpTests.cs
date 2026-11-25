using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class ItemChangeTcpTests
{
    const int Converter = 490703661, Perfume = 490703655, Coin = 490703687;
    static readonly InventorySlot ConverterSlot = new(InventoryListType.Main, 74);
    static readonly InventorySlot PerfumeSlot = new(InventoryListType.Main, 78);

    public static async Task RunAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        Inventory.ItemChangeTests.RunCore();
        var assets = resources.ItemResources;
        var items = assets.Items;
        That(items.ItemChange(Converter)?.Resolve(Perfume) is { TotalWeight: 100000 } perfume &&
            perfume.Select(3999) == 490703655 && perfume.Select(4000) == 490703656 && perfume.Select(99999) == 490703658 &&
            items.StackableAction(Converter) is { Label: ItemChangeDefinition.Label, ClientType: ItemChangeDefinition.Action } &&
            items.NeededMaterials(Converter) is [(Coin, 1)], "27003香水组、权重、动作和商店价格均来自真实资源");
        That(items.ItemChange(10159140)?.Resolve(100980030) is { } olympus &&
            olympus.Select(0) == 100980030 && olympus.Select(olympus.TotalWeight - 1) == 100980034 &&
            items.ItemChange(10162692)?.Resolve(115560059)?.Select(0) == 115560058,
            "真实宠物和装扮转换表的重复输入/输出块按目标所属组接入");
        var clock = new ConsumableUseSessionTests.FakeClock();
        var candidate = CharacterCreation.Prepare("ChangeTcp", resources.Characters.Get(0), resources.Towns.Room,
            resources.Towns.InitialReturn, resources.Learning.Get);
        InventoryItem Create(int id, InventorySlot position, int count = 1) =>
            InventoryRewardGrantService.CreateItem(items.Get(id), position,
                InventoryRewardGrantService.Create(items.Get(id), count, clock.GetUtcNow()));
        var coinSlot = new InventorySlot(ItemSlotBoundService.List(items.Get(Coin).Kind),
            ItemSlotBoundService.Range(items.Get(Coin).Kind, candidate.Inventory).Start);
        var avatar = new InventorySlot(InventoryListType.Avatar, 5);
        var pet = new InventorySlot(InventoryListType.Pet, 5);
        var locked = Create(490703656, new(InventoryListType.Main, 79));
        var petSeed = Create(100990211, pet);
        candidate = candidate with { Inventory = candidate.Inventory with { Items = [
            .. candidate.Inventory.Items,
            Create(Converter, ConverterSlot, 2),
            Create(Perfume, PerfumeSlot),
            locked with { Core = locked.Core with { EquipmentLockId = 1 } },
            Create(Coin, coinSlot, 3),
            Create(10162692, new(InventoryListType.Main, 75)),
            Create(115560058, avatar),
            Create(10310204, new(InventoryListType.Main, 76)),
            petSeed with { Creature = petSeed.Creature! with { Name = "reset", Level = 5 } }
        ] } };
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "item-change"), resources: resources, clock: clock);
        var repository = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
            CheckPlacement(repository.Create(owner, candidate), items, assets.GoldLimits, assets.EpicPieces, clock);
        await fixture.StartAsync();

        byte[] rejected = [0, 19, 0];
        byte[] convert = Request(PerfumeSlot, Perfume, ConverterSlot.Index);
        using (var peer = Open(fixture, fixture.Options.DevelopmentAccount))
        {
            peer.Send(882, convert);
            peer.Expect(1, 882, rejected);
            peer.Select(inventoryNotices: [(0, 251)]);
            peer.Barrier();
            var before = Snapshot();
            foreach (byte[] invalid in new byte[][] { convert[..8], [.. convert, 0],
                Request(PerfumeSlot, Perfume + 1, ConverterSlot.Index),
                Request(new(InventoryListType.Equipment, 12), Perfume, ConverterSlot.Index),
                Request(locked.Position, locked.Core.ItemId, ConverterSlot.Index),
                Request(PerfumeSlot, Perfume, PerfumeSlot.Index) })
            {
                peer.Send(882, invalid);
                peer.Expect(1, 882, rejected);
            }
            // 161不是515的消费入口：不能仅因动作号相同就扣一张转换剂。
            peer.Send(515, [74, 0, 0, 0, 0, 0, 0, 161, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            peer.Expect(1, 515, [0, 0, 0, 74, 0, 0, 161]);
            peer.Barrier();
            That(before == Snapshot(), "无效请求和伪走515不改变库存、冷却或审计");

            fixture.Sql("CREATE TRIGGER reject_item_change BEFORE INSERT ON inventory_audit_log " +
                "WHEN NEW.action_name='item_change' BEGIN SELECT RAISE(ABORT,'item change rollback'); END");
            peer.Send(882, convert);
            peer.Closed();
            That(before == Snapshot(), "转换的晚期持久化失败回滚工具、原物、产物及审计");
            fixture.Sql("DROP TRIGGER reject_item_change");
        }
        int receivedPerfume;
        using (var peer = Open(fixture, fixture.Options.DevelopmentAccount))
        {
            peer.Select(inventoryNotices: [(0, 251)]);
            peer.Barrier();
            peer.Send(882, convert);
            byte[] delta = peer.Expect(0, 14).Body;
            var output = Read().Inventory.Find(new(InventoryListType.Main, 65))!;
            receivedPerfume = output.Core.ItemId;
            That(receivedPerfume is >= 490703655 and <= 490703658, "已提交产物来自真实香水组");
            BoosterTcpTests.Entry(delta, 65, receivedPerfume, 1);
            BoosterTcpTests.Entry(delta, ConverterSlot.Index, Converter, 1);
            BoosterTcpTests.Entry(delta, PerfumeSlot.Index, -1, 0);
            peer.Expect(1, 882, [1, 0, 65, 0]);
            peer.Barrier();
            That(Read().Inventory.Find(coinSlot)?.Core.Count == 3, "仅扣一张券和一份目标，商店标价材料不扣");
            peer.Send(882, convert);
            peer.Expect(1, 882, rejected);
            peer.Barrier();

            peer.Send(882, Request(avatar, 115560058, 75));
            BoosterTcpTests.Entry(peer.Expect(0, 14).Body, 75, -1, 0);
            var avatarDelta = peer.Expect(0, 14).Body;
            That(avatarDelta[0] == 1 && U16(avatarDelta, 1) == 2 && U16(avatarDelta, 3) == 0 &&
                U32(avatarDelta, 5) == 115560059 && avatarDelta.Length == 3 + 2 * (123 + 42),
                "装扮先按原生完整附加块同步，再以列表1的真实槽回执");
            peer.Expect(1, 882, [1, 1, 0, 0]);
            peer.Barrier();

            peer.Send(882, Request(pet, 100990211, 76));
            BoosterTcpTests.Entry(peer.Expect(0, 14).Body, 76, -1, 0);
            var petDetail = peer.Expect(0, 105).Body;
            var petDelta = peer.Expect(0, 14).Body;
            var savedPet = Read().Inventory.Find(new(InventoryListType.Pet, 0))!;
            That(petDetail[0] == 1 && U32(petDetail, 1) == savedPet.Uid &&
                petDelta[0] == 7 && U16(petDelta, 3) == 0 && U32(petDelta, 5) == 100990230,
                "宠物详情先于引用该UID的背包差量，随后才发成功");
            peer.Expect(1, 882, [1, 7, 0, 0]);
            peer.Barrier();
            That(savedPet.Creature is { Name: "", Level: 1 }, "活体宠物转换按本版确认提示重置等级和名称");
        }
        using (var peer = Open(fixture, fixture.Options.DevelopmentAccount))
        {
            peer.Select(inventoryNotices: [(0, 251)]);
            peer.Barrier();
            var saved = Read().Inventory;
            That(saved.Find(new(InventoryListType.Main, 65))?.Core.ItemId == receivedPerfume &&
                saved.Find(new(InventoryListType.Avatar, 0)) is { Core.ItemId: 115560059, Avatar: not null } &&
                saved.Find(new(InventoryListType.Pet, 0)) is { Core.ItemId: 100990230, Creature.Level: 1 } &&
                saved.Find(PerfumeSlot) is null && saved.Find(ConverterSlot)?.Core.Count == 1,
                "重登恢复转换和扣除后的资产，没有重发或丢失附属详情");
        }

        Character Read()
        {
            using var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { });
            return repository.LoadCharacter(owner, 0);
        }
        string Snapshot() => fixture.Snapshot("SELECT id,revision FROM characters ORDER BY id") +
            fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM character_inventory_slots ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM character_consumable_states ORDER BY character_id,item_id,kind") +
            fixture.Snapshot("SELECT * FROM inventory_audit_log ORDER BY audit_id");
    }

    static void CheckPlacement(Character character, ItemCatalog items, GoldLimitCatalog gold, EpicPieceCatalog pieces, TimeProvider clock)
    {
        // 资源测试不依赖 TCP 随机结果；满页目标仍剩一件时，只允许合回同模板，不给不同模板开额外格。
        var inventory = character.Inventory;
        var source = inventory.Find(ConverterSlot)!;
        var target = inventory.Find(PerfumeSlot)!;
        target = target with { Core = target.Core with { Value = 2 } };
        var range = ItemSlotBoundService.Range(ItemKind.Consumable, inventory);
        var bag = Enumerable.Range(range.Start, range.End - range.Start + 1)
            .Select(i => i == source.Position.Index ? source : i == target.Position.Index ? target :
                new InventoryItem(i + 10, new(InventoryListType.Main, (short)i), new(15, ItemKind.Consumable, 1)));
        var full = character with { Inventory = inventory with { Items = [.. bag] } };
        var request = new ItemChangeRequest(ConverterSlot, PerfumeSlot, Perfume);
        var firstOutcome = new InventoryItemChangeService(items, gold, pieces, clock, _ => 0);
        var same = firstOutcome.Plan(full, request, out var slot);
        That(same is { Accepted: true, Plan: { } plan } && slot == PerfumeSlot &&
            plan.After.Find(PerfumeSlot) == target && plan.After.Find(ConverterSlot)?.Core.Count == 1,
            "抽回同款时仍扣券，合回旧堆也能定位结果槽");
        var different = new InventoryItemChangeService(items, gold, pieces, clock, _ => 4000).Plan(full, request, out _);
        That(different is { Accepted: false, Plan: null } && full.Inventory.Find(ConverterSlot) == source &&
            full.Inventory.Find(PerfumeSlot) == target, "满页无法放入新模板时不扣除任一输入");

        var equipment = new InventorySlot(InventoryListType.Main, 9);
        var until = (int)clock.GetUtcNow().ToUnixTimeSeconds() + 60;
        var old = new InventoryItem(200, equipment, new(100352735, ItemKind.Equipment, 999999900)
        {
            Attr = 7, GenuineUpgrade = 3, EnchantCardId = 12, AmplifyType = 1, AmplifyValue = 20,
            ExpireTime = until, DisjointForbidden = true, TradeRestriction = 1
        });
        var ancient = character with { Inventory = inventory with { Items =
            [source with { Core = new(10158122, ItemKind.Consumable, 1) }, old] } };
        var planEquipment = firstOutcome.Plan(ancient, new(ConverterSlot, equipment, old.Core.ItemId), out slot).Plan;
        That(planEquipment?.After.Find(slot) is { Uid: 0, Core: { ItemId: 100352735, Upgrade: 0, GenuineUpgrade: 0,
                EnchantCardId: 0, AmplifyType: 0, ExpireTime: var deadline, DisjointForbidden: true, TradeRestriction: 1 } } &&
            deadline == until && planEquipment.After.Find(ConverterSlot) is null,
            "装备转换创建新核心并清除打造，不延长原期限或解除实例限制");
    }

    static byte[] Request(InventorySlot target, int item, short source)
    {
        byte[] body = new byte[9];
        body[0] = (byte)target.List;
        BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(1), target.Index);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(3), item);
        BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(7), source);
        return body;
    }
}
