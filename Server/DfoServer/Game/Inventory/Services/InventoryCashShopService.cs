using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Game.Settings;

namespace DfoServer.Game.Inventory.Services;

// 商品、扣点券及资源明确声明的契约或实物奖励在同一个库存计划提交。
internal sealed partial class InventoryCashShopService(ItemCatalog catalog, CashShopCatalog shop, GoldLimitCatalog goldLimits, EpicPieceCatalog pieces, CargoCatalog cargo,
    GameDebugSettings? debugSettings = null, PremiumContractCatalog? contracts = null, AvatarPackageCatalog? avatars = null, DevilContractService? devil = null,
    DfoServer.GameWorld.Guilds.GuildHongbaoCatalog? hongbao = null,
    ServerItemUsageCatalog? serverItems = null, DfoServer.Game.Events.ServerEventService? events = null, TimeProvider? clock = null,
    IReadOnlySet<int>? marriedOnlyCommodities = null, PrivilegeServiceCatalog? privileges = null,
    CashShopProduct? deluxeOffer = null, BoosterCatalog? packages = null)
{
    internal CashShopProduct? BattlePassDeluxeOffer { get; } = deluxeOffer;
    readonly GameDebugSettings debug = debugSettings ?? new();
    readonly TimeProvider time = clock ?? TimeProvider.System;
    public MileageShopCatalog Mileage => shop.Mileage;
    // 仅当前服务实例的调试开关；每次购买冻结一次状态，不改变其它发奖入口。
    public bool IgnoreAbsoluteExpiration
    {
        get => debug.IgnoreCashShopAbsoluteExpiration;
        set => debug.IgnoreCashShopAbsoluteExpiration = value;
    }
    public bool IgnoreUsablePeriod
    {
        get => debug.IgnoreCashShopUsablePeriod;
        set => debug.IgnoreCashShopUsablePeriod = value;
    }

    public InventoryResult Buy(Character character, CashShopPurchaseRequest request, out CashShopPurchaseReceipt? receipt,
        DateTimeOffset? utcNow = null) => BuyCore(character, request, out receipt, utcNow, battlePassCertificate: false);

    InventoryResult BuyCore(Character character, CashShopPurchaseRequest request, out CashShopPurchaseReceipt? receipt,
        DateTimeOffset? utcNow, bool battlePassCertificate, bool battlePassDeluxe = false)
    {
        receipt = null;
        bool shopExpiration = IgnoreAbsoluteExpiration;
        bool ignoreUsablePeriod = IgnoreUsablePeriod;
        var now = utcNow ?? time.GetUtcNow();
        // 原生普通、积分及购物车来源为0、1、2；价格及费用类别仍由资源商品决定。
        if (request.CurrencyMode is not (0 or 1 or 2) || request.GiftMode != 0 || request.Items.Count is < 1 or > 64 ||
            request.PaymentMode != request.Items[0].PaymentMode)
            return InventoryResult.Reject(17) with { RejectReason = "cash_shop_request_mode" };

        var products = new List<CashShopProduct>(request.Items.Count);
        var rewards = new List<InventoryReward>(request.Items.Count);
        var avatarRewards = new List<InventoryItem>();
        var bonuses = new Dictionary<int, IReadOnlyList<CashShopBonus>>();
        var charges = new List<CashShopProduct>();
        var paymentLines = new List<CashShopPaymentLine>();
        var activity = events?.Read(DfoServer.Game.Events.ServerEventService.MileageShopId);
        bool? mileageCart = null;
        bool requireEvent = false;
        bool requireMarriageState = false;
        var before = character.Inventory;
        var paid = before;
        ushort avatarExpansion = before.AvatarExpansion;
        long total = 0, gold = 0, winPoints = 0, cashOnly = 0, hongbaoCera = 0, mileageCost = 0;
        var mileageState = before.AccountWallet.MileageShop;
        long? deadline = null;
        InventoryItem? nameTag = null;
        ushort characterSlots = before.AccountWallet.CharacterSlotCapacity;
        ushort cargoCapacity = before.CargoCapacity;
        var serviceWallet = before.AccountWallet;
        var serviceInventory = before;
        var shopPurchases = before.ShopPurchases;
        bool unlockSkillTree = false, cashShopRename = false;
        int today = ShopPurchaseCount.Today(now);
        foreach (var requested in request.Items)
        {
            var product = shop.Product(requested.CommodityId) ?? shop.Mileage.Products.GetValueOrDefault(requested.CommodityId);
            if (product is null || product.Count <= 0 ||
                requested.FirstOptionCount != requested.AvatarChoices.Count || requested.SecondOptionCount != requested.PackageChoices.Count)
                return InventoryResult.Reject(17);
            bool selectedPackage = requested.FirstOptionCount != 0 || requested.SecondOptionCount != 0;
            if (selectedPackage && product.Section is not ("package" or "regular package" or "community package"))
                return InventoryResult.Reject(17) with { RejectReason = "cash_shop_package_source" };
            bool marriedOnly = marriedOnlyCommodities?.Contains(product.CommodityId) == true;
            if (marriedOnly && (character.Marriage is not { State: 4 } marriage || !marriage.IsMember(character.Id)))
                return InventoryResult.Reject(17) with { RejectReason = "cash_shop_marriage_required" };
            bool automaticRename = product.CommodityId == 100902 && product.ItemId == 2682290;
            bool renameCard = automaticRename || catalog.StackableAction(product.ItemId)?.Label == "[character name change]";
            if (renameCard && !CharacterRenameCard.AllowsMarriage(character.Marriage))
                return InventoryResult.Reject(17) with { RejectReason = "cash_shop_marriage_rename_blocked" };
            requireMarriageState |= marriedOnly || renameCard;
            if (request.CurrencyMode == 1 && !product.IsMileage)
                return InventoryResult.Reject(17) with { RejectReason = "mileage_source_product_mismatch" };
            if (mileageCart.HasValue && mileageCart != product.IsMileage)
                return InventoryResult.Reject(17) with { RejectReason = "mileage_mixed_cart" };
            mileageCart = product.IsMileage;
            if (product.IsMileage)
            {
                if (activity?.Active != true) return InventoryResult.Reject(17) with { RejectReason = "mileage_shop_closed" };
                if (requested.PaymentMode != 0 || requested.RelatedItemId != 0 || requested.RelatedSlot != 0 ||
                    product.CeraPrice != 0 || product.OtherPrice != 0 ||
                    !AllowsReward(product.ItemId)) return InventoryResult.Reject(17) with { RejectReason = "mileage_reward_pending" };
                requireEvent = true;
                if (shop.Mileage.Limits.TryGetValue(product.CommodityId, out var limit))
                {
                    int used = mileageState.Purchases.GetValueOrDefault(product.CommodityId);
                    if (!limit.Supported) return InventoryResult.Reject(17) with { RejectReason = "mileage_limit_pending" };
                    if (used >= limit.Maximum) return InventoryResult.Reject(17) with { RejectReason = "mileage_purchase_limit" };
                    mileageState = mileageState with { Purchases = mileageState.Purchases.SetItem(product.CommodityId, used + 1) };
                }
                mileageCost += product.MileagePrice;
                rewards.Add(new(product.ItemId, product.Count));
                products.Add(product);
                continue;
            }
            bool onlyCash = shop.Mileage.CeraOnly.Contains(product.ItemId);
            if (!TryProductCoupon(character, requested, product, paid, now, out var afterCoupon, out var couponDeadline))
                return InventoryResult.Reject(17);
            paid = afterCoupon;
            Deadline(couponDeadline);
            bool certificateProduct = battlePassCertificate && product.CommodityId == DfoServer.Game.BattlePass.BattlePassCertificatePurchase.Commodity &&
                product.ItemId == DfoServer.Game.BattlePass.BattlePassCertificatePurchase.Item;
            bool deluxeProduct = battlePassDeluxe && BattlePassDeluxeOffer is { } deluxe &&
                product.CommodityId == deluxe.CommodityId && product.ItemId == deluxe.ItemId;
            bool devilProduct = product.Section is "selectable character premium" or "charac premium package";
            bool privilegeProduct = product.Section == "privilege service";
            if (!privilegeProduct && shop.BuyRestrictions.TryGetValue(product.CommodityId, out var restriction))
            {
                if (restriction.TryGetPeriod(out var period))
                {
                    var key = new ShopPurchaseCount(0, product.CommodityId, restriction.AccountWide, false,
                        ShopPurchaseCount.PeriodDay(today, period), 1) { Period = period };
                    var previous = shopPurchases.SingleOrDefault(key.SameKey);
                    int used = previous?.Effective(today) ?? 0;
                    if (previous?.Day > key.Day || used + 1 > restriction.Maximum)
                        return InventoryResult.Reject(17) with { RejectReason = "cash_shop_purchase_limit" };
                    key = key with { Count = used + 1 };
                    shopPurchases = previous is null ? shopPurchases.Add(key) : shopPurchases.Replace(previous, key);
                    if (key.NextReset(today) is { } reset) Deadline(reset);
                }
                else
                {
                    var probe = new ShopPurchaseCount(0, product.CommodityId, restriction.AccountWide, false, today, 1)
                    { Period = ItemPurchasePeriod.Daily };
                    var previous = shopPurchases.SingleOrDefault(probe.SameKey);
                    if (previous is not null && today < previous.Day)
                        return InventoryResult.Reject(17) with { RejectReason = "cash_shop_purchase_limit" };
                    bool expired = previous is null || today - previous.Day >= restriction.PeriodCode;
                    int used = expired ? 0 : previous!.Count;
                    if (used + 1 > restriction.Maximum)
                        return InventoryResult.Reject(17) with { RejectReason = "cash_shop_purchase_limit" };
                    var key = probe with { Day = expired ? today : previous!.Day, Count = used + 1 };
                    shopPurchases = previous is null ? shopPurchases.Add(key) : shopPurchases.Replace(previous, key);
                    Deadline(DailyBoosterUsage.NextReset(now).ToUnixTimeSeconds());
                }
            }
            if (privilegeProduct)
            {
                if (privileges is null) return InventoryResult.Reject(17) with { RejectReason = "privilege_catalog_missing" };
                try
                {
                    serviceInventory = serviceInventory with { PrivilegeService =
                        DfoServer.Game.PrivilegeServices.PrivilegeServicePolicy.Purchase(serviceInventory.PrivilegeService, product, privileges, now) };
                }
                catch (Exception error) when (error is InvalidOperationException or InvalidDataException or OverflowException)
                { return InventoryResult.Reject(17) with { RejectReason = "privilege_purchase_not_eligible" }; }
            }
            if (devilProduct)
            {
                int[]? slots = product.Section == "selectable character premium" ? [product.ContractType - 580] :
                    devil?.Catalog.PackageSlots.GetValueOrDefault(product.ItemId);
                if (slots is null || slots.Length == 0 || slots.Any(slot => slot is < 0 or > 7) || product.DurationDays <= 0 ||
                    slots.Contains(2) && devil is null) return InventoryResult.Reject(17);
                foreach (int slot in slots)
                {
                    bool active = DevilContractPolicy.Expiry(serviceWallet, slot) > now.ToUnixTimeSeconds();
                    if (slot == 1) serviceInventory = DevilContractPolicy.RenewLottery(serviceInventory, now, active);
                    if (slot == 0 && serviceWallet.ContractExpiry(58) > serviceWallet.ContractExpiry(580))
                        serviceWallet = serviceWallet with { Contracts = serviceWallet.PremiumContracts.SetItem(580, serviceWallet.ContractExpiry(58)) };
                    try { serviceWallet = serviceWallet.ActivateContract(580 + slot, (long)product.DurationDays * 86400, now); }
                    catch (OverflowException) { return InventoryResult.Reject(17); }
                    if (serviceWallet.ContractExpiry(580 + slot) > int.MaxValue) return InventoryResult.Reject(17);
                }
            }
            else if (!privilegeProduct && !certificateProduct && !deluxeProduct && !AllowsReward(product.ItemId)) return InventoryResult.Reject(17);

            if (product.Section == "avatar")
            {
                if (!TryAvatar(character, requested, product, paid, now, shopExpiration, ignoreUsablePeriod, out var avatar, out var type,
                    out var next, out var sourceDeadline)) return InventoryResult.Reject(17);
                paid = next!;
                avatarRewards.Add(avatar!);
                Deadline(avatar!.ExpireTime);
                Deadline(sourceDeadline);
                bool coupon = requested.PaymentMode == 1;
                total += coupon ? 0 : type!.Cera;
                gold += coupon ? 0 : type!.Gold;
                winPoints += coupon ? 0 : type!.WinPoints;
                product = product with { CeraPrice = coupon ? 0 : type!.Cera, DurationDays = type!.Days };
            }
            else
            {
                // 原生装扮礼包购买窗使用1标记期限选项；它仍购买源盒并按商品真实价格扣款。
                // 仅适配本批独立编号、无兑换券和奖励选择段的装扮礼包，不改变单件装扮兑换。
                bool importedAvatarPackage = requested.PaymentMode == 1 && !selectedPackage &&
                    requested.RelatedItemId == 0 && requested.RelatedSlot == 0 &&
                    (product.Section == "package" && product.ItemId is >= 491000001 and <= 491000428 ||
                     product.Section == "community package" && product.ItemId is >= 491010001 and <= 491011262 ||
                     product.Section == "package" && product.ItemId is >= 491020001 and <= 491020396) &&
                    avatars?.Get(product.ItemId).Available == true;
                if (requested.PaymentMode != 0 && !importedAvatarPackage || product.CeraPrice < 0)
                    return InventoryResult.Reject(17) with { RejectReason = "cash_shop_product_payment_mode" };
                total += product.CeraPrice;
                gold += product.GoldPrice;
                var template = !devilProduct && !privilegeProduct && CurrencyWallet.RewardKind(product.ItemId) is null && !pieces.ByPiece.ContainsKey(product.ItemId) &&
                    contracts?.Recognizes(product.ItemId) != true ? catalog.Get(product.ItemId) : null;
                if (automaticRename)
                {
                    if (cashShopRename || product.Count != 1 || template is null || character.Level < template.MinimumLevel)
                        return InventoryResult.Reject(17) with { RejectReason = "cash_shop_rename_unavailable" };
                    cashShopRename = true;
                }
                // 本版红包购买确认只核真实点券；不能使用普通商品的代币券支付顺序。
                if (template is not null && catalog.StackableAction(product.ItemId) is { Label: "[guild hongbao]" })
                {
                    if (events?.Read(DfoServer.Game.Events.ServerEventService.GuildHongbaoId).Active == false)
                        return InventoryResult.Reject(17);
                    if (hongbao is null || !hongbao.ByCommodity.TryGetValue(product.CommodityId, out var definition) ||
                        definition.ItemId != product.ItemId || definition.Cera != product.CeraPrice || product.Count != 1 || character.Guild is not { Id: > 0 })
                        return InventoryResult.Reject(17);
                    onlyCash = true;
                    hongbaoCera += product.CeraPrice;
                }
                if (catalog.IsSkillTreeExpansion(product.ItemId))
                {
                    if (unlockSkillTree || product.Count != 1 || !character.Learning.Initialized ||
                        character.Learning.SelectedTree >= 0 || template is null || !template.AllowsActivation(character.Level, character.Job) ||
                        !InventoryMoveService.RequiredSkillSatisfied(character, template)) return InventoryResult.Reject(17);
                    unlockSkillTree = true;
                    // 历史误发的有效背包券优先兑换一张；仓库物品不由商城跨容器消费。
                    var tool = paid.Items.Where(item => item.Position.List == InventoryListType.Main && item.Core.ItemId == product.ItemId &&
                        item.Core.Kind == template.Kind && item.Core.IsStackable && item.Core.EquipmentLockId == 0 && !item.Core.IsRental &&
                        !item.IsExpired(now.ToUnixTimeSeconds())).OrderBy(item => item.Position.Index).FirstOrDefault();
                    if (tool is not null)
                    {
                        var consumed = InventoryDeleteService.Plan(paid, tool.Position, tool.Core.Value, 1);
                        if (!consumed.Accepted) return InventoryResult.Reject(17);
                        paid = consumed.Plan!.After;
                        total -= product.CeraPrice;
                        product = product with { CeraPrice = 0 };
                        Deadline(tool.ExpireTime);
                    }
                }
                else if (cargo.AccountTiers.Any(tier => tier.ProductId == product.CommodityId))
                {
                    var tier = cargo.Next(paid.AccountCargo.Capacity);
                    if (tier is null || tier.ProductId != product.CommodityId || product.ItemId != tier.ToolItemId ||
                        product.Count != 1 || product.CeraPrice != tier.CeraCost)
                        return InventoryResult.Reject(17);
                    var upgrade = InventoryCargoService.PaidUpgrade(character with { Inventory = paid }, catalog, tier, now, false, out var tool);
                    if (!upgrade.Accepted) return upgrade;
                    paid = upgrade.Plan!.After;
                    if (tool is not null)
                    {
                        total -= product.CeraPrice;
                        product = product with { CeraPrice = 0 };
                        Deadline(tool.ExpireTime);
                    }
                }
                else if (template is { CharacterSlotMaximum: > 0 })
                {
                    if (product.Count != 1 || characterSlots >= Math.Min(62, template.CharacterSlotMaximum))
                        return InventoryResult.Reject(17);
                    characterSlots++;
                }
                else if (template is { AvatarExpansionStage: > 0 })
                {
                    if (product.Count != 1 || template.AvatarExpansionStage != avatarExpansion / 7 + 1 ||
                        template.AvatarExpansionStage > 45 || !template.AllowsActivation(character.Level, character.Job))
                        return InventoryResult.Reject(17);
                    avatarExpansion = checked((ushort)(template.AvatarExpansionStage * 7));
                }
                else if (template is { PersonalCargoUpgradeTarget: > 0 })
                {
                    if (product.Count != 1 || template.PersonalCargoUpgradeTarget <= cargoCapacity || !CargoCatalog.SupportsPersonalCapacity(template.PersonalCargoUpgradeTarget) ||
                        !template.AllowsActivation(character.Level, character.Job) || !InventoryMoveService.RequiredSkillSatisfied(character, template))
                        return InventoryResult.Reject(17);
                    cargoCapacity = template.PersonalCargoUpgradeTarget;
                }
                else if (product.Section == "visual")
                {
                    var visualTemplate = catalog.Get(product.ItemId);
                    if (nameTag is not null || visualTemplate is not { Kind: ItemKind.Equipment, EquipmentSlot: 30 } ||
                        product.Count != 1 || product.DurationDays <= 0 || !visualTemplate.AllowsUse(character.Level, character.Job) ||
                        !InventoryMoveService.RequiredSkillSatisfied(character, visualTemplate))
                        return InventoryResult.Reject(17);
                    var position = new InventorySlot(InventoryListType.Equipment, 30);
                    var old = character.Inventory.Find(position);
                    // 同款延长期限，换款覆盖；商品期限不受普通过期商品调试开关影响。
                    long start = old?.Core.ItemId == product.ItemId ? Math.Max(now.ToUnixTimeSeconds(), old.ExpireTime) : now.ToUnixTimeSeconds();
                    long expires = start + (long)product.DurationDays * 86400;
                    expires = Math.Min(expires, ItemExpiration.MaximumUnixTime);
                    nameTag = old?.Core.ItemId == product.ItemId ? old with { Core = old.Core with { ExpireTime = (int)expires } } :
                        InventoryRewardGrantService.CreateItem(visualTemplate, position,
                            InventoryRewardGrantService.Create(visualTemplate, utcNow: now) with { ExpireTime = (int)expires });
                }

                else if (selectedPackage)
                {
                    if (!TryPackage(character, requested, product, now, shopExpiration, ignoreUsablePeriod,
                        out var packageRewards, out var packageAvatars, out var packageDeadline, out string? packageError))
                        return InventoryResult.Reject(17) with { RejectReason = packageError };
                    if (packageRewards.Any(reward => !AllowsReward(reward.ItemId)))
                        return InventoryResult.Reject(17) with { RejectReason = "cash_shop_package_reward_unavailable" };
                    rewards.AddRange(packageRewards);
                    avatarRewards.AddRange(packageAvatars);
                    Deadline(packageDeadline);
                    foreach (var avatar in packageAvatars) Deadline(avatar.ExpireTime);
                }
                else if (!automaticRename && !devilProduct && !privilegeProduct && !certificateProduct && !deluxeProduct)
                    rewards.Add(new(product.ItemId, product.Count));
            }
            if (total > int.MaxValue || gold > int.MaxValue || winPoints > int.MaxValue)
                return InventoryResult.Reject(17);
            products.Add(product);
            if (onlyCash) cashOnly += product.CeraPrice;
            charges.Add(product);
            paymentLines.Add(new(product, onlyCash));

            var productBonuses = shop.Bonus(product.CommodityId);
            if (deluxeProduct && productBonuses.Count != 0)
                return InventoryResult.Reject(17) with { RejectReason = "battle_pass_deluxe_bonus" };
            if (productBonuses.Count == 0)
                continue;
            bonuses[product.CommodityId] = productBonuses;
            foreach (var bonus in productBonuses)
            {
                if (!AllowsReward(bonus.ItemId)) return InventoryResult.Reject(17);
                rewards.Add(new(bonus.ItemId, bonus.Count));
            }
        }

        // 混合购物车先预留红包必须使用的真实点券，剩余普通商品再依次使用三种余额。
        var cashPaymentStart = paid;
        long cera = CurrencyWallet.Get(paid, CurrencyKind.Cera);
        if (hongbaoCera > 0 && hongbaoCera > hongbao!.DailyCeraLimit) return InventoryResult.Reject(17);
        if (cera < cashOnly) return InventoryResult.Reject(10);
        if (cashOnly > 0) paid = CurrencyWallet.Set(paid, CurrencyKind.Cera, cera - cashOnly);
        long paidCera = cashOnly;
        long actualCera = cashOnly, actualToken = 0, actualHappy = 0;
        foreach (var kind in new[] { CurrencyKind.HappyTokenCera, CurrencyKind.TokenCera, CurrencyKind.Cera })
        {
            long balance = CurrencyWallet.Get(paid, kind);
            long take = Math.Min(Math.Max(balance, 0), total - paidCera);
            if (take <= 0)
                continue;
            paid = CurrencyWallet.Set(paid, kind, balance - take);
            paidCera += take;
            if (kind == CurrencyKind.Cera) actualCera += take;
            else if (kind == CurrencyKind.TokenCera) actualToken += take;
            else actualHappy += take;
        }
        if (paidCera != total)
            return InventoryResult.Reject(10);
        var cashPaymentPaid = paid;
        if (mileageCost > paid.AccountWallet.Mileage) return InventoryResult.Reject(10) with { RejectReason = "mileage_insufficient" };
        paid = paid with { AccountWallet = paid.AccountWallet with
            { Mileage = paid.AccountWallet.Mileage - checked((int)mileageCost), MileageShop = mileageState } };
        if (gold > int.MaxValue || winPoints > int.MaxValue) return InventoryResult.Reject(17);
        foreach (var (kind, amount) in new[] { (CurrencyKind.Gold, gold), (CurrencyKind.WinPoint, winPoints) })
        {
            var spent = CurrencyService.Spend(paid, kind, checked((int)amount));
            if (!spent.Accepted) return InventoryResult.Reject(10);
            paid = spent.Plan!.After;
        }
        paid = paid with { AvatarExpansion = avatarExpansion, CargoCapacity = cargoCapacity, ShopPurchases = shopPurchases };
        // 主商品和附赠按真实货币归属合计；付费购买不能沿普通发奖的上限截断规则少发奖励。
        if (!CanGrantCurrencies(paid, rewards, new CurrencyService(goldLimits).CarryLimit(character)))
            return InventoryResult.Reject(17);
        var grant = InventoryRewardGrantService.TryGrantBatch(character with { Inventory = paid }, rewards,
            catalog, goldLimits, pieces, now, shopExpiration: shopExpiration, contracts: contracts, allowOverflowMail: true,
            ignoreUsablePeriod: ignoreUsablePeriod);
        if (!grant.Accepted)
            return grant;
        Deadline(grant.Plan!.CharacterPrecondition?.QualificationExpiresAt);
        var overflow = grant.Plan!.OverflowItems;
        if (avatarRewards.Count != 0)
        {
            grant = InventoryRewardGrantService.TryGrantItems(character with { Inventory = grant.Plan.After }, avatarRewards,
                catalog, goldLimits, pieces, now, allowOverflowMail: true);
            if (!grant.Accepted) return grant;
            overflow = overflow.AddRange(grant.Plan!.OverflowItems);
        }

        var after = grant.Plan!.After with { DevilUses = serviceInventory.DevilUses, PrivilegeService = serviceInventory.PrivilegeService };
        // 只合并本次魔王子项，保留普通商品附赠激活的其他契约。
        foreach (var contract in serviceWallet.PremiumContracts.Where(pair => DevilContractPolicy.IsService(pair.Key)))
            after = after with { AccountWallet = after.AccountWallet with { Contracts = after.AccountWallet.PremiumContracts.SetItem(contract.Key, contract.Value) } };
        if (devil is not null && DevilContractService.NeedsGift(after, now))
        {
            var gift = devil.DailyGift(character with { Inventory = after }, now);
            if (!gift.Accepted) return gift;
            after = gift.Plan!.After;
            overflow = overflow.AddRange(gift.Plan.OverflowItems);
        }
        if (nameTag is not null)
            after = after with { Items = after.Items.Where(item => item.Position != nameTag.Position).Append(nameTag).ToImmutableArray() };
        after = after with { AccountWallet = after.AccountWallet with { CharacterSlotCapacity = characterSlots } };
        if (shop.Mileage.Available && activity?.Active == true && mileageCart == false)
        {
            long earned = 0;
            try
            {
                foreach (var charge in charges)
                    earned += shop.Mileage.Rebate(charge, charge.CeraPrice);
            }
            catch (OverflowException) { return InventoryResult.Reject(17); }
            earned = Math.Min(earned, Math.Max(0L, (long)shop.Mileage.CashLimit - mileageState.CashEarned));
            if (earned > 0)
            {
                if (earned > int.MaxValue - (long)after.AccountWallet.Mileage) return InventoryResult.Reject(17);
                requireEvent = true;
                after = after with { AccountWallet = after.AccountWallet with
                {
                    Mileage = after.AccountWallet.Mileage + (int)earned,
                    MileageShop = mileageState with { CashEarned = checked(mileageState.CashEarned + (int)earned) }
                } };
            }
        }
        if (serverItems is not null)
            foreach (var product in products)
            {
                if (!ServerItemUsageState.TryConsume(after.ServerItems, serverItems, 2, product.ItemId, product.Count, now, time.LocalTimeZone, out var usage))
                    return InventoryResult.Reject(17);
                if (!usage.Same(after.ServerItems)) Deadline(FatigueDailyReset.NextReset(now, time.LocalTimeZone).ToUnixTimeSeconds());
                after = after with { ServerItems = usage };
            }
        receipt = new(products.ToImmutableArray(), bonuses);
        if (requireEvent && activity!.Schedule.OverrideActive is null) Deadline(activity.Schedule.EndsAt);
        return new(true, 0, new(before, after, "cash_shop_buy", new(character, deadline, time,
            requireMarriageState: requireMarriageState), overflow)
        {
            CashShopPayment = paymentLines.Count == 0 ? null : CashShopPaymentFact.Capture(before, cashPaymentStart,
                cashPaymentPaid, after, paymentLines, actualCera, actualToken, actualHappy, now, time),
            RequiredEvent = requireEvent ? new(activity!.Schedule, time) : null,
            UnlockSkillTree = unlockSkillTree,
            CashShopRename = cashShopRename,
            GuildHongbaoPurchase = hongbaoCera == 0 ? null : new(character.Guild!.Id, checked((int)hongbaoCera),
                hongbao!.MinimumMembers, hongbao.DailyCeraLimit, DfoServer.Game.Guild.GuildAttendanceDay.Start(now.ToUnixTimeSeconds()))
        });

        void Deadline(long? value)
        {
            if (value > 0 && (deadline is null || value < deadline)) deadline = value;
        }

        bool AllowsReward(int itemId)
        {
            if (ItemTemplate.IsGrantForbiddenId(itemId)) return false;
            if (CurrencyWallet.RewardKind(itemId) is not null || pieces.ByPiece.ContainsKey(itemId)) return true;
            if (contracts?.Recognizes(itemId) == true) return contracts.TryAcquisitionContract(itemId, out _);
            try
            {
                var template = catalog.Get(itemId);
                return !template.IsPremiumService || template.HasAcquisitionEffect;
            }
            catch (InvalidDataException) { return false; }
        }
    }

    internal static bool CanGrantCurrencies(InventorySnapshot inventory, IReadOnlyList<InventoryReward> rewards, int goldLimit)
    {
        foreach (var group in rewards.GroupBy(reward => CurrencyWallet.RewardKind(reward.ItemId)))
        {
            if (group.Key is not { } kind)
                continue;
            long limit = kind == CurrencyKind.Gold ? goldLimit : int.MaxValue;
            if (CurrencyWallet.Get(inventory, kind) + group.Sum(reward => (long)reward.Count) > limit)
                return false;
        }
        return true;
    }
}
