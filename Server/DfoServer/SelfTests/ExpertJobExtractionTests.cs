using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.ExpertJob;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class ExpertJobExtractionTests
{
    public static void Run(TownCatalog towns, ItemResources resources)
    {
        int checks = Count;
        var now = DateTimeOffset.UtcNow;
        foreach (var (job, tool) in new (byte Job, int Tool)[] { (1, 2600482), (2, 2600463), (4, 2600474) })
        {
            var character = new Character(1, 0, "Extract", 0, towns.Room, towns.InitialReturn)
            { Level = 50, ExpertJobType = job, ExpertJobExperience = 0 };
            var tools = InventoryRewardGrantService.TryGrantBatch(character, [new(tool, 1), new(10400, 1)],
                resources.Items, resources.GoldLimits, resources.EpicPieces, now);
            That(tools.Accepted && tools.Plan is not null, "三类真实萃取器与白装可准备");
            character = character with { Inventory = tools.Plan!.After with
            { Items = tools.Plan.After.Items.Select((item, i) => item with { Uid = i + 1 }).ToImmutableArray() } };
            var extractor = character.Inventory.Items.Single(item => item.Core.ItemId == tool);
            var target = character.Inventory.Items.Single(item => item.Core.ItemId == 10400);
            bool Plan(Character source, out ExpertJobCraftPlan plan) => ExpertJobCraft.TryPlanExtract(source,
                resources.ExpertJobs, resources.Items, resources.GoldLimits, resources.EpicPieces,
                extractor.Position.Index, (byte)target.Position.List, target.Position.Index, _ => 0, now, out plan, out _);
            That(Plan(character, out var valid) && valid.Inventory.After.Find(target.Position) is null &&
                valid.Inventory.After.Find(extractor.Position) == extractor && valid.Products.Length > 0,
                "萃取消费真实装备、发材料并保留无限次工具");
            That(Plan(character with { ExpertJobExperience = int.MaxValue }, out var capped) &&
                capped.Experience == resources.ExpertJobs.ClampExperience(job, int.MaxValue) &&
                capped.Inventory.After.Find(target.Position) is null && capped.Products.Length > 0,
                "三职业满级溢出仍完成萃取与发材料，累计经验封顶");
            var expiring = character with { Inventory = character.Inventory with
            { Items = character.Inventory.Items.Replace(extractor, extractor with { Core = extractor.Core with { ExpireTime = checked((int)now.ToUnixTimeSeconds() + 10) } }) } };
            That(Plan(expiring, out var expiringPlan) && expiringPlan.Inventory.CharacterPrecondition is { } precondition &&
                !precondition.Matches(expiring, now.ToUnixTimeSeconds() + 11),
                "萃取器在规划后到期必须阻止提交，不凭旧快照继续发材料");
            var misplaced = character with { Inventory = character.Inventory with
            { Items = character.Inventory.Items.Replace(extractor, extractor with { Position = new(InventoryListType.Main, 2000) }) } };
            That(!ExpertJobCraft.TryPlanExtract(misplaced, resources.ExpertJobs, resources.Items, resources.GoldLimits,
                resources.EpicPieces, 2000, (byte)target.Position.List, target.Position.Index, _ => 0, now, out _, out _),
                "伪造未开放工具槽不能萃取");
            int advancedId = job switch { 1 => 2600483, 2 => 2600464, _ => 2600475 };
            var advanced = character with { Inventory = character.Inventory with
            { Items = character.Inventory.Items.Replace(extractor, extractor with
                { Core = InventoryRewardGrantService.Create(resources.Items.Get(advancedId)) }) } };
            That(!Plan(advanced, out _), "Lv1不能越级使用要求Lv3的高级提取器");
            That(Plan(advanced with { ExpertJobExperience = resources.ExpertJobs.ExperienceForLevel(job, 3) }, out _),
                "达到资源要求的Lv3后可使用原高级提取器");
            var rare = character with { Inventory = character.Inventory with
            { Items = character.Inventory.Items.Replace(target, target with { Core = InventoryRewardGrantService.Create(resources.Items.Get(20238)) }) } };
            That(Plan(rare, out var bigWin) && bigWin.Products.Length == 2 &&
                bigWin.Products.Any(product => product.ItemId is >= 2610031 and <= 2610047),
                "真实稀有装备的大成功表必须发出精髓或副职业材料，不能只给基础产物");
            That(ExpertJobCraft.TryPlanExtract(rare, resources.ExpertJobs, resources.Items, resources.GoldLimits,
                resources.EpicPieces, extractor.Position.Index, 0, target.Position.Index, limit => limit - 1, now, out var ordinary, out _) &&
                ordinary.Products.Length == 2 && !ordinary.Products.SequenceEqual(bigWin.Products),
                "普通附加与大成功使用各自完整产物池，保留绝对权重和等级区间");

            var wornChar = rare with
            {
                Inventory = rare.Inventory with
                {
                    Items = rare.Inventory.Items.Replace(rare.Inventory.Find(target.Position)!,
                        rare.Inventory.Find(target.Position)! with { Position = new(InventoryListType.Equipment, 14) })
                }
            };
            That(!ExpertJobCraft.TryPlanExtract(wornChar, resources.ExpertJobs, resources.Items, resources.GoldLimits,
                resources.EpicPieces, extractor.Position.Index, (byte)InventoryListType.Equipment, 14, _ => 0, now, out _, out _),
                "穿戴槽装备不能萃取");
            var rentalChar = rare with
            {
                Inventory = rare.Inventory with
                {
                    Items = rare.Inventory.Items.Replace(rare.Inventory.Find(target.Position)!,
                        rare.Inventory.Find(target.Position)! with { Core = rare.Inventory.Find(target.Position)!.Core with { IsRental = true } })
                }
            };
            That(!Plan(rentalChar, out _), "租赁装备不能萃取");
            var forbiddenChar = rare with
            {
                Inventory = rare.Inventory with
                {
                    Items = rare.Inventory.Items.Replace(rare.Inventory.Find(target.Position)!,
                        rare.Inventory.Find(target.Position)! with { Core = rare.Inventory.Find(target.Position)!.Core with { DisjointForbidden = true } })
                }
            };
            That(!Plan(forbiddenChar, out _), "不可分解标记装备不能萃取");
            var rareTpl = resources.Items.Get(20238);
            foreach (var badTpl in new[]
            {
                rareTpl with { DisjointForbidden = true },
                rareTpl with { PvpFreeEquipment = true },
                rareTpl with { AttachType = "[trade delete]" }
            })
            {
                var customItems = new DfoServer.GameWorld.Items.ItemCatalog(null!,
                    new Dictionary<int, string> { [20238] = "target.equ" },
                    new Dictionary<int, string> { [tool] = "tool.stk" }, 0);
                customItems.PrefillTemplates(new Dictionary<int, DfoServer.GameWorld.Items.ItemTemplate>
                {
                    [20238] = badTpl,
                    [tool] = resources.Items.Get(tool)
                });
                That(!ExpertJobCraft.TryPlanExtract(rare, resources.ExpertJobs, customItems, resources.GoldLimits,
                    resources.EpicPieces, extractor.Position.Index, 0, target.Position.Index, _ => 0, now, out _, out _),
                    "不可分解、决斗免费与[trade delete]模板装备均不能萃取");
            }
        }
        VerifyPrivateStoreRejectedAsync(towns, resources).GetAwaiter().GetResult();
        Console.WriteLine($"PASS {Count - checks} 副职业萃取资格与到期断言");
    }

    static async Task VerifyPrivateStoreRejectedAsync(TownCatalog towns, ItemResources resources)
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-private-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repo = new DfoServer.Persistence.CharacterRepository(Path.Combine(root, "game.db"));
            var owners = new DfoServer.Game.Accounts.AccountOwners();
            using var owner = owners.Acquire("store-disabled", () => { });
            var created = repo.Create(owner, new("StoreUser", towns.Room, towns.InitialReturn)
            {
                Inventory = new([], Gold: 50_000)
            });
            var session = new DfoServer.Game.Session.GameSession(repo, towns, owner);
            session.Select(created.Slot);
            session.MarkReady();
            var board = new ExpertJobStoreBoard();
            var stats = new CharacterStatComputer(new DfoServer.GameWorld.Characters.CharacterCatalog(
                new Dictionary<byte, DfoServer.GameWorld.Characters.CharacterProfile>()));
            var townProjection = new DfoServer.Network.Projection.TownProjection(towns, stats, null, resources.EpicPieces);
            var inventoryProjection = new DfoServer.Network.Projection.Inventory.InventoryProjection(stats, townProjection, resources.EpicPieces);
            using var log = new ServerLog(root);
            var commands = new DfoServer.Network.Protocol.GameCommandRegistry();
            new DfoServer.Network.Handlers.ExpertJobHandler(
                new DfoServer.GameWorld.Quests.QuestCatalog(new Dictionary<int, DfoServer.GameWorld.Quests.StoryQuest>()),
                resources.ExpertJobs, resources.Items, resources.GoldLimits, resources.EpicPieces,
                inventoryProjection, log, stores: board).Register(commands);
            commands.Seal();
            using var output = new MemoryStream();
            using var stop = new CancellationTokenSource();
            var frames = new List<(ushort Opcode, byte[] Body)>();
            await using var sender = new DfoServer.Network.GameConnectionSender(owner, output, stop, 0,
                (_, opcode, _, body, _) => frames.Add((opcode, body.ToArray())));
            var context = new DfoServer.Network.Protocol.GameConnectionContext(
                new(7089, System.Net.IPAddress.Loopback, output, stop), owner, session, sender);

            using var createStream = new MemoryStream();
            using (var writer = new BinaryWriter(createStream))
            {
                writer.Write(0);
                writer.Write((byte)1);
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write((short)9);
                writer.Write(10400);
                writer.Write(1);
                writer.Write(1000u);
            }
            using var enterStream = new MemoryStream();
            using (var writer = new BinaryWriter(enterStream)) writer.Write(created.Id);
            using var buyStream = new MemoryStream();
            using (var writer = new BinaryWriter(buyStream))
            {
                writer.Write(created.Id);
                writer.Write((byte)0);
                writer.Write(10400);
                writer.Write(1);
                writer.Write(1000u);
            }
            byte[] fail19 = DfoServer.Network.Builders.ExpertJobPackets.Fail(19);
            foreach (var (opcode, body) in new (DfoServer.Network.CmdPacketType, byte[])[]
            {
                (DfoServer.Network.CmdPacketType.CREATE_PRIVATE_STORE, createStream.ToArray()),
                (DfoServer.Network.CmdPacketType.ENTER_PRIVATE_STORE, enterStream.ToArray()),
                (DfoServer.Network.CmdPacketType.VERIFY_PRIVATE_STORE_ITEM, []),
                (DfoServer.Network.CmdPacketType.BUY_PRIVATE_STORE_ITEM, buyStream.ToArray())
            })
            {
                frames.Clear();
                await commands.DispatchAsync(context, new DfoServer.Network.Packet(1, (ushort)opcode, body));
                That(frames.Single() is var frame && frame.Opcode == (ushort)opcode && frame.Body.SequenceEqual(fail19) &&
                    !board.TryGetPrivateStore(created.Id, out _),
                    "个人摆摊未完成整笔交易前统一按Fail(19)拒绝且不挂店: " + opcode);
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
    }
}
