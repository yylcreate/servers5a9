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

internal static partial class CeraPackageTcpTests
{
    static async Task LegacyPackagesAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        int[] boxes = [2683004, 2682848, 2682851, 2682854];
        (int Id, int Count)[] fate = [(2747697, 1), (2747698, 1), (2747699, 1), (2747700, 1), (2747701, 1)];
        (int Id, int Count)[] erza = [(2747524, 1), (2747528, 1), (2682802, 5), (2682806, 5), (25, 2), (2682609, 200)];
        var items = resources.ItemResources;
        var fateOuter = items.Boosters.Get(2683006);
        var fateInner = items.AvatarPackages.Get(2683028);
        That(fateOuter.Available && fateOuter.PackageRewards.IsDefaultOrEmpty &&
            fateOuter.PackageSelections is [{ Rewards: [{ ItemId: 2683028, Count: 1 }] }] &&
            fateInner.Available && fateInner.SelectionCount == 1 && fateInner.Categories is [{ Rows.Length: 3 }],
            "Fate外盒唯一奖励是自选子盒，三职业外观选择保留在子盒内");
        foreach (int box in boxes)
        {
            That(items.Items.Get(box).StackableType == "[usable cera package] 0", "旧礼包必须走背包可使用类型，不能仅让服务端接受伪造518");
            var actual = items.Boosters.Get(box);
            var expected = box == boxes[0] ? fate : erza;
            That(actual.Available && actual.PackageSelections.IsDefaultOrEmpty &&
                actual.PackageRewards.Select(row => (row.ItemId, row.Count)).SequenceEqual(expected),
                "Fate五称号与艾露莎三版本的完整六项数量保持原资源");
        }
        // 原三元组中的3是装扮永久档；不能误按3天，也不能将有孔档降成默认无孔。
        var permanentPackage = items.Boosters.Get(2681615);
        That(permanentPackage.Available && permanentPackage.PackageRewards.Length == 7, "旧永久装扮礼包保留七项固定奖励");
        foreach (var reward in permanentPackage.PackageRewards)
        {
            var template = items.Items.Get(reward.ItemId);
            var avatar = items.AvatarPackages.GetAvatar(reward.ItemId);
            That(template.Kind == ItemKind.Avatar && avatar.PendingRule is null && avatar.Types.Length > 3 &&
                avatar.Types[3].Days == 0 && avatar.Types[3].Sockets == template.AvatarSockets &&
                template.Expiration == new ItemExpiration(), "永久档规范化必须与默认核心期限和孔位等价");
        }
        FixedRewardRouting(resources);

        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "legacy-cera-package"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
            repository.Create(owner, new("LegacyCera", resources.Towns.Room, resources.Towns.InitialReturn)
            {
                Job = 0, Level = 95, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills,
                Inventory = new([.. boxes.Select((id, index) => new InventoryItem(0, Bag((short)(3 + index)),
                    InventoryRewardGrantService.Create(items.Items.Get(id)))),
                    new(0, Bag(7), InventoryRewardGrantService.Create(items.Items.Get(2683006))),
                    new(0, Bag(8), InventoryRewardGrantService.Create(items.Items.Get(2681548), shopExpiration: true)),
                    new(0, Bag(81), InventoryRewardGrantService.Create(items.Items.Get(2683533), shopExpiration: true))])
            });
        await fixture.StartAsync();
        string? committed = null;
        for (int index = 0; index < boxes.Length; index++)
        {
            short slot = (short)(3 + index);
            using var peer = Open(fixture);
            peer.Select(); peer.Barrier();
            string before = State();
            Send(peer, slot, [(1106, 0)]); peer.Expect(1, 518, [0, 4, 0]); peer.Barrier();
            That(State() == before, "固定旧礼包错选请求不消耗源或改变资产");
            if (index == 1)
            {
                fixture.Sql("CREATE TRIGGER fail_legacy_package BEFORE INSERT ON inventory_audit_log BEGIN SELECT RAISE(ABORT,'legacy package rollback'); END");
                Send(peer, slot); peer.Closed();
                That(State() == before, "宠物、称号、消耗品、改名卡、源和UID在晚期SQL失败时全部回滚");
                fixture.Sql("DROP TRIGGER fail_legacy_package");
                using var restored = Open(fixture);
                restored.Select(); restored.Barrier();
                OpenAndCheck(restored, slot, index);
            }
            else OpenAndCheck(peer, slot, index);
            committed = JsonSerializer.Serialize(Saved().Inventory);
        }
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            string before = State();
            foreach (short slot in new short[] { 8, 81 })
            {
                Send(peer, slot); peer.Expect(1, 518, [0, 4, 0]); peer.Barrier();
                That(State() == before, "多分支礼包或直接装扮奖励不能省略选择与属性");
            }
            Send(peer, 7, [(1106, 0)]); peer.Expect(1, 518, [0, 4, 0]); peer.Barrier();
            That(State() == before, "唯一奖励外盒仍拒绝伪造选择，不消耗源或生成资产");
            fixture.Sql("CREATE TRIGGER fail_fate_outer BEFORE INSERT ON inventory_audit_log BEGIN SELECT RAISE(ABORT,'fate outer rollback'); END");
            Send(peer, 7); peer.Closed();
            That(State() == before, "唯一奖励外盒SQL失败整体回滚源、子盒、UID、版本与审计");
            fixture.Sql("DROP TRIGGER fail_fate_outer");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            Send(peer, 7); peer.Expect(1, 518, [1, 7, 0]);
            byte[] delta = peer.Expect(0, 14).Body;
            That(delta[0] == 0 && U16(delta, 1) == 2 && delta.Length == 249,
                "原生空选择只发布耗尽外盒和一个完整自选子盒");
            BoosterTcpTests.Entry(delta, 7, -1, 0);
            peer.Barrier();
            var child = Saved().Inventory.Items.Single(item => item.Core.ItemId == 2683028);
            That(Saved().Inventory.Find(Bag(7)) is null && child.Position.List == InventoryListType.Main &&
                child.Core.Count == 1 && child.Uid != 0 && child.ExpireTime == 0 &&
                Saved().Inventory.Items.All(item => item.Position.List != InventoryListType.Avatar),
                "唯一奖励按原数量永久入包，未自动代选三职业皮肤");
            string before = State();
            Send(peer, 7); peer.Expect(1, 518, [0, 4, 0]);
            Send(peer, child.Position.Index); peer.Expect(1, 518, [0, 4, 0]); peer.Barrier();
            That(State() == before, "外盒重放不重复发奖，自选子盒空选择仍不消费或自动选皮肤");
            peer.Send(160, Build(writer =>
            {
                writer.Write(child.Position.Index); writer.Write(1); writer.Write((byte)0); writer.Write((byte)0);
                writer.Write(101580138); writer.Write((byte)1); writer.Write(101580138);
                writer.Write((byte)0); writer.Write((byte)0);
            }));
            BoosterTcpTests.ExpectAck(peer, 2683028, child.Position.Index, [(101580138, 1)]);
            BoosterTcpTests.Entry(peer.Expect(0, 14).Body, child.Position.Index, -1, 0);
            byte[] avatar = peer.Expect(0, 14).Body;
            That(avatar[0] == 1 && U16(avatar, 1) == 1 && avatar.Length == 168,
                "子盒显式选择才发布一件真实鬼剑士皮肤");
            peer.Barrier();
            var saved = Saved();
            That(saved.Inventory.Items.All(item => item.Core.ItemId is not (2683006 or 2683028)) &&
                saved.Inventory.Items.Single(item => item.Core.ItemId == 101580138) is
                    { Uid: not 0, ExpireTime: 0, Avatar: not null },
                "两阶段各消费一次，保留真实装扮详情、永久期限与UID");
            committed = JsonSerializer.Serialize(saved.Inventory);
        }
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            That(JsonSerializer.Serialize(Saved().Inventory) == committed, "重登逐项恢复旧礼包及两阶段Fate选择的完整核心、详情、期限与UID");
        }
        await fixture.StopAsync();
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "旧礼包存档完整性");

        void OpenAndCheck(TcpPeer peer, short slot, int index)
        {
            Send(peer, slot); peer.Expect(1, 518, [1, (byte)slot, 0]);
            if (index > 0) peer.Expect(0, 105);
            byte[] main = peer.Expect(0, 14).Body;
            That(main[0] == 0 && main.Length == 3 + U16(main, 1) * 123, "旧礼包发布完整主背包差量");
            BoosterTcpTests.Entry(main, slot, -1, 0);
            if (index > 0)
            {
                byte[] pet = peer.Expect(0, 14).Body;
                That(pet[0] == 7 && U16(pet, 1) == 2 && pet.Length == 249, "艾露莎宠物和改名卡进入宠物栏");
            }
            peer.Barrier();
            var saved = Saved();
            That(saved.Inventory.Find(Bag(slot)) is null && saved.Inventory.Items.All(item => item.Uid != 0) &&
                saved.Inventory.Items.Select(item => item.Uid).Distinct().Count() == saved.Inventory.Items.Length,
                "消费一次源并保存所有真实唯一UID");
            foreach (var expected in fate)
                That(saved.Inventory.Items.Count(item => item.Core.ItemId == expected.Id) == 1, "Fate五称号各一件且不重复");
            if (index > 0)
                foreach (var expected in erza)
                    That(saved.Inventory.Items.Where(item => item.Core.ItemId == expected.Id).Sum(item => item.Core.Count) == expected.Count * index,
                        "艾露莎三版本按完整六项累计，改名卡是物品而非钱包");
            That(saved.Inventory.Items.Where(item => !boxes.Contains(item.Core.ItemId)).All(item => item.ExpireTime == 0) &&
                saved.Inventory.Items.Where(item => item.Core.ItemId == 2747524).All(item => item.Creature is { Level: 1, Satiety: 100, ExpireTime: 0 }),
                "永久奖励不变成有限期，宠物详情完整");
            string before = State(); Send(peer, slot); peer.Expect(1, 518, [0, 4, 0]); peer.Barrier();
            That(State() == before, "耗尽后重放不会再次发旧礼包奖励");
        }
        Character Saved()
        {
            using var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { });
            return repository.LoadCharacter(owner, 0);
        }
        string State() => JsonSerializer.Serialize(fixture.Query("SELECT revision,gold,revive_coins FROM characters")) +
            JsonSerializer.Serialize(fixture.Query("SELECT item_uid,item_core FROM character_inventory_items ORDER BY item_uid")) +
            JsonSerializer.Serialize(fixture.Query("SELECT * FROM character_inventory_slots ORDER BY list_type,slot_index")) +
            JsonSerializer.Serialize(fixture.Query("SELECT * FROM inventory_audit_log ORDER BY audit_id")) +
            JsonSerializer.Serialize(fixture.Query("SELECT * FROM sqlite_sequence ORDER BY name"));
    }

    static void FixedRewardRouting(TcpTestResources resources)
    {
        const int sourceId = 2683533;
        var items = resources.ItemResources;
        var template = items.Items.Get(sourceId);
        var firstReward = items.Boosters.Get(sourceId).PackageRewards[0].ItemId;
        var character = new Character(1, 0, "CeraResource", 0, resources.Towns.Room, resources.Towns.InitialReturn)
        {
            Job = 0, Level = 95,
            Inventory = new([new(1, Bag(65), InventoryRewardGrantService.Create(template, shopExpiration: true))])
        };
        string before = JsonSerializer.Serialize(character.Inventory);
        foreach (bool missingRegistration in new[] { true, false })
        {
            var equipment = new Dictionary<int, string>();
            if (!missingRegistration) equipment.Add(firstReward, "cera-package-regression/missing.equ");
            var catalog = new ItemCatalog(resources.Archive, equipment, new Dictionary<int, string>(), 1);
            catalog.PrefillTemplates([KeyValuePair.Create(sourceId, template)]);
            var service = new InventoryBoosterService(catalog, items.Boosters, items.GoldLimits, items.EpicPieces,
                contracts: items.Contracts, avatars: items.AvatarPackages);
            var result = service.OpenCeraPackage(character, new(65, []), out var receipt);
            That(!result.Accepted && result.Error == 19 && result.Plan is null && receipt is null &&
                result.RejectReason == "cera_package_reward_resource_invalid" &&
                JsonSerializer.Serialize(character.Inventory) == before,
                missingRegistration ? "固定装扮奖励缺注册时明确拒绝，不抛出断线或消耗源" :
                    "固定装扮奖励路径缺失时明确拒绝，不误判为普通奖励或消耗源");
        }
    }
}
