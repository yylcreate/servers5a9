using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Creatures;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class CreatureResourceSafetyTests
{
    public static async Task RunTcpAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "creature-resource-safety"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        ushort blockedId, recoveredId;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var role = CharacterCreation.Prepare("PetFull", resources.Characters.Get(0),
                resources.Towns.Room, resources.Towns.InitialReturn, null);
            InventoryItem Pet(int id, InventorySlot slot) => new(0, slot, new(id, ItemKind.Creature, 0)) { Creature = new() };
            var worn = Pet(400991111, new(InventoryListType.Equipment, 26));
            var full = role.Inventory.Items.Add(worn).AddRange(Enumerable.Range(0, 140)
                .Select(index => Pet(63032, new(InventoryListType.Pet, (short)index))));
            blockedId = repository.Create(owner, role with { Inventory = role.Inventory with { Items = full } }).Id;
            recoveredId = repository.Create(owner, role with { Name = "PetRecover", Inventory = role.Inventory with
                { Items = role.Inventory.Items.Add(worn) } }).Id;
        }
        await fixture.StartAsync();
        using var peer = TcpPeer.Open(fixture);
        peer.Send(8, [255, 255, 2]);
        peer.Send(4, [0, 0]);
        peer.Expect(1, 4, [0, 96, 0]);
        var rejected = peer.Expect(0, 502);
        Bytes(rejected.Body, Notice("已穿戴的宠物暂时缺少技能资源，为避免闪退，本次未进入游戏。请用GM卸下宠物，或在宠物背包腾出足够空格后重试。"),
            "满包选角明确拒绝后发送原生502中文提示，不发送成功选角或断开连接");
        That(fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE character_id=$p0 AND action_name='creature_resource_recovery'", blockedId) is [[0L]],
            "实际TCP拒绝没有部分恢复审计");
        peer.Send(4, [1, 0]);
        var ack = peer.Expect(1, 4);
        That(ack.Body[0] == 1 && TcpPeer.U16(ack.Body, 9) == recoveredId, "同连接拒绝后仍能选择另一角色");
        bool notified = false;
        for (int count = 0; count < 256; count++)
        {
            var packet = peer.Read();
            if (packet is not { Kind: 0, Opcode: 502 }) continue;
            Bytes(packet.Body, Notice("已将缺少技能资源的宠物卸回宠物背包，原有属性和培养数据均已保留。资源修复前暂不能穿戴或幻化。"),
                "实际TCP恢复成功仅在选角成功后发明确中文说明");
            notified = true;
            break;
        }
        That(notified && fixture.Query("SELECT count(*),count(DISTINCT coalesce(item_uid_before,item_uid_after)) FROM inventory_audit_log " +
            "WHERE character_id=$p0 AND action_name='creature_resource_recovery'", recoveredId) is [[2L, 1L]],
            "实际TCP安全卸宠仅记录同一UID的两个变化槽，不复制实例或重复恢复");

        static byte[] Notice(string text) => TcpPeer.Build(writer =>
        {
            var bytes = CharacterName.Encoding.GetBytes(text);
            writer.Write((byte)0); writer.Write(bytes.Length); writer.Write(bytes);
        });
    }

    public static void Run(TcpTestResources resources)
    {
        string root = Path.Combine(Path.GetTempPath(), "S5A9-creature-resource-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "game.db");
        try
        {
            var repository = new CharacterRepository(path);
            var owners = new AccountOwners();
            using var owner = owners.Acquire("creature-resource", () => { });
            var candidate = CharacterCreation.Prepare("PetSafe", resources.Characters.Get(0),
                resources.Towns.Room, resources.Towns.InitialReturn, null);
            InventoryItem Pet(int id, InventorySlot slot) => new(0, slot, new(id, ItemKind.Creature, 0))
            {
                Creature = new() { Name = "原宠物", Level = 23, Experience = 417, Satiety = 79,
                    SatietyFraction = 151, FeedEffectExpiresAt = 2130000000, FeedSkillRecoveryRate = 7 }
            };
            var equipment = new InventorySlot(InventoryListType.Equipment, 26);
            var skin = new InventorySlot(InventoryListType.Equipment, 33);
            var original = repository.Create(owner, candidate with { EquipmentSlotFlags = 0xff,
                Inventory = candidate.Inventory with { Items = candidate.Inventory.Items
                    .Add(Pet(400991111, equipment)).Add(Pet(400991112, skin))
                    .Add(Pet(63032, new(InventoryListType.Pet, 0))) } });
            Reject<InvalidDataException>(() => CharacterSelection.Prepare(repository, owner, original,
                resources.Towns, ImmutableHashSet<int>.Empty, null,
                channel: new(new(2, 46), 40, "[beast]")), "直接选角准备先拒绝不满足资格的频道");
            Reject<InvalidDataException>(() => CharacterSelection.Prepare(repository, owner,
                original with { PvpPrivate = new(7) }, resources.Towns, ImmutableHashSet<int>.Empty, null),
                "直接选角准备先拒绝专用角色进入普通频道");
            var deniedSelection = repository.LoadCharacter(owner, 0);
            That(deniedSelection.Revision == original.Revision &&
                deniedSelection.Inventory.Items.OrderBy(item => item.Uid).SequenceEqual(original.Inventory.Items.OrderBy(item => item.Uid)),
                "频道资格拒绝不卸宠、不写库存及revision");
            var recovery = CreatureResourceSafety.Recover(original);
            That(recovery.Accepted && recovery.Plan is { Changed: true } && recovery.Plan.OverflowItems.IsEmpty,
                "两槽缺源宠物一起规划恢复，不转新奖励邮件");
            foreach (var slot in new[] { equipment, skin })
            {
                var old = original.Inventory.Find(slot)!;
                var saved = recovery.Plan!.After.Items.Single(item => item.Uid == old.Uid);
                That(saved.Position.List == InventoryListType.Pet && saved.Position.Index is 1 or 2 &&
                    saved with { Position = old.Position } == old,
                    "恢复计划逐字段保留UID、核心、培养、名字及饲料效果");
            }
            Sql("CREATE TRIGGER fail_pet_recovery AFTER INSERT ON inventory_audit_log WHEN NEW.action_name='creature_resource_recovery' " +
                "BEGIN SELECT RAISE(ABORT,'pet recovery rollback'); END");
            var session = new GameSession(repository, resources.Towns, owner);
            Reject<Microsoft.Data.Sqlite.SqliteException>(() => session.Select(0), "选角卸宠审计晚失败向外传播");
            var failed = repository.LoadCharacter(owner, 0);
            That(session.Selected is null, "晚失败不安装在线快照");
            That(failed.Revision == original.Revision, $"晚失败不写revision: {original.Revision}/{failed.Revision}");
            That(failed.Inventory.Items.OrderBy(item => item.Uid).SequenceEqual(original.Inventory.Items.OrderBy(item => item.Uid)),
                "晚失败整批回滚，不先卸一只，完整实例按UID逐项相等");
            Sql("DROP TRIGGER fail_pet_recovery");
            session.Select(0); session.MarkReady();
            var selected = session.Selected!;
            That(session.CreatureRecoveredOnSelection && selected.Inventory.Find(equipment) is null &&
                selected.Inventory.Find(skin) is null, "选角投影前两只宠物均已卸下且留下通知事实");
            foreach (var old in original.Inventory.Items.Where(item => item.Position.List == InventoryListType.Equipment &&
                         item.Position.Index is 26 or 33))
                That(selected.Inventory.Items.Single(item => item.Uid == old.Uid) with { Position = old.Position } == old,
                    "数据库提交后仍保留原实例完整详情");
            session.ReturnToRoster(); session.Select(0); session.MarkReady();
            That(!session.CreatureRecoveredOnSelection, "重登不重复卸宠或重复提示恢复");
            selected = session.Selected!;
            var blocked = selected.Inventory.Items.Single(item => item.Core.ItemId == 400991111);
            var catalog = resources.ItemResources.Items;
            foreach (var target in new[] { equipment, skin })
            {
                That(!InventoryMoveService.Allows(selected, target, blocked.Core, catalog), "实装和幻化共用缺资源准入");
                var move = InventoryMoveService.Plan(selected,
                    new(blocked.Position, blocked.Core.ItemId, 1, target, 0, 0, -1, 0, 0), catalog, 1000);
                That(!move.Accepted && move.RejectReason == CreatureResourceSafety.UnavailableReason,
                    "正向穿戴有明确拒绝原因且不产生计划");
                var reverse = InventoryMoveService.Plan(selected,
                    new(target, 0, 1, blocked.Position, blocked.Core.ItemId, 0, -1, 0, 0), catalog, 1000);
                That(!reverse.Accepted && reverse.RejectReason == CreatureResourceSafety.UnavailableReason,
                    "反向空格拖拽不能绕过准入");
                InventoryResult Wear(Character character) => new(true, 0, new(character.Inventory,
                    character.Inventory with { Items = character.Inventory.Items.Replace(blocked, blocked with { Position = target }) },
                    "test_pet_resource_bypass", new(character)));
                var denied = session.PlanAndCommitInventory(Wear);
                That(!denied.Accepted && denied.RejectReason == CreatureResourceSafety.UnavailableReason &&
                    ReferenceEquals(selected, session.Selected), "共同提交门禁拦下绕过移动服务的穿戴计划");
                Reject<CreatureResourceUnavailableException>(() => repository.CommitInventory(owner, selected, Wear(selected).Plan!),
                    "直接库存事务仍拒绝危险穿戴");
                That(repository.LoadCharacter(owner, 0).Revision == selected.Revision, "拒绝不写revision或资产");
            }
            var moveInBag = InventoryMoveService.Plan(selected,
                new(blocked.Position, blocked.Core.ItemId, 1, new(InventoryListType.Pet, 3), 0, 0, -1, 0, 0), catalog, 1000);
            That(moveInBag.Accepted, "缺源宠物仍能在背包正常整理");
            var normal = selected.Inventory.Items.Single(item => item.Core.ItemId == 63032);
            var wearNormal = InventoryMoveService.Plan(selected,
                new(normal.Position, normal.Core.ItemId, 1, equipment, 0, 0, -1, 0, 0), catalog, 1000);
            That(wearNormal.Accepted, "普通宠物不受临时精确限制影响");
            InventoryService.Commit(repository, owner, selected, wearNormal);
            var normalRole = repository.LoadCharacter(owner, 0);
            var equippedNormal = normalRole.Inventory.Find(equipment)!;
            var evolve = new InventoryPlan(normalRole.Inventory, normalRole.Inventory with { Items = normalRole.Inventory.Items
                .Replace(equippedNormal, equippedNormal with { Core = equippedNormal.Core with { ItemId = 400991112 } }) },
                "test_pet_evolution", new(normalRole));
            Reject<CreatureResourceUnavailableException>(() => repository.CommitInventory(owner, normalRole, evolve),
                "同UID在装备槽进化成缺源宠物仍被末级拒绝");

            // 宠物页仅0..139；宠物装备与饲料页的空位不能借作宠物格。
            using var fullOwner = owners.Acquire("creature-resource-full", () => { });
            var fullCandidate = candidate with { Name = "PetFull", EquipmentSlotFlags = 0xff,
                Inventory = candidate.Inventory with { Items = candidate.Inventory.Items
                    .AddRange(Enumerable.Range(0, 139).Select(index => Pet(63032, new(InventoryListType.Pet, (short)index))))
                    .Add(Pet(400991111, equipment)).Add(Pet(400991112, skin)) } };
            var full = repository.Create(fullOwner, fullCandidate);
            var fullSession = new GameSession(repository, resources.Towns, fullOwner);
            Reject<CreatureResourceCapacityException>(() => fullSession.Select(0), "仅一个空格不能部分卸下两只缺源宠物");
            var unchanged = repository.LoadCharacter(fullOwner, 0);
            That(fullSession.Selected is null && unchanged.Revision == full.Revision &&
                unchanged.Inventory.Items.OrderBy(item => item.Uid).SequenceEqual(full.Inventory.Items.OrderBy(item => item.Uid)),
                "空间不足不改库存、位置或revision");
            var oneWorn = full with { Inventory = full.Inventory with { Items = full.Inventory.Items
                .Remove(full.Inventory.Find(skin)!) } };
            That(CreatureResourceSafety.Recover(oneWorn).Plan!.After.Find(new(InventoryListType.Pet, 139))?.Core.ItemId == 400991111,
                "只需一格时可使用宠物页最后一个合法空位");
            var oldPlan = CreatureResourceSafety.Recover(full with { Inventory = full.Inventory with { Items = full.Inventory.Items
                .Remove(full.Inventory.Find(new(InventoryListType.Pet, 0))!) } });
            using var replacement = owners.Acquire(fullOwner.Account, () => { });
            Reject<InvalidOperationException>(() => InventoryService.Commit(repository, fullOwner, full, oldPlan),
                "旧owner不能借恢复计划改写新会话");

            void Sql(string sql)
            {
                using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path + ";Pooling=False");
                db.Open(); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
    }
}
