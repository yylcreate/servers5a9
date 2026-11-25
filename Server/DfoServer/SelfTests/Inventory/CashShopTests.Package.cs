using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network.Parsers.Inventory;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing.Inventory;

internal static partial class CashShopTests
{
    // 两种真实购买帧分别覆盖只有属性、属性加分组选物，避免仅验证背包里的518开包。
    const string AvatarPackageFrame = "0000010000FF00D20F0000087FF428000100F528000187F528000100F628000188F62800020BF72800018AF72800010DF828000000000000000000";
    const string TigerPackageFrame = "0000010000FFFF4D1400000962F4280000E4F428000066F5280000E4F52800006AF6280001ECF62800006EF7280000F0F72800005CF828000002CEEA280000000100CEEA280001000100000000000000";
    internal const string FatePackageFrame = "0000010000FF002714000000017EF0280000000000000000000000";

    static void PackagePurchaseCore()
    {
        var fate = CashShopRequests.Buy(Convert.FromHexString(FatePackageFrame)).Items.Single();
        That(fate is { CommodityId: 5159, FirstOptionCount: 0, SecondOptionCount: 1 } &&
            fate.PackageChoices.SequenceEqual([new CashShopPackageChoice(2683006, 0, 0)]),
            "现场Fate购买帧保留唯一分组选物，无需额外时装属性");
        foreach (string type in new[] { "cera package", "usable cera package" })
        {
            string header = $"[stackable type]\n`[{type}]` 0\n";
            const string selection = "[package data selection]\n2683028 1\n[/package data selection]";
            var onlySelection = BoosterCatalog.Parse(header + selection);
            That(onlySelection.Available && onlySelection.PackageRewards.IsEmpty &&
                onlySelection.PackageSelections is [{ Rewards: [{ ItemId: 2683028, Count: 1 }] }],
                "两种商城礼包均允许仅选择奖励 " + type);
            foreach (string invalid in new[] { "", "[package data]\n[/package data]", "[package data]\n1106 1",
                "[/package data]", "[package data]\n1106 1\n[/package data]\n[package data]\n1112 1\n[/package data]",
                "[package data selection]\n[/package data selection]", "[package data selection]\n2683028 0\n[/package data selection]",
                "[package data selection]\n2683028 1", "[/package data selection]" })
                That(!BoosterCatalog.Parse(header + invalid).Available, "空礼包、重复固定段和畸形选择继续拒绝 " + type);
            That(!BoosterCatalog.Parse(header + selection + "\n[package data]\n1106 1").Available &&
                !BoosterCatalog.Parse(header + selection + "\n[/package data]").Available,
                "合法选择段不能掩盖固定段未闭合或孤立闭合标签");
        }
        var plain = Convert.FromHexString(AvatarPackageFrame);
        var tiger = Convert.FromHexString(TigerPackageFrame);
        var first = CashShopRequests.Buy(plain).Items.Single();
        var second = CashShopRequests.Buy(tiger).Items.Single();
        That(plain.Length == 59 && first is { CommodityId: 4050, FirstOptionCount: 8, SecondOptionCount: 0 } &&
            first.AvatarChoices[0] == new CeraPackageChoice(2684031, 1) && first.AvatarChoices[^1].ItemId == 2684941,
            "真实59B购买读取八件时装属性，不再按19B固定长度拒绝");
        That(tiger.Length == 80 && second is { CommodityId: 5197, FirstOptionCount: 9, SecondOptionCount: 2 } &&
            second.PackageChoices.SequenceEqual([new CashShopPackageChoice(2681550, 0, 1), new(2681550, 1, 1)]) &&
            second.RelatedItemId == 0 && second.RelatedSlot == 0,
            "真实80B购买保留源礼包、两组索引和组内选择，不把尾段误读为关联券");
        var cart = new byte[] { 2, 0, 2, 0 }.Concat(plain[4..]).Concat(tiger[4..]).ToArray();
        var parsed = CashShopRequests.Buy(cart);
        That(parsed.CurrencyMode == 2 && parsed.Items.Count == 2 && parsed.Items[0].AvatarChoices.Count == 8 &&
            parsed.Items[1].CommodityId == 5197 && parsed.Items[1].PackageChoices.Count == 2,
            "多件变长购物车逐行推进游标，第二商品不落进第一件属性段");
        foreach (var frame in new[] { plain, tiger, cart })
        {
            for (int length = 0; length < frame.Length; length++)
            {
                var truncated = frame[..length];
                Reject<InvalidDataException>(() => CashShopRequests.Buy(truncated), "选择购买的每种截断均拒绝");
            }
            Reject<InvalidDataException>(() => CashShopRequests.Buy([.. frame, 0]), "变长购买同样拒绝尾垃圾");
        }
        var duplicateAvatar = (byte[])plain.Clone();
        plain.AsSpan(12, 4).CopyTo(duplicateAvatar.AsSpan(17));
        Reject<InvalidDataException>(() => CashShopRequests.Buy(duplicateAvatar), "重复时装编号不覆盖前一属性");
        var duplicateGroup = (byte[])tiger.Clone();
        duplicateGroup[70] = 0;
        Reject<InvalidDataException>(() => CashShopRequests.Buy(duplicateGroup), "同源同组重复选择拒绝");
    }

    static void VerifyPackagePurchases(TownCatalog towns, ItemResources resources)
    {
        var now = DateTimeOffset.UtcNow;
        var character = new Character(1, 0, "PackageShop", 0, towns.Room, towns.InitialReturn)
        {
            Job = 0, Level = 95,
            Inventory = InventorySnapshot.Empty with { AccountWallet = AccountWallet.Empty.Set(CurrencyKind.Cera, 100_000) }
        };
        var service = new InventoryCashShopService(resources.Items, resources.CashShop, resources.GoldLimits,
            resources.EpicPieces, resources.Cargo, contracts: resources.Contracts, avatars: resources.AvatarPackages,
            packages: resources.Boosters) { IgnoreAbsoluteExpiration = true };
        VerifySelectionOnlyPackage(character, service, resources, now);
        foreach (string frame in new[] { AvatarPackageFrame, TigerPackageFrame })
        {
            var request = CashShopRequests.Buy(Convert.FromHexString(frame));
            var selected = request.Items.Single();
            var product = resources.CashShop.Product(selected.CommodityId)!;
            var definition = resources.Boosters.Get(product.ItemId);
            var result = service.Buy(character, request, out var receipt, now);
            That(result.Accepted && receipt?.Products.Single().CommodityId == product.CommodityId,
                "实际目录的多装扮礼包购买成功 " + product.CommodityId + ": " + result.RejectReason);
            var after = result.Plan!.After;
            var delivered = after.Items.Concat(result.Plan.OverflowItems).ToArray();
            That(after.AccountWallet.Get(CurrencyKind.Cera) == 100_000 - product.CeraPrice &&
                delivered.All(item => item.Core.ItemId != product.ItemId), "只扣一次整包价格，不再同时发可重复开的源礼包");
            foreach (var choice in selected.AvatarChoices)
                That(delivered.Count(item => item.Core.ItemId == choice.ItemId && item.Avatar is not null &&
                    item.Core.Durability == choice.Option) == definition.PackageRewards.Where(row => row.ItemId == choice.ItemId).Sum(row => row.Count) * product.Count,
                    "每件时装完整保留所选属性与独立详情 " + choice.ItemId);
            foreach (var choice in selected.PackageChoices)
            {
                var reward = definition.PackageSelections[choice.GroupIndex].Rewards[choice.SelectionIndex];
                That(delivered.Where(item => item.Core.ItemId == reward.ItemId).Sum(item => item.Core.Count) == reward.Count * product.Count,
                    "选物按资源组内索引足量发放 " + reward.ItemId);
            }
            foreach (var reward in definition.PackageRewards)
            {
                if (CurrencyWallet.RewardKind(reward.ItemId) is { } kind)
                    That(CurrencyWallet.Get(after, kind) == CurrencyWallet.Get(character.Inventory, kind) + reward.Count * product.Count,
                        "包内钱包奖励与扣费同计划 " + reward.ItemId);
                else if (resources.Contracts.TryAcquisitionContract(reward.ItemId, out var contract))
                    That(after.AccountWallet.ContractExpiry(contract.Type) == now.ToUnixTimeSeconds() + contract.DurationSeconds * reward.Count * product.Count,
                        "包内契约按实际类型和期限立即到账 " + reward.ItemId);
                else if (resources.Items.Get(reward.ItemId).Kind != ItemKind.Avatar)
                    That(delivered.Where(item => item.Core.ItemId == reward.ItemId).Sum(item => item.Core.Count) == reward.Count * product.Count,
                        "固定非装扮奖励不漏发 " + reward.ItemId);
            }
            var choices = selected.AvatarChoices.ToArray();
            choices[0] = choices[0] with { Option = byte.MaxValue };
            var badRows = new List<CashShopPurchaseItem>
            {
                selected with { AvatarChoices = choices },
                selected with { AvatarChoices = selected.AvatarChoices.Skip(1).ToArray(), FirstOptionCount = (byte)(selected.FirstOptionCount - 1) }
            };
            if (selected.PackageChoices.Count != 0)
            {
                var original = selected.PackageChoices.ToArray();
                foreach (var invalid in new[] { original[0] with { PackageItemId = product.ItemId + 1 },
                    original[0] with { GroupIndex = ushort.MaxValue }, original[0] with { SelectionIndex = ushort.MaxValue } })
                    badRows.Add(selected with { PackageChoices = new[] { invalid }.Concat(original.Skip(1)).ToArray() });
            }
            foreach (var invalid in badRows)
                That(service.Buy(character, request with { Items = [selected, invalid] }, out var rejected, now) is
                    { Accepted: false, Plan: null } && rejected is null && character.Inventory.AccountWallet.Get(CurrencyKind.Cera) == 100_000 && character.Inventory.Items.IsEmpty,
                    "混车后项非法属性、缺项或选物越界整单拒绝，不扣前项费用或部分发奖");

            var template = resources.Items.Get(selected.AvatarChoices[0].ItemId);
            var full = Enumerable.Range(0, ItemSlotBoundService.AvatarCapacity).Select(slot =>
                InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Avatar, (short)slot),
                    InventoryRewardGrantService.Create(template, utcNow: now) with { Value = 1000 + slot }) with { Uid = 1000 + slot }).ToImmutableArray();
            var overflow = service.Buy(character with { Inventory = character.Inventory with { Items = full } }, request, out _, now);
            That(overflow.Accepted && overflow.Plan!.OverflowItems.Count(item => item.Avatar is not null) == selected.AvatarChoices.Count &&
                selected.AvatarChoices.All(choice => overflow.Plan.OverflowItems.Any(item => item.Core.ItemId == choice.ItemId && item.Core.Durability == choice.Option)),
                "整套时装满页时完整进入溢出邮件计划，保留各自属性");
        }
        var sourceRow = CashShopRequests.Buy(Convert.FromHexString(AvatarPackageFrame)).Items.Single();
        foreach (string section in new[] { "package", "regular package", "community package" })
        {
            var shop = CashShopCatalog.Parse($"[{section}]\n700501 2682173 2 0 13 0 0 0 0 0 0\n[/{section}]");
            var other = new InventoryCashShopService(resources.Items, shop, resources.GoldLimits, resources.EpicPieces,
                resources.Cargo, contracts: resources.Contracts, avatars: resources.AvatarPackages, packages: resources.Boosters)
                { IgnoreAbsoluteExpiration = true };
            var multiple = new CashShopPurchaseRequest(0, [sourceRow with { CommodityId = 700501 }]);
            var result = other.Buy(character, multiple, out _, now);
            That(result.Accepted && result.Plan!.After.Items.Count(item => item.Avatar is not null) == 16 &&
                result.Plan.After.AccountWallet.Get(CurrencyKind.Cera) == 99_987 && result.Plan.After.ReviveCoins == 40,
                "三类礼包共用展开路径，商品数量倍率作用于全套奖励而非费用 " + section);
        }
        var source = resources.Items.Get(2682173);
        try
        {
            service.IgnoreAbsoluteExpiration = false;
            resources.Items.PrefillTemplates([KeyValuePair.Create(source.Id, source with { Expiration = new(AbsoluteTime: now.AddSeconds(-1).ToUnixTimeSeconds()) })]);
            var request = new CashShopPurchaseRequest(0, [sourceRow]);
            That(service.Buy(character, request, out _, now) is { Accepted: false, Plan: null, RejectReason: "cash_shop_package_expired" },
                "当场展开不能绕过源礼包模板截止");
            long expires = now.AddSeconds(1).ToUnixTimeSeconds();
            resources.Items.PrefillTemplates([KeyValuePair.Create(source.Id, source with { Expiration = new(AbsoluteTime: expires) })]);
            var finite = service.Buy(character, request, out _, now);
            That(finite.Accepted && finite.Plan!.CharacterPrecondition!.Matches(character, now.ToUnixTimeSeconds()) &&
                !finite.Plan.CharacterPrecondition.Matches(character, expires), "源礼包截止仍参与整笔购买提交前复验");
        }
        finally { resources.Items.PrefillTemplates([KeyValuePair.Create(source.Id, source)]); }
    }

    static void VerifySelectionOnlyPackage(Character character, InventoryCashShopService service, ItemResources resources,
        DateTimeOffset now)
    {
        var request = CashShopRequests.Buy(Convert.FromHexString(FatePackageFrame));
        var selected = request.Items.Single();
        var product = resources.CashShop.Product(5159)!;
        That(product is { ItemId: 2683006, Count: 1, CeraPrice: 30_000 } &&
            resources.Boosters.Get(product.ItemId) is { Available: true, PackageRewards.IsEmpty: true },
            "Fate真实商品保留30000价格及纯选择奖励定义");
        var bought = service.Buy(character, request, out var receipt, now);
        That(bought.Accepted && receipt?.Products.Single().CommodityId == 5159 &&
            bought.Plan!.After.AccountWallet.Get(CurrencyKind.Cera) == 70_000 &&
            bought.Plan.After.Items is [{ Core.ItemId: 2683028, Core.Count: 1 }] && bought.Plan.OverflowItems.Length == 0,
            "Fate购买只扣一次并交付所选子礼盒，保留其后续职业装扮选择: " + bought.RejectReason);
        var original = selected.PackageChoices.Single();
        foreach (var choices in new CashShopPackageChoice[][] { [], [original, original],
            [original with { PackageItemId = 2683028 }], [original with { GroupIndex = 1 }],
            [original with { SelectionIndex = 1 }] })
            That(service.Buy(character, request with { Items = [selected, selected with { PackageChoices = choices,
                SecondOptionCount = (byte)Math.Max(1, choices.Length) }] }, out var rejected, now)
                is { Accepted: false, Plan: null } && rejected is null && character.Inventory.Items.IsEmpty &&
                character.Inventory.AccountWallet.Get(CurrencyKind.Cera) == 100_000,
                "纯选择礼包混车非法后项整单拒绝且不扣款、不发前项奖励");

        var source = InventoryRewardGrantService.CreateItem(resources.Items.Get(product.ItemId),
            new(InventoryListType.Main, 65), InventoryRewardGrantService.Create(resources.Items.Get(product.ItemId), utcNow: now));
        var role = character with { Inventory = character.Inventory with { Items = [source] } };
        var opener = new InventoryBoosterService(resources.Items, resources.Boosters, resources.GoldLimits, resources.EpicPieces,
            contracts: resources.Contracts, avatars: resources.AvatarPackages);
        var opened = opener.OpenCeraPackage(role, new(65, [new(2683028, 0)]), out var openedReceipt, now);
        That(opened.Accepted, "纯选择518开包必须接受: " + opened.Error + ":" + opened.RejectReason);
        That(opened.Accepted && openedReceipt!.Rewards is [{ ItemId: 2683028, Count: 1 }] &&
            opened.Plan!.After.Items is [{ Core.ItemId: 2683028, Core.Count: 1 }] && role.Inventory.Items.Single() == source,
            "背包同类纯选择礼包按518原子消费源并交付子礼盒: " +
                string.Join(",", opened.Plan!.After.Items.Select(item => item.Core.ItemId + "x" + item.Core.Count)));
        var implicitOpened = opener.OpenCeraPackage(role, new(65, []), out var implicitReceipt, now);
        That(resources.Boosters.Get(product.ItemId).PackageSelections is [{ Rewards.Length: 1 }] &&
            implicitOpened.Accepted && implicitReceipt!.Rewards is [{ ItemId: 2683028, Count: 1 }] &&
            implicitOpened.Plan!.After.Items is [{ Core.ItemId: 2683028, Core.Count: 1 }] &&
            implicitOpened.Plan.OverflowItems.IsEmpty &&
            implicitOpened.Plan.After.AccountWallet == role.Inventory.AccountWallet &&
            role.Inventory.Items.Single() == source,
            "单候选外盒沿原生空选择请求只交付唯一子盒，不代选子盒职业或属性");
        That(!opener.OpenCeraPackage(role, new(65, [new(1106, 0)]), out _, now).Accepted &&
            !opener.OpenCeraPackage(role, new(65, [new(2683028, 0), new(1106, 0)]), out _, now).Accepted &&
            !opener.Open(role, new(65, 1), out _, now).Accepted,
            "纯选择礼包错选、额外奖励和普通开箱入口均不能消耗源");
    }
}
