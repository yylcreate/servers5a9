using System.Buffers.Binary;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Persistence;
using static DfoServer.Testing.CashMileageTcpChecks;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class AvatarPackageTcpTests
{
    sealed record BattleOutfitSale(int PackageID, int CommodityID, byte Job, string Name, int[] Pieces)
    {
        public int[] OriginalPieces { get; init; } = [];
    }

    public static async Task RunBattleOutfitsAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        string? matrix = Environment.GetEnvironmentVariable("DFO_BATTLE_OUTFITS_MATRIX");
        if (string.IsNullOrWhiteSpace(matrix))
            throw new InvalidDataException("DFO_BATTLE_OUTFITS_MATRIX must name the candidate's sales manifest");
        var sales = JsonSerializer.Deserialize<BattleOutfitSale[]>(File.ReadAllText(matrix)) ?? [];
        That(sales.Length != 0 && sales.Select(sale => sale.CommodityID).Distinct().Count() == sales.Length,
            "测试矩阵对每个新商品只登记一次");
        That(sales.Length == 63 && sales.Select(sale => sale.Job).Distinct().Count() == 16 &&
            sales.All(sale => sale.Pieces.Length == 8 && sale.OriginalPieces.Length == 8),
            "全职业矩阵63盒均为八部位整套，不能再以单件皮肤替代");
        foreach (int id in Enumerable.Range(498510401, 15))
            That(ItemTemplate.IsGrantForbiddenId(id) &&
                resources.ItemResources.CashShop.Products.Values.All(product => product.ItemId != id) &&
                sales.All(sale => !sale.Pieces.Contains(id)), "旧战斗皮肤不再发放、上架或由任何战斗礼盒产出 " + id);
        That(!ItemTemplate.IsGrantForbiddenId(401580312) && !ItemTemplate.IsGrantForbiddenId(401500535),
            "停用范围不包含正常神器克隆皮肤与武器");
        foreach (var sale in sales)
            await CheckBattleOutfitAsync(source, root, resources, sale);
    }

    static async Task CheckBattleOutfitAsync(ServerOptions source, string root, TcpTestResources resources, BattleOutfitSale sale)
    {
        const int price = 39900;
        var catalog = resources.ItemResources;
        var product = catalog.CashShop.Products[sale.CommodityID];
        var definition = catalog.AvatarPackages.Get(sale.PackageID);
        var box = catalog.Items.Get(sale.PackageID);
        That(product is { Count: 1, CeraPrice: price, Section: "community package" } && product.ItemId == sale.PackageID &&
            box.Name == sale.Name && box.Name.EndsWith("(战斗)", StringComparison.Ordinal) && box.AllowsUse(60, sale.Job),
            "暖暖商品、价格、礼盒命名与本职业许可一致");
        var rows = definition.Categories.Single(category => category.Category == 0 && category.Subcategory == 0).Rows.ToArray();
        That(definition.Available && rows.Select(row => row.ItemId).SequenceEqual(sale.Pieces),
            "实际礼包解析出矩阵中的全部装扮");
        That(rows.Select(row => catalog.Items.Get(row.ItemId).EquipmentSlot).Order().SequenceEqual(Enumerable.Range(0, 8).Select(i => (byte)i)),
            "八件分别占用八个正常装扮部位，没有皮肤位或重复槽位");
        for (int i = 0; i < rows.Length; i++)
        {
            var actual = catalog.AvatarPackages.GetAvatar(rows[i].ItemId);
            var native = catalog.AvatarPackages.GetAvatar(sale.OriginalPieces[i]);
            That(actual.RequiresAbilityChoice == native.RequiresAbilityChoice &&
                actual.Types.SequenceEqual(native.Types) && actual.Abilities.SetEquals(native.Abilities) &&
                catalog.Items.Get(rows[i].ItemId).Grade == 4 && catalog.Items.Get(rows[i].ItemId).Rarity == 3,
                "战斗部件沿原生神器的全部属性选项、孔型与期限，接入同一职业推荐列");
        }
        var choices = rows.Select(row =>
        {
            var avatar = catalog.AvatarPackages.GetAvatar(row.ItemId);
            var template = catalog.Items.Get(row.ItemId);
            That(template.Kind == ItemKind.Avatar && template.AllowsUse(60, sale.Job) &&
                template.Name.EndsWith("(战斗)", StringComparison.Ordinal) && row.Type < avatar.Types.Length &&
                avatar.Types[row.Type].Days == 0 && avatar.Abilities.Count != 0,
                "各件归属目标职业，保持永久与合法选项");
            return new AvatarPackageChoice(row.ItemId,
                avatar.Abilities.Contains(checked((byte)row.DefaultAbility)) ? (byte)row.DefaultAbility : avatar.Abilities.Min());
        }).ToArray();

        await using var fixture = new TcpTestFixture(source, Path.Combine(root, $"battle-outfit-{sale.PackageID}"), resources: resources);
        var repo = new CharacterRepository(fixture.Database);
        var owners = new AccountOwners();
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var profile = resources.Characters.Get(sale.Job);
            var creation = CharacterCreation.Prepare("BattleGear", profile, resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            var character = repo.Create(owner, creation with { Inventory = new([]) });
            InventoryService.Commit(repo, owner, character,
                new CurrencyService(catalog.GoldLimits).Grant(character, CurrencyKind.Cera, price));
        }
        await fixture.StartAsync();
        ushort characterId = Convert.ToUInt16(fixture.Query("SELECT id FROM characters").Single().Single());
        byte[]? combos = sale.Job == 9 ? StoredCombos(fixture, characterId) : null;

        InventoryItem[] Snapshot()
        {
            using var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { });
            return repo.List(owner).Single().Inventory.Items.ToArray();
        }

        InventoryItem[] equipped;
        using (var peer = Open(fixture))
        {
            peer.Select(combos: combos);
            peer.Barrier();
            byte[] request = new byte[19];
            request[2] = 1;
            request[5] = 0xFF;
            BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(7), sale.CommodityID);
            var mileage = MileageBefore(fixture, ExpectedCashMileage(product));
            peer.Send(64, request);
            var purchase = peer.Expect(1, 64).Body;
            That(purchase.Length == 24 && purchase[0] == 1 && U32(purchase, 6) == sale.CommodityID, "真实购买返回目标商品号");
            byte[] reward = peer.Expect(0, 14).Body;
            That(U32(peer.Expect(0, 53).Body, 1) == 0, "商城准确扣除本商品点券");
            MileageAfter(peer, fixture, mileage);
            peer.Barrier();
            var bought = Snapshot().Single(item => item.Core.ItemId == sale.PackageID);
            That(bought.Position.List == InventoryListType.Main, "购买所得是一个实际礼盒");
            BoosterTcpTests.Entry(reward, bought.Position.Index, sale.PackageID, 1);
            That(fixture.Query("SELECT COALESCE((SELECT balance FROM account_currency_balances WHERE currency_kind=15),0)") is [[0L]] &&
                fixture.Query("SELECT balance_before,balance_after FROM currency_audit_log WHERE action_name='cash_shop_buy' AND currency_kind=15")
                    is [[39900L, 0L]], "点券余额与独立扣款审计一致");

            peer.Send(160, Selection(bought.Position.Index, rows, choices));
            BoosterTcpTests.ExpectAck(peer, sale.PackageID, bought.Position.Index, rows.Select(row => (row.ItemId, (int)row.Count)).ToArray());
            BoosterTcpTests.Entry(peer.Expect(0, 14).Body, bought.Position.Index, -1, 0);
            CheckAvatarRows(peer.Expect(0, 14).Body, choices);
            peer.Barrier();
            var after = Snapshot();
            That(after.All(item => item.Core.ItemId != sale.PackageID), "开盒从原实例扣除礼盒");
            foreach (var choice in choices)
            {
                var item = after.Single(asset => asset.Core.ItemId == choice.ItemId);
                short target = catalog.Items.Get(choice.ItemId).EquipmentSlot;
                That(item.Position.List == InventoryListType.Avatar && item.Core.Durability == choice.Ability && item.Uid > 0,
                    "新装扮实例保存了所选属性");
                peer.Send(19, Build(writer =>
                {
                    writer.Write((byte)1); writer.Write(item.Position.Index); writer.Write(choice.ItemId); writer.Write(1);
                    writer.Write((byte)3); writer.Write(target); writer.Write(0); writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
                }));
                peer.Expect(1, 19, Build(writer =>
                {
                    writer.Write((byte)1); writer.Write((byte)1); writer.Write(item.Position.Index); writer.Write(1);
                    writer.Write((byte)3); writer.Write(target);
                }));
                peer.Expect(0, 0x063F);
                peer.Expect(0, 2);
                peer.Expect(0, 2);
                peer.Barrier();
            }
            equipped = Snapshot().Where(item => sale.Pieces.Contains(item.Core.ItemId)).OrderBy(item => item.Uid).ToArray();
            That(equipped.Length == choices.Length && equipped.All(item => item.Position.List == InventoryListType.Equipment &&
                item.Position.Index == catalog.Items.Get(item.Core.ItemId).EquipmentSlot), "每件都通过真实穿戴命令进入自己的部位");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(combos: combos);
            peer.Barrier();
            That(Snapshot().Where(item => sale.Pieces.Contains(item.Core.ItemId)).OrderBy(item => item.Uid).SequenceEqual(equipped),
                "重登后原UID、真实穿戴槽及所选属性保持");
        }
        await fixture.StopAsync();
        Console.WriteLine($"PASS battle outfit {sale.CommodityID}, job {sale.Job}, {equipped.Length} equipped");
    }
}
