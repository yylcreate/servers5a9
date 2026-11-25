using static DfoServer.Testing.TestCheck;
using System.Buffers.Binary;
using System.Text.Json;
using DfoServer.Infrastructure;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Currency;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Development;
using DfoServer.Game.Session;

namespace DfoServer.Testing.Inventory;

internal static partial class CashShopTests
{
    public static void RunCore()
    {
        DailyItemExpirationTests.RunCore();
        ItemExpirationTests.RunCore();
        AvatarCore();
        PackagePurchaseCore();
        MappedCouponCore();
        int checks = Count;
        var now = new DateTimeOffset(2026, 10, 11, 10, 0, 0, TimeSpan.FromHours(8));
        var absolute = ItemExpiration.Parse(new PvfLib.PvfDocument("[expiration date]\n`2020-04-09 06:00:00`"));
        That(absolute.Resolve(now) < now.ToUnixTimeSeconds() && absolute.ResolveShop(now) == ItemExpiration.MaximumUnixTime,
            "正常规则保留绝对截止，调试使用2037安全上限");
        foreach (int days in new[] { 1, 7, 30 })
        {
            var relative = absolute with { Days = days };
            That(relative.Resolve(now) == now.ToUnixTimeSeconds() + (long)days * 86400 &&
                relative.ResolveShop(now) == relative.Resolve(now), "绝对忽略开关不影响相对期限");
            foreach (bool ignoreAbsolute in new[] { false, true })
            foreach (bool ignoreRelative in new[] { false, true })
            {
                int expected = !ignoreRelative ? (int)now.AddDays(days).ToUnixTimeSeconds() :
                    ignoreAbsolute ? ItemExpiration.MaximumUnixTime : absolute.Resolve(now);
                That(relative.Resolve(now, ignoreAbsolute, ignoreRelative) == expected,
                    "双声明四种组合：相对期限优先，忽略相对后仍遵守未忽略的绝对截止");
                That(new ItemExpiration(Days: days).Resolve(now, ignoreAbsolute, ignoreRelative) ==
                    (ignoreRelative ? ItemExpiration.MaximumUnixTime : (int)now.AddDays(days).ToUnixTimeSeconds()), "相对期限仅受自己的忽略开关控制");
                That(new ItemExpiration().Resolve(now, ignoreAbsolute, ignoreRelative) == 0, "永久物品不被调试开关制造截止");
            }
        }
        That(new ItemExpiration().Resolve(now) == 0 && new ItemExpiration().ResolveShop(now) == 0,
            "无期限配置在绝对日期调试开启时仍保持永久");
        That(DateTimeOffset.FromUnixTimeSeconds(absolute.ResolveShop(now)).ToOffset(TimeSpan.FromHours(8)) ==
            new DateTimeOffset(2037, 12, 31, 6, 0, 0, TimeSpan.FromHours(8)), "调试截止为UTC+8的2037安全上限");
        long distantTime = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        foreach (var (value, expected) in new (string Value, long Expected)[]
        {
            ("2038-01-19 11:14:07", int.MaxValue),
            ("2038-01-19 11:14:08", (long)int.MaxValue + 1),
            ("2099-01-01 00:00:00", distantTime), ("2099-01-01", distantTime), ("20990101", distantTime),
            (distantTime.ToString(System.Globalization.CultureInfo.InvariantCulture), distantTime),
            (long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture), long.MaxValue)
        })
        {
            var expiration = ItemExpiration.Parse(new PvfLib.PvfDocument($"[expiration date]\n`{value}`"));
            That(expiration.AbsoluteTime == expected && expiration.Resolve(now) == ItemExpiration.MaximumUnixTime && expiration.ResolveShop(now) == ItemExpiration.MaximumUnixTime,
                "远期PVF原值与实例32位期限分开，不产生负值、永久或目录加载失败：" + value);
        }
        var distant = ItemExpiration.Parse(new PvfLib.PvfDocument("[expiration date]\n`2099-01-01`"));
        That((distant with { Days = 7 }).Resolve(now) == now.AddDays(7).ToUnixTimeSeconds() &&
            (distant with { Days = int.MaxValue }).Resolve(now) == ItemExpiration.MaximumUnixTime, "相对天数仍优先，宽整数计算后统一映射上限");
        foreach (string value in new[] { "not-a-date", "2100-02-29", "1960-01-01", "9223372036854775808" })
            Reject<InvalidDataException>(() => ItemExpiration.Parse(new PvfLib.PvfDocument($"[expiration date]\n`{value}`")),
                "非法日期或超出64位的Unix值仍拒绝，不借兼容映射吞掉格式错误");
        Reject<InvalidDataException>(() => ItemExpiration.Parse(new PvfLib.PvfDocument("[usable period]\n-1")), "负数使用天数仍拒绝");
        foreach (var kind in new[] { ItemKind.Equipment, ItemKind.Consumable, ItemKind.Avatar, ItemKind.Creature })
        {
            var template = new ItemTemplate(1106, kind, 0, 1, 10, 1, 0, 0, 1, "[free]", ushort.MaxValue, 0, "期限夹具")
                { Expiration = absolute with { Days = 7 } };
            var core = InventoryRewardGrantService.Create(template, utcNow: now, shopExpiration: true);
            var item = InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Main, 65), core);
            long expected7Days = ItemCore.IsStackableKind(kind)
                ? new DateTimeOffset(2026, 10, 19, 6, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds()
                : now.AddDays(7).ToUnixTimeSeconds();
            That((item.Avatar?.ExpireTime ?? item.Creature?.ExpireTime ?? item.Core.ExpireTime) == expected7Days,
                "只忽略绝对日期时，核心或独立详情保留七天期限 " + kind);
            var ignored = InventoryRewardGrantService.Create(template, utcNow: now, shopExpiration: true, ignoreUsablePeriod: true);
            var ignoredItem = InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Main, 65), ignored);
            That((ignoredItem.Avatar?.ExpireTime ?? ignoredItem.Creature?.ExpireTime ?? ignoredItem.Core.ExpireTime) == ItemExpiration.MaximumUnixTime,
                "两个声明均忽略时，核心或独立详情使用协议上限 " + kind);
            That(InventoryRewardGrantService.Create(template, utcNow: now).ExpireTime == expected7Days,
                "其他创建入口保留原相对期限 " + kind);
            var futureTemplate = template with { Expiration = distant };
            var futureCore = InventoryRewardGrantService.Create(futureTemplate, utcNow: now);
            var futureItem = InventoryRewardGrantService.CreateItem(futureTemplate, new(InventoryListType.Main, 65), futureCore);
            That((futureItem.Avatar?.ExpireTime ?? futureItem.Creature?.ExpireTime ?? futureItem.Core.ExpireTime) == ItemExpiration.MaximumUnixTime &&
                !futureItem.IsExpired(now.ToUnixTimeSeconds()) && futureItem.IsExpired(ItemExpiration.MaximumUnixTime) &&
                futureTemplate.Expiration.AbsoluteTime == distantTime, "普通创建将远期声明映射到核心或detail，仍保留到期清理资格 " + kind);
        }
        That(CashShopPackets.Failure().SequenceEqual(new byte[] { 0, 0, 0 }), "商城失败包完整3字节，u16错误码为0");
        VerifyBuyRestrictionCore();
        VerifyRenamePurchaseCore();
        var capped = InventorySnapshot.Empty with { ReviveCoins = int.MaxValue - 6 };
        That(InventoryCashShopService.CanGrantCurrencies(capped, [new(1, 3), new(42, 3)], 100_000) &&
            !InventoryCashShopService.CanGrantCurrencies(capped, [new(1, 3), new(42, 4)], 100_000),
            "商城容量按真实货币聚合复活币别名，恰好满额允许、超过一枚拒绝");
        That(!InventoryCashShopService.CanGrantCurrencies(InventorySnapshot.Empty,
            [new(3037, int.MaxValue), new(3037, int.MaxValue)], 100_000), "商城多行奖励使用宽整数合计，不溢出为可容纳");
        var goldCap = InventorySnapshot.Empty with { Gold = 99_999 };
        That(InventoryCashShopService.CanGrantCurrencies(goldCap, [new(0, 1)], 100_000) &&
            !InventoryCashShopService.CanGrantCurrencies(goldCap, [new(0, 2)], 100_000),
            "商城容量规则允许金币恰好到携带上界，超出一枚拒绝而不截断；不据此开放金币商品");
        foreach (var (line, expected) in new[] { ("cash-shop-expiration", -1), ("cash-shop-expiration on", 1), ("cash-shop-expiration off", 0) })
            That(DevelopmentRequest.Parse(line, "10000") is { Action: DevelopmentAction.CashShopExpiration, Name: "" } request &&
                request.Primary == expected, "商城调试查询和切换不依赖角色");
        foreach (var (line, expected) in new[] { ("cash-shop-usable-period", -1), ("cash-shop-usable-period on", 1), ("cash-shop-usable-period off", 0) })
            That(DevelopmentRequest.Parse(line, "10000") is { Action: DevelopmentAction.CashShopUsablePeriod, Name: "" } request &&
                request.Primary == expected && request.Writes == (expected >= 0), "相对期限忽略有独立命令且不翻转布尔值");
        foreach (string line in new[] { "cash-shop-expiration true", "cash-shop-expiration on extra", "cash-shop-expiration 1",
            "cash-shop-usable-period true", "cash-shop-usable-period on extra", "cash-shop-usable-period 1" })
        {
            bool rejected = false;
            try { DevelopmentRequest.Parse(line, "10000"); }
            catch (InvalidDataException) { rejected = true; }
            That(rejected, "未知商城调试参数不能开启放宽");
        }
        Console.WriteLine($"PASS {Count - checks} 商城期限、失败包与调试命令核心断言");
    }

    static void VerifyRenamePurchaseCore()
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-rename-purchase-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            using var owner = new AccountOwners().Acquire("rename-purchase", () => { });
            var role = repository.Create(owner, new("PurchaseCore", new(1, 0, 1, 1), null) { Level = 30 });
            role = repository.CommitInventory(owner, role, new(role.Inventory,
                CurrencyWallet.Set(role.Inventory, CurrencyKind.Cera, 100), "seed"));
            var product = new CashShopProduct(100902, 2682290, 1, 40, "item");
            InventoryPlan Plan(Character character)
            {
                var before = character.Inventory;
                var after = CurrencyWallet.Set(before, CurrencyKind.Cera, CurrencyWallet.Get(before, CurrencyKind.Cera) - 40);
                var fact = CashShopPaymentFact.Capture(before, before, after, after, [new(product, false)], 40, 0, 0,
                    DateTimeOffset.UtcNow, TimeProvider.System);
                return new(before, after, "cash_shop_buy", new(character, requireMarriageState: true))
                    { CashShopRename = true, CashShopPayment = fact };
            }
            role = repository.CommitInventory(owner, role, Plan(role));
            That(repository.ListRoster(owner).Single().RenamePending &&
                CurrencyWallet.Get(role.Inventory, CurrencyKind.Cera) == 60, "商城资格与点券同事务提交");
            Reject<InventoryQualificationExpiredException>(() => repository.CommitInventory(owner, role, Plan(role)),
                "已有资格拒绝商城重复购买");
            var unchanged = repository.LoadCharacter(owner, role.Slot);
            That(unchanged.Revision == role.Revision && CurrencyWallet.Get(unchanged.Inventory, CurrencyKind.Cera) == 60,
                "重复资格拒绝后保留点券及角色版本");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); TestFiles.DeleteDirectory(root, true); }
    }

    static void VerifyMarriagePurchases(Character character, ItemResources resources)
    {
        const int commodity = 700901, renameCommodity = 700902;
        var shop = CashShopCatalog.Parse("[material]\n700901 3037 1 0 0 1 0 0 0\n" +
            "[item]\n700902 2660698 1 0 0 1 0 0 0");
        var service = new InventoryCashShopService(resources.Items, shop, resources.GoldLimits,
            resources.EpicPieces, resources.Cargo, marriedOnlyCommodities: new HashSet<int> { commodity });
        var request = new CashShopPurchaseRequest(0, [new(commodity, 0)]);
        var marriage = new DfoServer.Game.Marriage.MarriageRecord(Guid.NewGuid(), 1, 1, character.Id, ushort.MaxValue, 4);
        foreach (byte state in new byte[] { 0, 1, 2, 3 })
            That(service.Buy(character with { Marriage = marriage with { State = state } }, request, out _) is
                { Accepted: false, Plan: null, RejectReason: "cash_shop_marriage_required" },
                "仅限已婚商品拒绝其他婚姻阶段，整车不扣费 " + state);
        That(service.Buy(character, request, out _) is { Accepted: false, Plan: null }, "无关系同样不能购买已婚限定商品");
        var married = character with { Marriage = marriage };
        var paid = service.Buy(married, request, out var receipt);
        That(paid.Accepted && receipt?.Products.Single().CommodityId == commodity &&
            paid.Plan!.After.AccountWallet.Get(CurrencyKind.Cera) == character.Inventory.AccountWallet.Get(CurrencyKind.Cera) - 1 &&
            paid.Plan.CharacterPrecondition!.MatchesIdentity(married) &&
            !paid.Plan.CharacterPrecondition.MatchesIdentity(character),
            "已婚限定商品正常扣款并携带提交时的婚姻资格复验");
        var itemIdsAreNotCommodities = new InventoryCashShopService(resources.Items, shop, resources.GoldLimits,
            resources.EpicPieces, resources.Cargo, marriedOnlyCommodities: new HashSet<int> { 3037 });
        That(itemIdsAreNotCommodities.Buy(character, request, out _).Accepted,
            "婚礼限制列表按商品号而非物品号解释");
        var rename = new CashShopPurchaseRequest(0, [new(renameCommodity, 0)]);
        foreach (byte state in new byte[] { 1, 2, 3 })
            That(service.Buy(character with { Marriage = marriage with { State = state } }, rename, out _) is
                { Accepted: false, RejectReason: "cash_shop_marriage_rename_blocked" },
                "更名卡购买与原生婚约门禁一致 " + state);
        That(service.Buy(character, rename, out _).Accepted && service.Buy(married, rename, out _).Accepted,
            "未婚及已婚角色仍可购买更名卡，不扩大为所有婚姻阶段禁用");
        Console.WriteLine("PASS marriage cash shop qualifications");
    }

    public static void Run(TownCatalog towns, CharacterCatalog characters, ItemResources resources)
    {
        BoosterAvatarPoolTests.RunResources(towns, characters, resources);
        int[] expiryItems = [490705385, 490705234, 490705235, 490705286, 490705249];
        var originalTemplates = expiryItems.Select(id => KeyValuePair.Create(id, resources.Items.Get(id))).ToArray();
        try
        {
            RunWithLegacyExpirations(towns, characters, resources);
        }
        finally
        {
            resources.Items.PrefillTemplates(originalTemplates);
        }
    }

    static void RunWithLegacyExpirations(TownCatalog towns, CharacterCatalog characters, ItemResources resources)
    {
        VerifyPackagePurchases(towns, resources);
        var now = DateTimeOffset.UtcNow;
        var ordinaryProducts = resources.CashShop.Products.Values.Where(row => !resources.CashShop.IsCouponProduct(row.CommodityId));
        var product = ordinaryProducts
            .OrderBy(row => row.CommodityId)
            .First(row => row.CeraPrice is > 0 and < 100_000 && row.Section is not ("avatar" or "visual" or "selectable character premium" or "charac premium package") &&
                CurrencyWallet.RewardKind(row.ItemId) is null && !resources.Contracts.Recognizes(row.ItemId) &&
                resources.Items.Get(row.ItemId).Kind is not ItemKind.Equipment &&
                resources.Items.Get(row.ItemId).Expiration.Resolve(now) is var expiry && (expiry == 0 || expiry > now.ToUnixTimeSeconds()));
        string path = Path.Combine(Path.GetTempPath(), "s5a9-cash-shop-" + Guid.NewGuid().ToString("N"), "game.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var repo = new CharacterRepository(path);
        var owners = new AccountOwners();
        using var owner = owners.Acquire("cash-shop", () => { });
        var character = repo.Create(owner, new("CashShop", towns.Room, towns.InitialReturn)
        {
            Job = 0,
            Skills = characters.Get(0).Skills,
            Inventory = InventoryRewardGrantService.CreateStarter(characters.Get(0)) with { Expansion = 24 }
        }) with
        {
            Inventory = InventoryRewardGrantService.CreateStarter(characters.Get(0)) with
            {
                Expansion = 24,
                AccountWallet = AccountWallet.Empty.Set(CurrencyKind.Cera, 100_000)
            }
        };
        var service = new InventoryCashShopService(resources.Items, resources.CashShop, resources.GoldLimits, resources.EpicPieces, resources.Cargo, contracts: resources.Contracts)
            { IgnoreAbsoluteExpiration = false };
        var packagePurchaseProbe = new InventoryCashShopService(resources.Items, resources.CashShop, resources.GoldLimits,
            resources.EpicPieces, resources.Cargo, contracts: resources.Contracts);
        var tigerProducts = resources.CashShop.Products.Values
            .Where(row => row.CommodityId is >= 5180 and <= 5199)
            .ToArray();
        That(tigerProducts.Length == 20 && tigerProducts.All(row =>
                resources.Items.Get(row.ItemId).StackableType.StartsWith("[usable cera package]", StringComparison.OrdinalIgnoreCase)),
            "虎年至尊5180-5199全部映射为可创建且支持开启的[usable cera package]商品");
        var fixedPackageFailures = resources.CashShop.Products.Values
            .Where(row => row.Section is "package" or "regular package" or "community package")
            .Where(row => !resources.CashShop.IsCouponProduct(row.CommodityId))
            .Where(row =>
                resources.Items.Get(row.ItemId).StackableType.StartsWith("[cera package]", StringComparison.OrdinalIgnoreCase) ||
                resources.Items.Get(row.ItemId).StackableType.StartsWith("[usable cera package]", StringComparison.OrdinalIgnoreCase))
            .Select(row =>
            {
                var result = packagePurchaseProbe.Buy(character, new(0, [new(row.CommodityId, 0)]), out _, now);
                bool placed = result.Plan?.After.Items.Any(item => item.Core.ItemId == row.ItemId) == true ||
                    result.Plan?.OverflowItems.Any(item => item.Core.ItemId == row.ItemId) == true;
                if (!result.Accepted || !placed)
                {
                    Console.WriteLine($"CASH_PACKAGE_PURCHASE_FAIL commodity={row.CommodityId} item={row.ItemId} error={result.Error} reason={result.RejectReason} placed={placed}");
                }
                return result.Accepted && placed ? 0 : row.CommodityId;
            })
            .Where(commodity => commodity != 0)
            .ToArray();
        That(fixedPackageFailures.Length == 0,
            "真实[cera package]商城礼包逐商品购买成功并规划入背包或溢出邮件: " + string.Join(",", fixedPackageFailures));
        VerifyMarriagePurchases(character, resources);
        VerifyHongbaoPayment(character, product, resources);
        VerifyHongbaoStorage(towns, characters, resources);
        // 新版PVF商城新增商品可能指向含重复 impossible contents 块的物品（加载器按设计拒绝）；这类商品不能作为过期夹具，跳过。
        LegacyExpiryFixture.Restore(resources.Items, (490705385, "2020-04-09 06:00:00"), (490705234, "2020-04-09 06:00:00"), (490705235, "2020-04-09 06:00:00"),
            (490705286, "2020-03-19 06:00:00"), (490705249, "2020-02-20 06:00:00"));
        ItemTemplate? LoadableItem(int id)
        {
            try { return resources.Items.Get(id); }
            catch (InvalidDataException) { return null; }
        }
        // 新版 PVF 有 177 个春节礼包把 [impossible contents] 原样写了两遍；PvfScript.Block 现按“内容相同即一块”读取，商城所有普通商品都必须能加载。
        var unloadable = resources.CashShop.Products.Values.Where(row => row.Section is not ("selectable character premium" or "charac premium package" or "avatar") &&
            CurrencyWallet.RewardKind(row.ItemId) is null && !resources.Contracts.Recognizes(row.ItemId) && !resources.EpicPieces.ByPiece.ContainsKey(row.ItemId) &&
            LoadableItem(row.ItemId) is null).Select(row => row.CommodityId).ToArray();
        That(unloadable.Length == 0, "商城普通商品的道具模板均可加载: " + string.Join(",", unloadable.Take(10)));
        var expired = ordinaryProducts.First(row => row.CeraPrice > 0 && row.CeraPrice < 100_000 &&
            row.Section is not ("visual" or "selectable character premium" or "charac premium package") &&
            !resources.Contracts.Recognizes(row.ItemId) && CurrencyWallet.RewardKind(row.ItemId) is null &&
            LoadableItem(row.ItemId)?.Expiration is { Days: 0, AbsoluteTime: > 0 } expiration && expiration.AbsoluteTime <= now.ToUnixTimeSeconds());
        var expiredRequest = new DfoServer.Game.Inventory.Models.CashShopPurchaseRequest(0, [new(expired.CommodityId, 0)]);
        That(!service.IgnoreAbsoluteExpiration && !service.Buy(character, expiredRequest, out _, now).Accepted,
            "商城调试关闭时拒绝已过绝对期限商品");
        That(DevelopmentGm.Answer("cash-shop-expiration", "10000", repo, owners, _ => throw new Exception("不应查询角色"), cashShop: service)
            == "OK {\"ignoreAbsoluteExpiration\":false}", "GM回读真实初始状态且不查询玩家");
        That(DevelopmentGm.Answer("cash-shop-expiration on", "10000", repo, owners, _ => null, cashShop: service)
            == "OK {\"ignoreAbsoluteExpiration\":true}", "GM在线开启同一商城服务的调试状态");
        var debug = service.Buy(character, expiredRequest, out var debugReceipt, now);
        That(debug.Accepted && debugReceipt is not null && debug.Plan!.After.AccountWallet.Get(CurrencyKind.Cera) ==
            100_000 - expired.CeraPrice && debug.Plan.After.Items.Single(row => row.Core.ItemId == expired.ItemId).Core.ExpireTime == ItemExpiration.MaximumUnixTime,
            "显式调试开启后历史商品可购买并正常规划扣款");
        That(!InventoryRewardGrantService.TryGrantBatch(character, [new(expired.ItemId, expired.Count)], resources.Items,
            resources.GoldLimits, resources.EpicPieces, now).Accepted, "调试开关不改变普通奖励绝对期限");
        var debugItem = debug.Plan!.After.Items.Single(row => row.Core.ItemId == expired.ItemId);
        DevelopmentGm.Answer("cash-shop-expiration off", "10000", repo, owners, _ => null, cashShop: service);
        That(!service.IgnoreAbsoluteExpiration && !service.Buy(character, expiredRequest, out _, now).Accepted && debugItem.Core.ExpireTime == ItemExpiration.MaximumUnixTime,
            "关闭恢复正常规则，不追溯改写已规划实例");
        That(new InventoryCashShopService(resources.Items, resources.CashShop, resources.GoldLimits, resources.EpicPieces, resources.Cargo).IgnoreAbsoluteExpiration,
            "重新装配商城服务默认开启");
        That(!service.IgnoreUsablePeriod && DevelopmentGm.Answer("cash-shop-usable-period", "10000", repo, owners,
            _ => throw new Exception("不应查询角色"), cashShop: service) == "OK {\"ignoreUsablePeriod\":false}", "相对期限默认保留，查询不加载角色");
        That(DevelopmentGm.Answer("cash-shop-usable-period on", "10000", repo, owners, _ => null, cashShop: service) ==
            "OK {\"ignoreUsablePeriod\":true}" && service.IgnoreUsablePeriod && !service.IgnoreAbsoluteExpiration,
            "开启相对忽略不翻转或修改绝对忽略状态");
        DevelopmentGm.Answer("cash-shop-usable-period off", "10000", repo, owners, _ => null, cashShop: service);
        That(!service.IgnoreUsablePeriod && DevelopmentGm.Answer("cash-shop-usable-period on", "10000", repo, owners, _ => null).StartsWith("ERR "),
            "相对开关可关闭，未装配的离线服务不能伪报成功");
        That(DevelopmentGm.Answer("cash-shop-expiration on", "10000", repo, owners, _ => null).StartsWith("ERR "),
            "未装配在线商城的GM不能伪报调试成功");
        var requestBody = new byte[19];
        requestBody[2] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(requestBody.AsSpan(7), checked((uint)product.CommodityId));
        var parsed = CashShopRequests.Buy(requestBody);
        That(parsed.PaymentMode == 0 && parsed.Items.Count == 1 && parsed.Items[0].CommodityId == product.CommodityId,
            "cash shop request parser reads commodity id and count");
        try { CashShopRequests.Buy(requestBody[..4]); throw new InvalidOperationException("malformed request accepted"); }
        catch (InvalidDataException) { }
        That(CashShopPackets.Success(product).Length == 24 && CashShopPackets.Success(product)[0] == 1 &&
            CashShopPackets.Failure()[0] == 0, "cash shop ACK builders keep success and failure envelope");
        var result = service.Buy(character, new(0, [new(product.CommodityId, 0)]), out var receipt);
        That(result.Accepted && receipt is not null, $"cash shop purchase charges Cera and returns receipt (error={result.Error}, item={product.ItemId}, section={product.Section}, count={product.Count})");
        That(result.Plan!.After.AccountWallet.Get(DfoServer.Game.Currency.CurrencyKind.Cera) ==
            100_000 - product.CeraPrice, "cash shop purchase deducts exact Cera price");
        // 代币券瀑布：欢乐代币券 → 代币券 → 点券，依次扣到够为止（客户端只上报支付方式0）。
        var voucherWallet = character.Inventory.AccountWallet
            .Set(DfoServer.Game.Currency.CurrencyKind.HappyTokenCera, 5)
            .Set(DfoServer.Game.Currency.CurrencyKind.TokenCera, 20);
        var voucherCharacter = character with { Inventory = character.Inventory with { AccountWallet = voucherWallet } };
        var voucher = service.Buy(voucherCharacter, new(0, [new(product.CommodityId, 0)]), out _);
        var voucherAfter = voucher.Plan?.After.AccountWallet;
        That(voucher.Accepted && voucherAfter is not null &&
            voucherAfter.Get(DfoServer.Game.Currency.CurrencyKind.HappyTokenCera) == 0 &&
            voucherAfter.Get(DfoServer.Game.Currency.CurrencyKind.TokenCera) == 0 &&
            voucherAfter.Get(DfoServer.Game.Currency.CurrencyKind.Cera) == 100_000 - (product.CeraPrice - 25),
            "代币券先于点券被扣，扣到够为止");
        // 只有代币券、没有点券时也能买成（实机现场：界面显示代币券余额、按钮可点）。
        var tokenOnlyCharacter = character with
        {
            Inventory = character.Inventory with
            {
                AccountWallet = character.Inventory.AccountWallet
                    .Set(DfoServer.Game.Currency.CurrencyKind.Cera, 0)
                    .Set(DfoServer.Game.Currency.CurrencyKind.TokenCera, 100_000)
            }
        };
        var tokenOnly = service.Buy(tokenOnlyCharacter, new(0, [new(product.CommodityId, 0)]), out _);
        That(tokenOnly.Accepted && tokenOnly.Plan!.After.AccountWallet.Get(DfoServer.Game.Currency.CurrencyKind.TokenCera) ==
            100_000 - product.CeraPrice, "点券为零时代币券可完成支付");
        var item = result.Plan.After.Items.FirstOrDefault(row => row.Core.ItemId == product.ItemId);
        That(item is not null && item.Position.List == ItemSlotBoundService.List(resources.Items.Get(product.ItemId).Kind),
            "cash shop reward enters the PVF-defined inventory list");
        That(!service.Buy(character, new(0, [new(int.MaxValue, 0)]), out _).Accepted,
            "unknown cash shop commodity is rejected without a charge");
        VerifyFullRewards(repo, owner, character.Slot, towns, resources);
        VerifyAuctionCouponPurchases(character, resources);
        VerifyAvatars(towns, resources);
        VerifyRepeatedAbilityCasePurchase(repo, owner, towns, resources);
        VerifyBuyRestrictions(repo, owner, character, resources);
        Console.WriteLine("PASS cash shop purchase parser, Cera charge, reward placement and ACK assertions");
    }

    static void VerifyBuyRestrictionCore()
    {
        var parsed = CashShopCatalog.Parse(
            "[item]\n100902 2682290 1 0 0 100 0 0 0\n102401 2600028 1 0 0 200 0 0 0\n105515 490704503 1 0 0 300 0 0 0\n" +
            "[buy restrict item]\n1 100902 90 1 0\n4 102401 1 1 0\n7 105515 0 1 1\n[/buy restrict item]");
        That(parsed.BuyRestrictions.Count == 3 &&
            parsed.BuyRestrictions[100902] is { RestrictId: 1, PeriodCode: 90, Maximum: 1, AccountWide: false } &&
            parsed.BuyRestrictions[102401] is { RestrictId: 4, PeriodCode: 1, Maximum: 1, AccountWide: false } &&
            parsed.BuyRestrictions[105515] is { RestrictId: 7, PeriodCode: 0, Maximum: 1, AccountWide: true },
            "商城buy restrict item解析五元组(restrictId, commodityId, periodCode, maxCount, scopeCode)");
        foreach (string invalid in new[]
        {
            "1 100902 90 1",
            "0 100902 1 1 0",
            "1 100902 99 1 0",
            "1 100902 1 0 0",
            "1 100902 1 1 2",
            "1 100902 1 1 0\n1 102401 1 1 0",
            "1 100902 1 1 0\n2 100902 1 1 0"
        })
        {
            Reject<InvalidDataException>(() => CashShopCatalog.Parse(
                "[item]\n100902 2660698 1 0 0 100 0 0 0\n102401 2600028 1 0 0 200 0 0 0\n[buy restrict item]\n" + invalid + "\n[/buy restrict item]"),
                "畸形或冲突商城限购定义拒绝加载: " + invalid);
        }
        var beforeReset = new DateTimeOffset(2026, 11, 4, 21, 59, 59, TimeSpan.Zero);
        int today = ShopPurchaseCount.Today(beforeReset);
        var snapshot = InventorySnapshot.Empty with
        {
            ShopPurchases =
            [
                new(0, 100902, false, false, today, 1) { Period = ItemPurchasePeriod.Daily },
                new(0, 102401, false, false, today, 1) { Period = ItemPurchasePeriod.Daily },
                new(0, 105515, true, false, 0, 1) { Period = ItemPurchasePeriod.Accumulate }
            ]
        };
        byte[] packet = CashShopPackets.BuyRestrictions(snapshot, parsed, beforeReset);
        int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(at, 4));
        long expected90Reset = new DateTimeOffset(DateOnly.FromDayNumber(today).AddDays(90), new TimeOnly(6, 0), TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        That(packet.Length == 4 + 3 * 12 && I32(0) == 3 &&
            I32(4) == 1 && I32(8) == (int)expected90Reset && I32(12) == 0 &&
            I32(16) == 4 && I32(20) == (int)beforeReset.AddSeconds(1).ToUnixTimeSeconds() && I32(24) == 0 &&
            I32(28) == 7 && I32(32) == 0 && I32(36) == 0,
            "Noti863按原生0239CF20编码restrictId、重置Unix时间及剩余可购次数");
    }

    sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    static void VerifyBuyRestrictions(CharacterRepository repository, AccountOwners.Lease owner, Character baseCharacter, ItemResources resources)
    {
        That(resources.CashShop.BuyRestrictions.Count == 54 &&
            resources.CashShop.BuyRestrictions[100782] is { RestrictId: 1, PeriodCode: 7, Maximum: 1, AccountWide: false } &&
            resources.CashShop.BuyRestrictions[100902] is { RestrictId: 2, PeriodCode: 90, Maximum: 1, AccountWide: false } &&
            resources.CashShop.BuyRestrictions[101307] is { RestrictId: 34, PeriodCode: 0, Maximum: 1, AccountWide: false } &&
            resources.CashShop.BuyRestrictions[105515] is { RestrictId: 119, PeriodCode: 101, Maximum: 1, AccountWide: true } &&
            resources.CashShop.BuyRestrictions[105520] is { RestrictId: 124, PeriodCode: 102, Maximum: 2, AccountWide: true } &&
            resources.CashShop.BuyRestrictions[105596] is { RestrictId: 125, PeriodCode: 1, Maximum: 1, AccountWide: true },
            "真实(r)cerashop.etc全部54条商城限购规则完整加载");
        var beforeReset = new DateTimeOffset(2026, 11, 4, 21, 59, 59, TimeSpan.Zero);
        var service = new InventoryCashShopService(resources.Items, resources.CashShop, resources.GoldLimits,
            resources.EpicPieces, resources.Cargo, contracts: resources.Contracts, clock: new FixedClock(beforeReset));
        var current = repository.LoadCharacter(owner, baseCharacter.Slot);
        var currency = new CurrencyService(resources.GoldLimits);
        current = InventoryService.Commit(repository, owner, current, currency.Grant(current, CurrencyKind.Cera, 500_000));
        var sibling = repository.Create(owner, new("CashLimitSib", new(1, 1, 100, 100), new(1, 1, 100, 100)) { Level = 60 });

        // 同车重复购买角色永久限购1次的商品(101307 金质猫头鹰)必须整单拒绝。
        That(service.Buy(current, new(0, [new(101307, 0), new(101307, 0)]), out _, beforeReset) is
            { Accepted: false, Plan: null, RejectReason: "cash_shop_purchase_limit" },
            "同车重复购买限购1次的商城商品整单拒绝");
        current = InventoryService.Commit(repository, owner, current, service.Buy(current, new(0, [new(101307, 0)]), out _, beforeReset));
        sibling = repository.LoadCharacter(owner, sibling.Slot);
        That(service.Buy(current, new(0, [new(101307, 0)]), out _, beforeReset.AddYears(1)) is
            { Accepted: false, RejectReason: "cash_shop_purchase_limit" } &&
            service.Buy(sibling, new(0, [new(101307, 0)]), out _, beforeReset).Accepted,
            "角色永久商城限购跨年保持拦截且不阻塞同账号其他角色");

        // 账号每日限购(105596)、账号每周限购(105515)与账号每月限购(105520, 每月2次)。
        var dailyBought = service.Buy(current, new(0, [new(105596, 0)]), out _, beforeReset);
        That(dailyBought.Accepted && dailyBought.Plan!.CharacterPrecondition?.QualificationExpiresAt == beforeReset.AddSeconds(1).ToUnixTimeSeconds(),
            "账号每日商城限购商品首次购买成功并冻结06:00重置截止");
        current = InventoryService.Commit(repository, owner, current, dailyBought);
        sibling = repository.LoadCharacter(owner, sibling.Slot);
        That(service.Buy(current, new(0, [new(105596, 0)]), out _, beforeReset) is { Accepted: false, RejectReason: "cash_shop_purchase_limit" } &&
            service.Buy(sibling, new(0, [new(105596, 0)]), out _, beforeReset) is { Accepted: false, RejectReason: "cash_shop_purchase_limit" } &&
            service.Buy(current, new(0, [new(105596, 0)]), out _, beforeReset.AddSeconds(1)).Accepted,
            "账号每日商城限购跨角色共享拦截并在次日06:00重置");
        current = InventoryService.Commit(repository, owner, current, service.Buy(current, new(0, [new(105515, 0)]), out _, beforeReset));
        sibling = repository.LoadCharacter(owner, sibling.Slot);
        That(service.Buy(sibling, new(0, [new(105515, 0)]), out _, beforeReset) is { Accepted: false, RejectReason: "cash_shop_purchase_limit" } &&
            service.Buy(sibling, new(0, [new(105515, 0)]), out _, beforeReset.AddSeconds(1)).Accepted,
            "账号每周商城限购跨角色拦截并在周四06:00重置");
        current = InventoryService.Commit(repository, owner, current,
            service.Buy(current, new(0, [new(105520, 0)]), out _, beforeReset));
        sibling = repository.LoadCharacter(owner, sibling.Slot);
        sibling = InventoryService.Commit(repository, owner, sibling,
            service.Buy(sibling, new(0, [new(105520, 0)]), out _, beforeReset));
        current = repository.LoadCharacter(owner, current.Slot);
        That(service.Buy(current, new(0, [new(105520, 0)]), out _, beforeReset) is { Accepted: false, RejectReason: "cash_shop_purchase_limit" } &&
            service.Buy(current, new(0, [new(105520, 0)]), out _, new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero)).Accepted,
            "账号月度商城限购(2次)跨角色累计拦截并在下月1日06:00重置");

        // 角色90天限购(100902 角色更名卡)。
        current = sibling;
        var renameRequest = new CashShopPurchaseRequest(0, [new(100902, 0)]);
        That(!service.Buy(current with { Level = 29 }, renameRequest, out _, beforeReset).Accepted,
            "商城更名按模板最低等级拒绝低级角色");
        var renamePlan = service.Buy(current, renameRequest, out _, beforeReset);
        That(renamePlan.Accepted && renamePlan.Plan!.CashShopRename &&
            !renamePlan.Plan.After.Items.Any(item => item.Core.ItemId == 2682290), "商城更名不发放无动作物品");
        current = InventoryService.Commit(repository, owner, current, renamePlan);
        That(repository.ListRoster(owner).Single(row => row.Id == current.Id).RenamePending,
            "商城付款与待改名资格共同提交");
        That(service.Buy(current, new(0, [new(100902, 0)]), out _, beforeReset.AddDays(89)) is { Accepted: false, RejectReason: "cash_shop_purchase_limit" } &&
            service.Buy(current, renameRequest, out _, beforeReset.AddDays(90)).Accepted,
            "角色90天商城限购在89天内拦截、满90天后可规划");
        var repeated = service.Buy(current, renameRequest, out _, beforeReset.AddDays(90));
        Reject<InventoryQualificationExpiredException>(() => InventoryService.Commit(repository, owner, current, repeated),
            "已有待改名资格不得重复扣款");
        That(repository.LoadCharacter(owner, current.Slot).Revision == current.Revision,
            "资格冲突整笔回滚角色版本与费用");
    }

    static void VerifyAuctionCouponPurchases(Character character, ItemResources resources)
    {
        var now = DateTimeOffset.UtcNow;
        long instant = now.ToUnixTimeSeconds();
        foreach (var contract in resources.Contracts.ByItem.Values.Where(row => row.Type == PremiumContractCatalog.AuctionCouponType &&
            resources.Contracts.TryAcquisitionContract(row.ItemId, out _)).OrderBy(row => row.ItemId))
        {
            var shop = CashShopCatalog.Parse("[premium]\n700301 " + contract.ItemId + " 1 0 0 13 0 0 0\n" +
                "700302 1108 1 0 0 5 0 0 0", "[bonus item]\n700302 " + contract.ItemId + " 1\n[/bonus item]");
            var service = new InventoryCashShopService(resources.Items, shop, resources.GoldLimits, resources.EpicPieces, resources.Cargo, contracts: resources.Contracts);
            var direct = service.Buy(character, new(0, [new(700301, 0)]), out var directReceipt, now);
            That(direct.Accepted && directReceipt is not null && direct.Plan!.After.Items.All(row => row.Core.ItemId != contract.ItemId) &&
                direct.Plan.After.AccountWallet.ContractExpiry(contract.Type) == instant + contract.DurationSeconds,
                "拍卖行优惠券主商品立即按PVF期限入账且不发实体 " + contract.ItemId);
            var bonus = service.Buy(character, new(0, [new(700302, 0)]), out _, now);
            That(bonus.Accepted && bonus.Plan!.After.AccountWallet.ContractExpiry(contract.Type) == instant + contract.DurationSeconds &&
                bonus.Plan.After.Items.Any(row => row.Core.ItemId == 1108),
                "附赠的拍卖行优惠券同样入账，普通商品仍进背包 " + contract.ItemId);
            var mixed = service.Buy(character, new(0, [new(700302, 0), new(700301, 0)]), out _, now);
            That(mixed.Accepted && mixed.Plan!.After.AccountWallet.ContractExpiry(contract.Type) == instant + contract.DurationSeconds * 2,
                "混合购买把主商品和附赠的优惠券期限相加 " + contract.ItemId);
        }
    }

    static void VerifyFullRewards(CharacterRepository repository, AccountOwners.Lease owner, ushort slot,
        TownCatalog towns, ItemResources resources)
    {
        // 合成商品行只替换商城目录；模板、实际钱包归属和库存事务继续使用匹配资源及正式入口。
        var shop = CashShopCatalog.Parse("[material]\n700001 3037 3 0 0 1 0 0 0\n" +
            "700002 3037 4 0 0 2 0 0 0\n700003 1108 1 0 0 3 0 0 0",
            "[bonus item]\n700003 3037 5\n[/bonus item]");
        var service = new InventoryCashShopService(resources.Items, shop, resources.GoldLimits, resources.EpicPieces, resources.Cargo);
        var current = repository.LoadCharacter(owner, slot);
        var currency = new CurrencyService(resources.GoldLimits);
        current = InventoryService.Commit(repository, owner, current, currency.Grant(current, CurrencyKind.Cera, 20));
        current = InventoryService.Commit(repository, owner, current, currency.Grant(current, CurrencyKind.ClearCube, int.MaxValue - 8));
        var nearCap = current with { Inventory = CurrencyWallet.Set(current.Inventory, CurrencyKind.ClearCube, int.MaxValue - 6) };
        foreach (var request in new CashShopPurchaseRequest[]
        {
            new(0, [new(700002, 0), new(700002, 0)]),
            new(0, [new(700001, 0), new(700002, 0)]),
            new(0, [new(700001, 0), new(700003, 0)])
        })
            That(service.Buy(nearCap, request, out var rejected) is { Accepted: false, Plan: null } && rejected is null,
                "重复商品、不同主商品及主商品加赠品的合计超限整笔拒绝");
        var bonusCap = current with { Inventory = CurrencyWallet.Set(current.Inventory, CurrencyKind.ClearCube, int.MaxValue - 4) };
        That(service.Buy(bonusCap, new(0, [new(700003, 0)]), out _) is { Accepted: false, Plan: null },
            "附赠超限时不只发主商品或扣点券");
        var session = new GameSession(repository, towns, owner);
        session.Select(slot);
        session.MarkReady();
        var before = session.Selected!;
        var combined = new CashShopPurchaseRequest(0, [new(700001, 0), new(700003, 0)]);
        var result = session.MutateInventory(character => service.Buy(character, combined, out _));
        var after = session.Selected!;
        That(result.Accepted && after.Inventory.AccountWallet.Get(CurrencyKind.ClearCube) == int.MaxValue &&
            after.Inventory.AccountWallet.Get(CurrencyKind.Cera) == 16 && after.Revision == before.Revision + 1 &&
            after.Inventory.AccountWallet.Revision == before.Inventory.AccountWallet.Revision + 1 &&
            after.Inventory.Items.Single(item => item.Core.ItemId == 1108).Core.Count == 1,
            "真实提交恰好容纳主商品和赠品全部收益，扣费及两种账号余额仅增加一次版本");
        That(!session.MutateInventory(character => service.Buy(character, combined, out _)).Accepted &&
            ReferenceEquals(after, session.Selected) &&
            JsonSerializer.Serialize(repository.LoadCharacter(owner, slot)) == JsonSerializer.Serialize(after),
            "满额后的再次购买拒绝，不改点券、钱包版本、物品或角色快照，重读保持完整奖励");
        session.End();
    }
}
