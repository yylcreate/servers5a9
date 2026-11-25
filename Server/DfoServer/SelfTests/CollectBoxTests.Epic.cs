using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.CollectBox;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Projection;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class CollectBoxTests
{
    public static async Task RunEpicAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        var items = resources.ItemResources;
        var catalog = items.EpicCollection ?? throw new InvalidDataException("史诗收集测试需要候选PVF");
        var box = items.EpicCollectionNativeBox;
        var counts = catalog.Entries.GroupBy(entry => entry.Level).Select(group => group.Count()).ToArray();
        That(counts.SequenceEqual([185, 147, 245]), "史诗收集保留旧540件并完整加入37种圣耀武器");
        int[] saintIds = [101000728,101010864,101020674,101030741,101040493,
            102000514,102010577,102020483,102030485,102040548,
            104000549,104010535,104020533,104030537,104040553,
            106000500,106010528,106020573,106030605,106040472,
            108000466,108010436,108020420,108030470,108040424,
            109000482,109010440,109030332,109040315,
            114000237,114010216,114020122,114030116,116000145,116010125,116020122,116030152];
        foreach (int id in saintIds)
            That(catalog.TryGet(id, out var saint) && saint.Level == 90 &&
                items.Items.Get(id) is { EquipmentSlot: 12, Rarity: 4 } &&
                items.Items.Get(id).Name.StartsWith("圣耀救赎", StringComparison.Ordinal),
                "全职业37种圣耀使用正式90级史诗武器模板，不把设计图或礼盒计入");
        foreach (int count in box is null ? Array.Empty<int>() : new[] { 0, 1, 3, 127, 128, 245 })
        {
            var ids = catalog.Entries.GroupBy(entry => entry.Level).SelectMany(group => group.Take(count))
                .Select(entry => entry.ItemId).ToImmutableSortedSet();
            var native = CollectBoxProjection.BuildNativeState(catalog, box!, ids);
            var actual = new int[3];
            foreach (var state in native.Items)
            {
                int slot = state.PhysicalSlot;
                actual[slot / 8] += 2 << (slot % 8);
            }
            That(actual.SequenceEqual(counts.Select(total => 2 * Math.Min(total, count))),
                "三组原生基础奖励可同时表示完整件数");
        }

        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "epic-collection"), resources: resources);
        var repository = new CharacterRepository(fixture.Database, epicCollection: catalog);
        var legacy = new CharacterRepository(fixture.Database);
        var owners = new AccountOwners();
        using (var directOwner = owners.Acquire("epic-direct", () => { }))
        {
            new AuthenticationService(new AuthenticationRepository(fixture.Database)).Create(directOwner.Account, NativeLoginWire.Digest);
            var direct = repository.Create(directOwner, new("EpicDirect", resources.Towns.Room, resources.Towns.InitialReturn)
                { AcceptedStoryLevel = 1 });
            direct = repository.CommitInventory(directOwner, direct,
                new(direct.Inventory, direct.Inventory with { AccountCargo = direct.Inventory.AccountCargo with { Capacity = 8 } },
                    "legacy_warehouse_fixture"));
            InventorySlot[] positions = [new(InventoryListType.Main, 13), new(InventoryListType.Equipment, 12),
                new(InventoryListType.PersonalCargo, 0), new(InventoryListType.AccountCargo, 0)];
            for (int i = 0; i < positions.Length; i++)
            {
                var core = InventoryRewardGrantService.Create(items.Items.Get(saintIds[i]), 1, fixture.UtcNow);
                var next = direct.Inventory with { Items = direct.Inventory.Items.Add(new(0, positions[i], core)) };
                direct = repository.CommitInventory(directOwner, direct, new(direct.Inventory, next, "reward_grant_core"));
                That(direct.Inventory.EpicCollection.Contains(saintIds[i]) && direct.Inventory.EpicCollection.Count == i + 1 &&
                    repository.LoadCharacter(directOwner, direct.Slot).Inventory.EpicCollection.SetEquals(direct.Inventory.EpicCollection),
                    "背包、穿戴、个人仓和账号仓直接取得圣耀均在同一事务登记，重载后保持");
            }
            var rentalCore = InventoryRewardGrantService.Create(items.Items.Get(saintIds[4]), 1, fixture.UtcNow) with { IsRental = true };
            var rentalInventory = direct.Inventory with { Items = direct.Inventory.Items.Add(new(0, new(InventoryListType.Main, 14), rentalCore)) };
            direct = repository.CommitInventory(directOwner, direct, new(direct.Inventory, rentalInventory, "reward_grant_core"));
            That(!direct.Inventory.EpicCollection.Contains(saintIds[4]), "租赁圣耀不会因扩大容器范围获得永久收录");
        }
        using var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { });
        using var other = owners.Acquire("epic-other", () => { });
        var authentication = new AuthenticationService(new AuthenticationRepository(fixture.Database));
        authentication.Create(owner.Account, LoginCredentials.DevelopmentDigest);
        authentication.Create(other.Account, NativeLoginWire.Digest);
        Character New(CharacterRepository db, AccountOwners.Lease account, string name) =>
            db.Create(account, new(name, resources.Towns.Room, resources.Towns.InitialReturn) { AcceptedStoryLevel = 1 });
        var role = New(repository, owner, "EpicMain");
        var alt = New(repository, owner, "EpicAlt");
        var foreign = New(repository, other, "EpicOther");
        var old = New(legacy, owner, "EpicHistory");
        var now = fixture.UtcNow;
        var first = items.Items.Get(catalog.Entries[0].ItemId);
        var historical = items.Items.Get(catalog.Entries.First(entry => entry.Level == 90).ItemId);
        var historicalSaint = items.Items.Get(saintIds[^1]);
        var ignored = items.Items.Get(catalog.Entries.First(entry => entry.Level == 95).ItemId);
        InventoryPlan Acquisition(Character current, ItemTemplate template, string reason) =>
            new(current.Inventory, Grant(current, template, 1, now, items.EpicPieces).Inventory, reason);

        old = legacy.CommitInventory(owner, old, Acquisition(old, historical, "reward_grant_core"));
        old = legacy.CommitInventory(owner, old, Acquisition(old, historicalSaint, "reward_grant_core"));
        old = legacy.CommitInventory(owner, old, Acquisition(old, ignored, "gm_character_copy"));
        var oldItem = old.Inventory.Items.Single(item => item.Core.ItemId == historical.Id);
        old = legacy.CommitInventory(owner, old, InventoryDeleteService.Plan(old.Inventory, oldItem.Position, historical.Id, 1).Plan!);
        legacy.Delete(owner, new(old.Id, old.Slot, old.Name, old.Revision));
        fixture.Sql("INSERT INTO schema_metadata(key,value) VALUES('epic_collection_opening_v1','complete'),('epic_collection_warehouse_opening_v1','complete')");
        That(repository.BackfillEpicCollection() == 2 && repository.BackfillEpicCollection() == 0,
            "旧完成标记下新增圣耀和原目录实得装备离包及删角后仍可补录，克隆流水跳过且重跑幂等");
        role = repository.LoadCharacter(owner, role.Slot);
        That(role.Inventory.EpicCollection.SetEquals([historical.Id, historicalSaint.Id]), "原史诗及新增圣耀历史收录按账号安装");

        var plan = Acquisition(role, first, "reward_grant_core");
        using (var db = Open(fixture.Database))
            Execute(db, "CREATE TRIGGER fail_epic BEFORE INSERT ON account_epic_collection BEGIN SELECT RAISE(ABORT,'epic rollback'); END");
        Reject<SqliteException>(() => repository.CommitInventory(owner, role, plan), "史诗账本失败触发原库存事务回滚");
        That(!repository.LoadCharacter(owner, role.Slot).Inventory.Items.Any(item => item.Core.ItemId == first.Id),
            "库存取得不能先于史诗账本提交");
        using (var db = Open(fixture.Database))
            Execute(db, "DROP TRIGGER fail_epic");
        role = repository.CommitInventory(owner, role, plan);
        role = repository.CommitInventory(owner, role, Acquisition(role, first, "reward_grant_core"));
        var granted = role.Inventory.Items.First(item => item.Core.ItemId == first.Id);
        role = repository.CommitInventory(owner, role, InventoryDeleteService.Plan(role.Inventory, granted.Position, first.Id, 1).Plan!);
        That(role.Inventory.EpicCollection.SetEquals([first.Id, historical.Id, historicalSaint.Id]) &&
            new CharacterRepository(fixture.Database, epicCollection: catalog).LoadCharacter(owner, alt.Slot)
                .Inventory.EpicCollection.SetEquals([first.Id, historical.Id, historicalSaint.Id]) &&
            repository.LoadCharacter(other, foreign.Slot).Inventory.EpicCollection.IsEmpty,
            "同账号换角与新仓储读同一集合，重复取得和销毁不改变已收录记录");

        var oldBox = box is not null ? items.CollectBoxes.Entries.First(entry => entry.Index != box.Index) :
            new CollectBoxCatalog(CatalogText.Replace("101 -5", "490705309 -5")).Get(2);
        var oldSlot = oldBox.Slots.First(slot => slot.ItemId > 0);
        var pearl = items.Items.Get(oldSlot.ItemId);
        role = repository.CommitInventory(owner, role, Acquisition(role, pearl, "reward_grant_core"));
        var pearlItem = role.Inventory.Items.Single(item => item.Core.ItemId == pearl.Id);
        var oldState = role.CollectBox.Add(oldBox.Index, oldSlot.PhysicalSlot, oldSlot.ItemId);
        var removedPearl = InventoryDeleteService.Plan(role.Inventory, pearlItem.Position, pearl.Id, 1).Plan!;
        role = repository.CommitCollectBox(owner, new(role, oldState, removedPearl));
        using (var db = Open(fixture.Database))
            Execute(db, "CREATE TRIGGER fail_return BEFORE DELETE ON character_collectbox_slots BEGIN SELECT RAISE(ABORT,'mail rollback'); END");
        Reject<SqliteException>(() => repository.ReturnLegacyCollectBoxes(items.Items, now), "宝珠邮件写入后清槽故障");
        using (var db = Open(fixture.Database))
        {
            That(Scalar(db, "SELECT count(*) FROM mailbox_messages") == 0 &&
                Scalar(db, "SELECT count(*) FROM character_collectbox_slots") == 1,
                "返还失败既不复制宝珠也不丢原槽");
            Execute(db, "DROP TRIGGER fail_return");
        }
        That(repository.ReturnLegacyCollectBoxes(items.Items, now) == (1, 1) &&
            repository.ReturnLegacyCollectBoxes(items.Items, now) == (0, 0),
            "返还一次后旧状态清零，重跑无重复邮件");
        using (var db = Open(fixture.Database))
            That(Scalar(db, $"SELECT count(*) FROM mailbox_messages WHERE recipient_id={role.Id} AND expires_at IS NULL") == 1,
                "旧宝珠归还原角色的无邮件期限系统信");

        var warehousePersonal = items.Items.Get(catalog.Entries[1].ItemId);
        var warehouseAccount = items.Items.Get(catalog.Entries[186].ItemId);
        var personalWarehouse = new InventorySlot(InventoryListType.PersonalCargo, 0);
        var accountWarehouse = new InventorySlot(InventoryListType.AccountCargo, 0);
        InventoryItem Stored(ItemTemplate template, InventorySlot slot) =>
            new(0, slot, InventoryRewardGrantService.Create(template, 1, now));
        void SeedWarehouse(AccountOwners.Lease account, Character character, params InventoryItem[] stock)
        {
            var current = legacy.LoadCharacter(account, character.Slot);
            var stockState = current.Inventory with { Items = current.Inventory.Items.AddRange(stock) };
            if (stock.Any(entry => entry.Position.List == InventoryListType.AccountCargo))
                stockState = stockState with { AccountCargo = stockState.AccountCargo with { Capacity = 8 } };
            legacy.CommitInventory(account, current, new(current.Inventory, stockState, "legacy_warehouse_fixture"));
        }
        SeedWarehouse(owner, alt, Stored(warehousePersonal, personalWarehouse),
            Stored(warehousePersonal, accountWarehouse), Stored(warehouseAccount, accountWarehouse with { Index = 1 }),
            Stored(historical, accountWarehouse with { Index = 2 }),
            Stored(items.Items.Get(saintIds[0]), new(InventoryListType.Main, 20)),
            Stored(items.Items.Get(saintIds[1]), new(InventoryListType.Equipment, 12)));
        var rental = Stored(warehousePersonal, personalWarehouse with { Index = 1 });
        SeedWarehouse(other, foreign, Stored(warehouseAccount, personalWarehouse),
            rental with { Core = rental.Core with { IsRental = true } },
            Stored(ignored, new(InventoryListType.Main, 10)));
        const string warehouseRows = """
            SELECT s.account,s.character_id,s.list_type,s.slot_index,s.item_uid,i.item_core,i.updated_at
            FROM character_inventory_slots s JOIN character_inventory_items i ON i.item_uid=s.item_uid
            WHERE s.list_type IN (0,2,3,12) ORDER BY s.item_uid
            """;
        const string ledgerRows = "SELECT account,item_id,acquired_at FROM account_epic_collection ORDER BY account,item_id";
        var warehouseAssets = fixture.Snapshot(warehouseRows);
        var originalLedger = fixture.Snapshot(ledgerRows);
        using (var db = Open(fixture.Database))
            Execute(db, """
                CREATE TRIGGER fail_epic_warehouse BEFORE INSERT ON schema_metadata
                WHEN NEW.key LIKE 'epic_collection_owned_opening_v2:%'
                BEGIN SELECT RAISE(ABORT,'epic warehouse rollback'); END
                """);
        Reject<SqliteException>(() => repository.BackfillEpicOwnedCollection(), "持有补录在完成标记写入时回滚");
        That(fixture.Snapshot(ledgerRows) == originalLedger && fixture.Snapshot(warehouseRows) == warehouseAssets,
            "仓库补录失败后保留旧记录、原仓库和重试资格");
        using (var db = Open(fixture.Database))
            Execute(db, "DROP TRIGGER fail_epic_warehouse");

        if (box is null)
        {
            using var db = Open(fixture.Database);
            using var insert = db.CreateCommand();
            insert.CommandText = "INSERT INTO account_epic_collection(account,item_id) VALUES($account,$item)";
            insert.Parameters.AddWithValue("$account", owner.Account);
            var itemId = insert.Parameters.Add("$item", SqliteType.Integer);
            foreach (var entry in catalog.Entries.Where(entry => entry.Level == 95))
            {
                itemId.Value = entry.ItemId;
                insert.ExecuteNonQuery();
            }
        }

        await fixture.StartAsync(isolatedProcess: true);
        That(repository.LoadCharacter(owner, alt.Slot).Inventory.EpicCollection.Contains(warehousePersonal.Id) &&
            repository.LoadCharacter(owner, role.Slot).Inventory.EpicCollection.Contains(warehouseAccount.Id) &&
            repository.LoadCharacter(owner, role.Slot).Inventory.EpicCollection.IsSupersetOf([saintIds[0], saintIds[1]]) &&
            repository.LoadCharacter(other, foreign.Slot).Inventory.EpicCollection.SetEquals([warehouseAccount.Id, ignored.Id]),
            "旧完成标记不阻断新目录，启动补录覆盖四类容器和全新圣耀，隔离账号并排除租赁装备");
        That(fixture.Snapshot(warehouseRows) == warehouseAssets && repository.BackfillEpicOwnedCollection() == 0,
            "补录重试成功后原 UID、归属、槽位、核心、更新时间均保留，再运行保持幂等");
        using var peer = TcpPeer.Open(fixture);
        peer.Select();
        if (box is null)
        {
            That(peer.CollectBoxes.Select(packet => packet.Body[0]).SequenceEqual(new byte[] { 3, 2, 1 }),
                "原收集箱窗口收到三个等级的固定箱号");
            That(peer.CollectBoxes[0].Body[1] == 1 && peer.CollectBoxes[0].Body[7] == 2 &&
                BinaryPrimitives.ReadInt32LittleEndian(peer.CollectBoxes[0].Body.AsSpan(8)) == first.Id &&
                BinaryPrimitives.ReadInt32LittleEndian(peer.CollectBoxes[0].Body.AsSpan(12)) == warehousePersonal.Id &&
                peer.CollectBoxes[1].Body[1] == 0 && peer.CollectBoxes[1].Body[7] == 5 &&
                BinaryPrimitives.ReadInt32LittleEndian(peer.CollectBoxes[1].Body.AsSpan(8)) == historical.Id &&
                BinaryPrimitives.ReadInt32LittleEndian(peer.CollectBoxes[1].Body.AsSpan(12)) == warehouseAccount.Id &&
                peer.CollectBoxes[2].Body[1] == 0, "入城亮格包含历史、仓库及背包和穿戴圣耀，按模板去重");
            var full = peer.CollectBoxes[2].Body;
            That(full[7] == 245 && full.Length == 8 + 245 * sizeof(int) &&
                Enumerable.Range(0, 245).Select(index => BinaryPrimitives.ReadInt32LittleEndian(full.AsSpan(8 + index * sizeof(int))))
                    .SequenceEqual(catalog.Entries.Where(entry => entry.Level == 95).Select(entry => entry.ItemId)),
                "95级满箱保留245件及原生槽位顺序");
            peer.Send(1023, [2]);
            peer.Expect(1, 1023, [2, 2]);
            var refresh = peer.Expect(0, 1030).Body;
            That(refresh[0] == 2 && refresh[1] == 0 && refresh[7] == 5, "原生选箱回包切换显示并重绘亮格");
            peer.Send(1023, [0]);
            peer.Expect(1, 1023, [0, 0x5F, 0]);
            peer.Send(1024, [2, 0, 0, 0, 0, 0, 0, 0]);
            peer.Expect(1, 1024, [0, 0x5F, 0]);
            peer.Send(1025, [2, 0, 0, 0, 0]);
            peer.Expect(1, 1025, [0, 0x5F, 0]);
            That((long)fixture.Query("SELECT count(*) FROM character_collectbox_slots")[0][0] == 0,
                "原生选箱、放入和取出均未写入旧箱资产");
            return;
        }
        var nativePacket = peer.CollectBoxes.Single();
        That(nativePacket.Body[0] == 9 && nativePacket.Body[1] == 1 && nativePacket.Body[7] == 2,
            "普通客户端进城只接收原生属性，不被推送图鉴公告");
        peer.Send(1023, [oldBox.Index]);
        peer.Expect(1, 1023, [0, 0x5F, 0]);
        const string nonce = "1234567890abcdef1234567890abcdef";
        peer.Send(870, Encoding.ASCII.GetBytes($"EPIC_BOX/1 {nonce} {peer.Id + 1}"));
        peer.Send(870, Encoding.ASCII.GetBytes($"EPIC_BOX/1 {nonce} {peer.Id}"));
        var collected = new List<int>();
        for (int part = 0; part < 6; part++)
        {
            var body = peer.Expect(0, 1709).Body;
            That(BinaryPrimitives.ReadInt32LittleEndian(body) == 10 &&
                Encoding.ASCII.GetString(body, 4, 10) == "EPIC_BOX/1", "图鉴复用原生公告封套");
            string[] fields = Encoding.ASCII.GetString(body, 18, body.Length - 19).Split('|');
            That(fields[0] == nonce && fields[1] == peer.Id.ToString() && long.Parse(fields[2]) > 0 &&
                fields[3] == "2" && int.Parse(fields[4]) == part && fields[5] == "6", "图鉴六片绑定本次角色、请求和版本");
            var payload = Convert.FromBase64String(fields[6]);
            That(payload.Length == 360, "每片固定90个模板");
            for (int offset = 0; offset < payload.Length; offset += 4)
            {
                int encoded = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset));
                int index = part * 90 + offset / 4;
                That((encoded & int.MaxValue) == catalog.Entries[index].ItemId, "每格使用冻结模板");
                if (encoded < 0)
                    collected.Add(encoded & int.MaxValue);
            }
        }
        That(collected.SequenceEqual(new[] { first.Id, warehousePersonal.Id, historical.Id, warehouseAccount.Id }),
            "图鉴亮格覆盖历史流水、新入包和仓库补录，按账号去重");
    }
}
