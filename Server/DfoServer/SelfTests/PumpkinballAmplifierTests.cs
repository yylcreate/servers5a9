using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class PumpkinballAmplifierTests
{
    internal const int EquipmentId = 100070613;
    internal static Location Machine(TcpTestResources resources)
    {
        var area = resources.Towns.Areas.Values.First(area => PumpkinballAmplifierPolicy.HasMachine(area.Map(new HashSet<int>())));
        var npc = area.Default.Npcs.Single(npc => npc.Id == PumpkinballAmplifierPolicy.NpcId);
        return new(area.Town, area.Area, checked((ushort)npc.X), checked((ushort)npc.Y));
    }

    public static void RunResources(TcpTestResources resources)
    {
        int before = Count;
        var r = resources.ItemResources;
        var rules = r.AmplifyUpgrades.NewAmplifyRules;
        That(rules.NewAmplify && rules.MinimumItemLevel == 95 && rules.MaximumItemLevel == 95 &&
            rules.MaximumLevels[4] == 31 && rules.EquipmentSlots.SetEquals(new byte[] { 14,15,16,17,18,19,20,21,22,23,25 }) &&
            rules.Steps[30] is { MaterialId: 490013732, MaterialCount: 31 },
            "专用表读取95史诗防具首饰特殊装备及+31上限，独立材料覆盖+30档");
        That(PumpkinballAmplifierPolicy.HasMachine(resources.Towns.Areas[(Machine(resources).Town, Machine(resources).Area)].Default) &&
            !PumpkinballAmplifierPolicy.HasMachine(null), "机器使用真实黑市地图NPC，不以普通南瓜球替代");
        var rng = new AmplifyUpgradeTests.FixedRandom(99999);
        var service = new InventoryAmplifyUpgradeService(r.Items, r.AmplifyUpgrades, r.Enhancements, r.Disjoint, r.GoldLimits, r.EpicPieces, rng);
        var target = new InventoryItem(1, new(InventoryListType.Main, 19),
            InventoryRewardGrantService.Create(r.Items.Get(EquipmentId)) with { Attr = 0xFE, AmplifyType = 3, AmplifyValue = 6,
                EnchantCardId = 3175, Rune = 8, Random0 = new(1,2,3), ExpireTime = 0 });
        var material = new InventoryItem(2, new(InventoryListType.Main, 121),
            InventoryRewardGrantService.Create(r.Items.Get(490013732), 99) with { ExpireTime = 0 });
        var protection = new InventoryItem(3, new(InventoryListType.Main, 122),
            InventoryRewardGrantService.Create(r.Items.Get(10007370), 2) with { ExpireTime = 0 });
        Character role = new(1, 10000, "PumpkinRule", 0, Machine(resources), null)
        { Level = 95, Inventory = new([target, material, protection], Gold: 100_000_000) };
        var request = new EnhancementRequest(EnhancementMode.Amplify, target.Position, EquipmentId, 121, -1, ReadOnlyMemory<byte>.Empty, -1, -1);
        var required = new InventoryEventPrecondition(new(2522), TimeProvider.System);
        var result = service.Plan(role, request, out var receipt, requiredEvent: required);
        That(result.Accepted && receipt is { OldLevel: 30, NewLevel: 31, MaterialRemaining: 68 } &&
            result.Plan!.After.Find(target.Position) == target with { Core = target.Core with { Attr = 0xFF } } &&
            result.Plan.After.Gold == role.Inventory.Gold - rules.Gold(r.Items.Get(EquipmentId), 30) &&
            result.Plan.RequiredEvent == required && result.Plan.EquipmentEnhancement is null,
            "+30可升+31，保留完整UID及核心，扣31个专用材料与实际费用，冻结活动版本：" +
            $"accepted={result.Accepted}, error={result.Error}, receipt={receipt}, after={result.Plan?.After.Find(target.Position)}, gold={result.Plan?.After.Gold}");
        int calls = rng.Calls;
        foreach (var invalid in new InventoryEventPrecondition?[] { null, new(new(64), TimeProvider.System),
            new(new(2522, OverrideActive: false), TimeProvider.System) })
            That(!service.Plan(role, request, out _, requiredEvent: invalid).Accepted && rng.Calls == calls,
                "缺活动、错误活动与关闭均在随机前拒绝");
        var capped = role with { Inventory = role.Inventory with { Items = [target with { Core = target.Core with { Attr = 0xFF } }, material, protection] } };
        That(service.Plan(capped, request, out _, requiredEvent: required) is { Accepted: false, Error: 13 } && rng.Calls == calls,
            "+31再次请求返回原生上限错误，不扣款、不抽随机");
        var low = role with { Inventory = role.Inventory with { Items = [target with { Core = target.Core with { Attr = 0xE4 } }, material, protection] } };
        rng.Value = 0;
        result = service.Plan(low, request, out receipt, guildSuccessPercent: 100, requiredEvent: required);
        That(result.Accepted && receipt is { OutcomeCode: 2, NewLevel: 3, TerminalSlot: -1 } &&
            result.Plan!.After.Find(protection.Position) == protection,
            "专用低级失败沿原new amplify降级规则，不误用普通保级或公会加成");

        var shop = new InventoryShopService(r.Items, r.Shops, r.GoldLimits, r.EpicPieces);
        That(r.Shops.Shops[400000099].Items.SetEquals(new[] { 490013730,490013731,490013733,490014155,490014156,490014157,490013820 }),
            "旧新版碎片保留各自商品，不混用同名材料或删除原活动商品");
        foreach (var (product, fragment, cost) in new[] { (490013733,490013717,20), (490014157,490014159,20) })
        {
            var buyer = role with { Inventory = new([material with { Core = InventoryRewardGrantService.Create(r.Items.Get(fragment), 100) }]) };
            var buy = new BuyItemRequest(product, 1, 400000099, 400001108);
            var bought = shop.Buy(buyer, buy, out _, requiredEvent: required);
            That(bought.Accepted && bought.Plan!.After.Items.Where(item => item.Core.ItemId == fragment).Sum(item => item.Core.Count) == 100 - cost &&
                bought.Plan.After.Items.Any(item => item.Core.ItemId == product && item.Core.Count == 1) &&
                !shop.Buy(buyer, buy, out _).Accepted,
                "两版材料礼盒分别扣各自20碎片，购买必须携带2522资格：" + product);
        }
        var books = new InventoryAmplificationService(r.Items, r.Amplifications, r.Enhancements);
        foreach (var (id, operation) in new[] { (490013730,AmplificationOperation.Invest), (490014155,AmplificationOperation.Invest),
            (490013731,AmplificationOperation.Twist), (490014156,AmplificationOperation.Twist) })
        {
            var definition = r.Amplifications.Get(operation, id)!;
            That(definition is { MinimumItemLevel: 95, MaximumItemLevel: 95, Option: 5 } &&
                definition.ExcludedRarities.SetEquals(new[] { 0,1,2,3,5,6 }) && definition.EquipmentSlots!.SetEquals(rules.EquipmentSlots),
                "两版奇怪的增幅书与扭转书保留95级史诗和完整部位限制：" + id);
            var gear = target with { Core = target.Core with { Attr = 0xE0,
                AmplifyType = operation == AmplificationOperation.Invest ? (byte)0 : (byte)3,
                AmplifyValue = operation == AmplificationOperation.Invest ? (ushort)0 : (ushort)6 } };
            short bookSlot = ItemSlotBoundService.Range(r.Items.Get(id).Kind, role.Inventory).Start;
            var book = protection with { Position = new(InventoryListType.Main, bookSlot),
                Core = InventoryRewardGrantService.Create(r.Items.Get(id), 1) with { ExpireTime = 0 } };
            var reader = role with { Inventory = new([gear, book]) };
            var use = new AmplificationRequest(operation, 19, EquipmentId, bookSlot, id, 4);
            var used = books.Plan(reader, use, out var bookReceipt);
            That(used.Accepted && bookReceipt is { Type: 4 } && used.Plan!.After.Find(book.Position) is null,
                "真实书可赋予或扭转异次元属性并消费一件源：" + id);
            foreach (var template in new[] { r.Items.Get(EquipmentId) with { Rarity = 6 }, r.Items.Get(EquipmentId) with { EquipmentSlot = 12 } })
                That(!InventoryAmplificationService.Plan(reader, use, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), definition,
                    r.Amplifications.Rules, r.Items.Get(id), template, true, false, false, _ => 0, out _).Accepted,
                    "书不能绕过禁用稀有度或部位：" + id);
        }
        Console.WriteLine($"PASS {Count - before} 南瓜球专用增幅、+31边界及双版碎片资源断言");
    }

    internal static void VerifyCommit(TcpTestResources resources, string database, AccountOwners.Lease owner, Character role)
    {
        var r = resources.ItemResources;
        var repository = new CharacterRepository(database);
        var events = new ServerEventService(new ServerEventRepository(database));
        var service = new InventoryAmplifyUpgradeService(r.Items, r.AmplifyUpgrades, r.Enhancements, r.Disjoint, r.GoldLimits, r.EpicPieces,
            new AmplifyUpgradeTests.FixedRandom(99999));
        var request = new EnhancementRequest(EnhancementMode.Amplify, new(InventoryListType.Main, 19), EquipmentId, 121, -1, ReadOnlyMemory<byte>.Empty, -1, -1);
        var planned = service.Plan(role, request, out _, requiredEvent: new(events.Read(2522).Schedule, TimeProvider.System));
        That(planned.Accepted, "真实存档角色可规划机器增幅");
        string before = JsonSerializer.Serialize(repository.List(owner));
        events.Override(2522, false);
        Reject<InventoryEventRejectedException>(() => repository.CommitInventory(owner, role, planned.Plan!), "规划后关闭活动，SQL事务拒绝旧活动版本");
        That(JsonSerializer.Serialize(repository.List(owner)) == before, "活动版本冲突不改变资产或revision");
        events.Override(2522, true);
        var session = new GameSession(repository, resources.Towns, owner);
        session.Select(role.Slot, resumeTown: true); session.MarkReady();
        That(!session.PlanAndCommitShopBuy(400000099, character => planned).Accepted,
            "普通购买入口不能绕过专用活动和机器地图门禁");
        var away = repository.Save(owner, session.Selected!, resources.Towns.Room, role.Return);
        session = new GameSession(repository, resources.Towns, owner);
        session.Select(away.Slot, resumeTown: true); session.MarkReady();
        That(!session.PlanAndCommitPumpkinballInventory(events, (character, required) =>
            service.Plan(character, request, out _, requiredEvent: required), 23).Accepted,
            "离开黑市机器地图，即使2522开启也不能远程增幅");
        repository.Save(owner, session.Selected!, role.Position, role.Return);
    }
}
