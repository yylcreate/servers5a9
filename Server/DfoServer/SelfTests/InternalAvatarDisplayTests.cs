using DfoServer.Development;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Persistence;
using DfoServer.Infrastructure;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class InternalAvatarDisplayTests
{
    public static Task RunAsync(string root, TcpTestResources input)
    {
        var resources = input.ItemResources;
        var items = resources.Items;
        var towns = input.Towns;
        var now = DateTimeOffset.UtcNow;
        var repository = new CharacterRepository(Path.Combine(root, "internal-avatar.db"));
        var owners = new AccountOwners();
        using var owner = owners.Acquire("internal-avatar", () => { });
        var created = repository.Create(owner, new("AvatarGuard", towns.Room, towns.InitialReturn)
        { Level = 95, Inventory = InventorySnapshot.Empty });
        var character = repository.LoadCharacter(owner, created.Slot) with
        { Inventory = InventorySnapshot.Empty with { AccountWallet = AccountWallet.Empty.Set(CurrencyKind.Cera, 1_000_000) } };
        var mail = new MailboxService(repository, items, resources.GoldLimits, resources.EpicPieces);
        var recipient = mail.FindRecipient("AvatarGuard")!;
        var normal = items.Get(2786005);
        var position = new InventorySlot(InventoryListType.Avatar, 0);
        var normalCore = InventoryRewardGrantService.Create(normal, utcNow: now);
        var normalItem = InventoryRewardGrantService.CreateItem(normal, position, normalCore);
        That(InventoryRewardGrantService.TryGrantBatch(character, [new(2786005, 1)], items,
            resources.GoldLimits, resources.EpicPieces, now).Accepted, "正常8bit皮肤仍可取得");
        foreach (int id in Enumerable.Range(497900001, 54).Concat([101590059, 413600002, 490011316]))
        {
            // 退役后PVF不再注册内部显示模板；用合成定义继续验证所有入口的编号门禁。
            var template = normal with { Id = id, Kind = ItemKind.Avatar, Name = "内部显示模板测试" };
            Reject<InvalidDataException>(() => InventoryRewardGrantService.Create(template, utcNow: now), "禁止直接创建 " + id);
            var forged = normalItem with { Core = normalCore with { ItemId = id } };
            Reject<InvalidDataException>(() => InventoryRewardGrantService.CreateItem(template, position, forged.Core), "禁止补实例 " + id);
            That(!InventoryRewardGrantService.TryGrantBatch(character, [new(2786005, 1), new(id, 1)], items,
                resources.GoldLimits, resources.EpicPieces, now, allowOverflowMail: true).Accepted,
                "混合奖励整笔拒绝，溢出邮件不能绕过 " + id);
            That(!InventoryRewardGrantService.TryGrantItems(character, [forged], items, resources.GoldLimits,
                resources.EpicPieces, now, allowOverflowMail: true).Accepted, "现成实例发放拒绝 " + id);
            Reject<InvalidDataException>(() => InventoryRewardGrantService.PlanPreMaterializedRewards(character,
                [normalItem, forged], items, now), "预冻结混合奖励拒绝 " + id);
            That(!InventoryRewardGrantService.TryGrantCore(character, forged.Core, template, resources.EpicPieces, now).Accepted,
                "已有核心入包拒绝 " + id);
            That(InventoryRewardGrantService.TryGrantDirectItems(character, [new(id, 1)], items, now) is
                { Accepted: false, Plan: null },
                "直接实物奖励拒绝 " + id);
            That(InventoryRewardGrantService.TryGrantDirectItems(character, [new(2786005, 1), new(id, 1)], items, now,
                allowOverflowMail: true) is { Accepted: false, Plan: null },
                "内部定义退役后混合直接奖励仍整笔拒绝且无溢出计划 " + id);
            That(MailboxService.TransferError(forged, template, true, now.ToUnixTimeSeconds()) == MailboxError.InvalidAttachment,
                "玩家邮件即使同账号也拒绝 " + id);
            That(!mail.Deliver(new("internal-" + id, recipient, "Test", "Test", 0, [normalItem, forged], now.ToUnixTimeSeconds())).Accepted,
                "系统混合附件投递整笔拒绝 " + id);
            string gm = DevelopmentGm.Answer("item AvatarGuard " + id + " 1", owner.Account, repository, owners,
                _ => null, mailbox: mail, items: items);
            That(gm.StartsWith("ERR ", StringComparison.Ordinal) && gm.Contains(
                ItemTemplate.IsInternalAvatarDisplayTemplateId(id) ? "内部显示模板" : "退役物品", StringComparison.Ordinal),
                "实际GM命令拒绝手填编号 " + id);
            foreach (string section in new[] { "avatar", "item" })
            {
                string row = section == "avatar" ? $"799001 {id} 1 0 0 -1" : $"799001 {id} 1 0 0 100 `1个` 1 0";
                var shop = CashShopCatalog.Parse($"[{section}]\n{row}\n[/{section}]");
                var service = new InventoryCashShopService(items, shop, resources.GoldLimits, resources.EpicPieces, resources.Cargo,
                    contracts: resources.Contracts, avatars: resources.AvatarPackages);
                That(service.Buy(character, new(0, [new(799001, 0, section == "avatar" ? (byte)1 : (byte)0)]), out _) is
                    { Accepted: false, Plan: null }, "人为加入商城仍拒绝且无扣费计划 " + section + id);
            }
            foreach (var kind in new[] { ItemKind.Avatar, ItemKind.Material, ItemKind.Consumable })
                Reject<InvalidDataException>(() => InventoryRewardGrantService.Create(template with { Kind = kind, Name = "renamed" }),
                    "改名改类型不能开放编号 " + id);
        }
        That(mail.Inspect(owner, recipient.Id, now).Entries.IsEmpty && repository.LoadCharacter(owner, created.Slot).Inventory.Items.IsEmpty,
            "GM和邮件拒绝后持久库存与邮箱均为空");
        foreach (int id in new[] { 497900000, 497900055 })
            That(InventoryRewardGrantService.Create(normal with { Id = id }, utcNow: now).ItemId == id, "闭区间外无额外禁令");
        var pages = ActivityCalendarPages.Create([312, 64, 10005, 312]);
        That(pages.Select(page => page.EventId).Order().SequenceEqual(new ushort[] { 64, 10005 }),
            "312重复输入也不投影日历入口，黄金卡与星河裂缝保留");
        VerifyPurchases(character, resources, now);
        VerifyRetiredBoxes(character, resources, now);
        return Task.CompletedTask;
    }

    static void VerifyRetiredBoxes(Character character, ItemResources resources, DateTimeOffset now)
    {
        var booster = new InventoryBoosterService(resources.Items, resources.Boosters, resources.GoldLimits,
            resources.EpicPieces, avatars: resources.AvatarPackages);
        var avatar = new InventoryAvatarPackageService(resources.Items, resources.AvatarPackages,
            resources.GoldLimits, resources.EpicPieces);
        foreach (int id in new[] { 10157827, 10161162, 10305352, 10305357, 10307616, 10307621, 490005511, 490008047, 490011316 })
        {
            var template = resources.Items.Get(id);
            That(template.Id == id, "退役旧盒定义仍可读取，存量不会变成未知物品 " + id);
            // 手工构造既有存量，不借已禁止的新发放制造测试输入。
            var source = new InventoryItem(1001, new(InventoryListType.Main, 0), new(id, template.Kind, 3));
            var actor = character with { Inventory = character.Inventory with { Items = [source], Gold = 12345 } };
            var neutral = template with { Kind = source.Core.Kind, MinimumLevel = 0, MaximumLevel = 95,
                UseForbidden = false, RequiredSkill = 0 };
            That(neutral.AllowsActivation(actor.Level, actor.Job) &&
                !InventoryAvatarPackageService.SourceEligible(actor, source, neutral),
                "不依赖坏奖励、过期、职业或技能拦截，旧盒本身在消费前拒绝 " + id);
            var before = actor.Inventory;
            That(booster.Open(actor, new(0, 1), out var opened, now) is { Accepted: false, Plan: null } && opened is null,
                "实际普通礼包入口拒绝且无扣除计划或奖励回执 " + id);
            That(booster.OpenCeraPackage(actor, new(0, []), out opened, now) is { Accepted: false, Plan: null } && opened is null,
                "实际商城礼包入口不能绕过旧盒禁用 " + id);
            That(avatar.Open(actor, new(0, 1, 0, 0, [], []), out opened, now) is { Accepted: false, Plan: null } && opened is null,
                "实际装扮礼包入口不能绕过旧盒禁用 " + id);
            That(ReferenceEquals(before, actor.Inventory) && actor.Inventory.Items.Single() == source &&
                source.Core.Count == 3 && actor.Inventory.Gold == 12345 && actor.Inventory.DailyBoosterUses.IsEmpty,
                "旧盒拒绝保留完整实例数量、余额与次数 " + id);
        }
        // 此父盒仍有两个正常产出，不能因一个子盒退役而扩大禁用范围。
        That(!ItemTemplate.IsGrantForbiddenId(490005505) && !RetiredResourceItems.ForbidsBoxUse(490005505),
            "保留含正常509和510奖励的混合父盒505");
    }

    static void VerifyPurchases(Character character, ItemResources resources, DateTimeOffset now)
    {
        var service = new InventoryCashShopService(resources.Items, resources.CashShop, resources.GoldLimits,
            resources.EpicPieces, resources.Cargo, contracts: resources.Contracts, avatars: resources.AvatarPackages);
        foreach (int id in new[] { 303580022, 401580231, 402580207, 761002095, 2786005, 2786007, 42206 })
        {
            var template = resources.Items.Get(id);
            var definition = resources.AvatarPackages.GetAvatar(id);
            var product = resources.CashShop.Products.Values.First(row => row.ItemId == id && row.Section == "avatar" &&
                row.AvatarType < definition.Types.Length && definition.Types[row.AvatarType].Days == 0 && row.AvatarType > 0);
            var type = definition.Types[product.AvatarType];
            byte job = (byte)Enumerable.Range(0, 16).First(value => (template.Jobs & (1 << value)) != 0);
            byte ability = checked((byte)definition.Abilities.Min());
            var actor = character with { Job = job };
            var purchase = service.Buy(actor, new(0, [new(product.CommodityId, ability, checked((byte)product.AvatarType))]), out _, now);
            That(purchase.Accepted && purchase.Plan!.After.Items.Single() is { ExpireTime: 0 } reward && reward.Core.ItemId == id &&
                reward.Core.Durability == ability && purchase.Plan.After.AccountWallet.Get(CurrencyKind.Cera) == 1_000_000 - type.Cera,
                "最终候选永久购买按真实期限属性和价格发放 " + id);
            That(service.Buy(actor, new(0, [new(product.CommodityId, byte.MaxValue, checked((byte)product.AvatarType))]), out _, now)
                is { Accepted: false, Plan: null }, "未知属性不扣费不发物 " + id);
        }
    }
}
