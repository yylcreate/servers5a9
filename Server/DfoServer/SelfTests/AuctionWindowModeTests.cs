using static DfoServer.Testing.TestCheck;
using System.Globalization;
using System.Net;
using System.Text.Json;
using DfoServer.Development.Auction;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auction;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Channels;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;

namespace DfoServer;

/// <summary>
/// 拍卖行的**窗口 mode 分流**（搜索 186/187 与「我的拍卖品」188/189/190 的请求首字节）。
///
/// 背景（2026-10-12 实机）：普通拍卖行窗口发 `mode=0`、金币寄售窗口发 `mode=1`，
/// 两个窗口的数据是**两套**（拍卖行挂牌 vs 寄售金币）。原先两条路径都不看 mode、
/// 一律把拍卖行挂牌发回去，客户端就把**我的装备画进了金币寄售的「确认寄售的金币」面板**。
/// 金币寄售接入后：`mode=0` 回实体/Gold价挂牌（含历史实体券），`mode=1` 回余额本金/Cera价挂牌。
/// 先只有装备，再加入旧实体券及同模板的新本金来源；空列表与有数据的金币请求都不消耗探针候选。
///
/// 只在**真实命令表 + 真实会话 + 真实发送队列**上验证：这一层才看得出「谁发的 mode、
/// 服务端回了什么、发出去的字节是什么」，而 mode 回显错一个字节就是把记录灌进另一类窗口。
/// </summary>
internal static class AuctionWindowModeTests
{
    const int SampleTemplate = 10400;
    static readonly Location Room = new(38, 1, 450, 234, 0);

    public static void Run()
    {
        int checks = Count;
        Transport().GetAwaiter().GetResult();
        Console.WriteLine($"PASS {Count - checks} auction window-mode assertions");
    }

    /// <summary>真实链路：命令表派发 186/187/188/189 ⇒ 应答字节、窗口回显、日志与零副作用。</summary>
    static async Task Transport()
    {
        string root = Path.Combine(Path.GetTempPath(), "S5A9-auction-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var owners = new AccountOwners();
            using var owner = owners.Acquire("auction-mode", () => { });
            var repository = new CharacterRepository(path);
            var catalog = new ItemCatalog(null!, null!, null!, 0);
            var pieces = new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]");
            var service = new AuctionService(repository, new AuctionCategoryResolver(catalog), catalog, pieces,
                AuctionPackets.ItemEntrySnapshot, AuctionPackets.ItemCoreFromEntry);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var me = repository.Create(owner, new("ModeTester", Room, null) { Level = 95, Inventory = new([], Gold: 3_000_000) });
            // 两条挂牌：自己的与机器人的都能搜索，188 仍只显示自己的。
            long mine = Seed(path, repository, me.Id, me.Name, 17_000, now);
            long other = Seed(path, repository, null, "拍卖机器人甲", 20_000, now);
            That(mine > 0 && other > mine, "夹具备好两条挂牌：自己的 + 机器人的（缺任一条都会让断言失去意义）");

            var towns = new TownCatalog(new Dictionary<(byte, byte), TownArea>(), Room, Room, new TownDock(0, [], []),
                [], new Dictionary<uint, uint[]>());
            var stats = new CharacterStatComputer(new CharacterCatalog(new Dictionary<byte, CharacterProfile>()));
            var projection = new InventoryProjection(stats, new TownProjection(towns, stats, null, pieces), pieces);
            string logDirectory = Path.Combine(root, "Logs");
            using var log = new ServerLog(logDirectory);
            // 探针默认关闭（`off` 也按页签给默认候选）；第 ④ 组才把「我的拍卖品」换成轮换探针。
            var off = AuctionProbe.Parse("off");
            AuctionProbe myLists = off;
            var handler = new AuctionHandler(catalog, service, projection,
                () => off.NextSearch(), () => off.NextAverage(), panel => myLists.NextMyList(panel), log, new OnlineSessionDirectory());
            var commands = new GameCommandRegistry();
            handler.Register(commands);
            commands.Seal();

            var session = new GameSession(repository, towns, owner);
            session.Select(me.Slot);
            session.MarkReady();
            using var stop = new CancellationTokenSource();
            using var stream = new MemoryStream();
            var sent = new List<(ushort Opcode, byte[] Body, string Action)>();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0,
                (_, opcode, _, body, action) => sent.Add((opcode, body.ToArray(), action)));
            var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), owner, session, sender,
                channel: new ChannelIdentity(7, 10));

            // ① 188（我的上架）mode=0（普通拍卖行窗口）：真发记录，作为「门闸没有误伤正常路径」的对照。
            sent.Clear();
            var replied = await commands.DispatchAsync(context, new Packet(1, 188, [0x00]));
            That(replied == CommandResult.Handled && sent.Count == 1 && sent[0].Opcode == 188 && sent[0].Action == "auction_my_list",
                "188 mode=0 走「我的拍卖品」正常路径：一个应答包，动作名 auction_my_list");
            That(sent[0].Body.Length == 3 + 151 && sent[0].Body[1] == 0x00 && sent[0].Body[2] == 1,
                "★ 188 mode=0 = flag(01) + mode(00) + count(1) + 1×151B（自己的那条挂牌真的发出去了）");
            That(BitConverter.ToInt32(sent[0].Body, 3) == mine, "记录 [0..3] 就是自己那条挂牌的 id");

            // ② 188 mode=1（金币寄售窗口「确认寄售的金币」）：**有在售挂牌也只回空列表**。
            sent.Clear();
            string before = Dump(path);
            await commands.DispatchAsync(context, new Packet(1, 188, [0x01]));
            That(sent.Count == 1 && sent[0].Opcode == 188 && sent[0].Body.SequenceEqual<byte>([0x01, 0x01, 0x00]),
                "★★ 188 mode=1 = flag(01) + mode 回显(01) + count(0)，共 3 字节：金币寄售面板不再被画进拍卖行装备");
            That(sent[0].Action == "auction_my_list_consignment",
                "空列表的动作名区分于 auction_my_list（日志里两条路径可分辨）");
            That(Dump(path) == before, "mode=1 的空列表零写库");

            // ③ 189 mode=1：计数宽度随页签（WORD），空列表因此是 4 字节而不是 3。
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 189, [0x01]));
            That(sent.Count == 1 && sent[0].Opcode == 189 && sent[0].Body.SequenceEqual<byte>([0x01, 0x01, 0x00, 0x00]),
                "189 mode=1 = flag + mode + count(WORD=0)，共 4 字节（头部宽度按页签取，不是写死的 3）");

            // ④ 金币寄售的请求**不消耗**候选：mode=1 之后 mode=0 仍用同一个候选，第二次 mode=0 才轮换。
            myLists = AuctionProbe.Parse("mylist=a21-151,head-only");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [0x01]));
            That(sent[0].Body.Length == 3, "换成轮换探针后，mode=1 仍然是 3 字节空列表");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [0x00]));
            That(sent[0].Body.Length == 3 + 151, "★ mode=1 没有消耗候选：下一次 mode=0 用的还是第一个候选 a21-151");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [0x00]));
            That(sent[0].Body.SequenceEqual<byte>([0x01, 0x00, 0x00]),
                "再点一次才轮到第二个候选 head-only（轮换本身没坏）");

            // ⑤ 186（按道具搜索）mode=0：自己的与机器人的挂牌均可见。
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 186, ItemSearchBody(0x00)));
            That(sent.Count == 1 && sent[0].Opcode == 186 && sent[0].Action == "auction_search_reply",
                "186 mode=0 走真实挂牌读路径");
            That(BitConverter.ToInt32(sent[0].Body, 2) == 2 && BitConverter.ToUInt16(sent[0].Body, 6) == 2 &&
                sent[0].Body.Length == 8 + 2 * 168 && BitConverter.ToInt32(sent[0].Body, 8) == mine &&
                BitConverter.ToInt32(sent[0].Body, 8 + 168) == other,
                "186 搜索同时返回自己的与机器人的挂牌，数量和记录一致");
            That(sent[0].Body[8 + 8] == 7 && sent[0].Body[8 + 168 + 8] == 7 &&
                CharacterName.Encoding.GetString(sent[0].Body, 8 + 21, me.Name.Length) == me.Name &&
                sent[0].Body[8 + 21 + me.Name.Length] == 0,
                "正式186输出卖家姓名与原属大区7，不能误写频道10或角色ID，客户端据此识别自买");

            // ⑥ 186 mode=1（金币寄售窗口的「金币搜索」）：同样只回空列表。
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 186, ItemSearchBody(0x01)));
            That(sent.Count == 1 && sent[0].Opcode == 186 &&
                sent[0].Body.SequenceEqual<byte>([0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]),
                "★★ 186 mode=1 = flag + mode 回显 + total(0) + count(0)，共 8 字节：金币寄售的「金币搜索」不再列出拍卖行装备");
            That(sent[0].Action == "auction_search_consignment_reply", "搜索空列表的动作名区分于 auction_search_reply");

            // ⑦ 187（分类搜索）mode=1 也回空列表；mode=0 的普通分类仍然真发。
            // 分类 40101 即使出现在 mode=0 里也只查金币券，不能把装备算进金币分类。
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 187, CategorySearchBody(0x01)));
            That(sent[0].Opcode == 186 && sent[0].Body.SequenceEqual<byte>([0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]),
                "187 mode=1 与 186 同款空列表（这组没有金币券，不能把装备发明进寄售窗口）");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 187, CategorySearchBody(0x00, 0)));
            That(BitConverter.ToInt32(sent[0].Body, 2) >= 1 && sent[0].Body[1] == 0x00,
                "★ mode=0 的普通分类搜索不受影响（没有把普通拍卖行一起关掉），且 mode 仍回显 0");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 187, CategorySearchBody(0x00)));
            That(sent[0].Body[1] == 0x00 && BitConverter.ToInt32(sent[0].Body, 2) == 0,
                "mode=0 但分类 40101 只检索金币券：装备挂牌不会出现在金币分类里");

            // ⑧ 日志：两条路径分别记账，且金币寄售那条永远带 mode=1。
            log.Flush();
            string jsonl = Path.Combine(logDirectory, "server.jsonl");
            var myListConsignment = Logged(jsonl, "auction_my_list_consignment");
            That(myListConsignment.Count == 3 && myListConsignment.All(entry => entry.GetProperty("Mode").GetInt32() == 1) &&
                myListConsignment.All(entry => entry.GetProperty("Note").GetString()!.Length != 0),
                $"★ 每次 mode=1 的「我的拍卖品」都写 auction_my_list_consignment 并记 mode=1（{myListConsignment.Count} 条）");
            var myList = Logged(jsonl, "auction_my_list");
            That(myList.Count >= 3 && myList.All(entry => entry.GetProperty("Mode").GetInt32() == 0),
                "auction_my_list 只记普通拍卖行窗口（mode=0）——两条路径没有混在一条日志里");
            var searchConsignment = Logged(jsonl, "auction_search_consignment");
            That(searchConsignment.Count == 2 && searchConsignment.All(entry => entry.GetProperty("Mode").GetInt32() == 1),
                $"★ 186/187 的 mode=1 请求写 auction_search_consignment（{searchConsignment.Count} 条，含分类搜索那条）");
            var search = Logged(jsonl, "auction_search");
            That(search.All(entry => entry.GetProperty("Mode").GetInt32() == 0),
                "★ auction_search 只记普通拍卖行窗口（mode=0）：mode=1 的请求在到达探针/读路径之前就分流了");

            // ⑨ 旧实体券仍按Gold价留在mode0，不能仅凭模板转成余额本金/Cera来源。
            // 探针在上面已经轮过，这里换回关闭态，避免下一次 mode=0 撞上 head-only 空记录。
            myLists = AuctionProbe.Parse("off");
            const int goldTicket = 2681725;
            long goldMine = SeedGold(path, repository, me.Id, me.Name, now, goldTicket);
            long goldOther = SeedGold(path, repository, null, "拍卖机器人乙", now, goldTicket);
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [0x01]));
            That(sent.Count == 1 && sent[0].Action == "auction_my_list_consignment" &&
                sent[0].Body.SequenceEqual<byte>([1, 1, 0]),
                "188 mode=1 不收历史实体券：即使模板是金币面额，未寄售本金时仍回3B空表");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [0x00]));
            That(sent[0].Body.Length == 3 + 2 * 151 && sent[0].Body[1] == 0x00 && sent[0].Body[2] == 2 &&
                BitConverter.ToInt32(sent[0].Body, 3) == mine && BitConverter.ToInt32(sent[0].Body, 3 + 151) == goldMine,
                "188 mode=0 保留装备及自己的旧实体券，两条151B记录按挂牌ID排序");
            sent.Clear();
            var goldSearch = ItemSearchBody(0x01, goldTicket);
            await commands.DispatchAsync(context, new Packet(1, 186, goldSearch));
            That(sent[0].Action == "auction_search_consignment_reply" &&
                sent[0].Body.SequenceEqual<byte>([1, 1, 0, 0, 0, 0, 0, 0]),
                "186 mode=1 不把两份旧Gold价实体券发进Cera金市");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 186, ItemSearchBody(0, goldTicket)));
            That(sent[0].Action == "auction_search_reply" && sent[0].Body[1] == 0 &&
                BitConverter.ToInt32(sent[0].Body, 2) == 2 && BitConverter.ToUInt16(sent[0].Body, 6) == 2 &&
                sent[0].Body.Length == 8 + 2 * 168 && BitConverter.ToInt32(sent[0].Body, 8) == goldMine &&
                BitConverter.ToInt32(sent[0].Body, 8 + 168) == goldOther && BitConverter.ToInt32(sent[0].Body, 8 + 13) == 800_000,
                "186 mode=0 保留自己和机器人的旧实体券及原800000 Gold价，仍按168B记录输出");
            That(BodyContains(sent[0].Body, goldTicket) && !BodyContains(sent[0].Body, SampleTemplate),
                "普通窗口的金币券搜索记录保留原模板，不混入装备模板");
            That(goldOther > goldMine, "机器人金币券挂牌已写入，搜索才有可返回的一行");

            // ⑩ 同模板通过正式上架事务产生新本金，窗口隔离须同时看来源与价币种。
            var expected = session.Selected!;
            var principalPlan = service.PlanRegister(expected, new(1, 0, 0, goldTicket, 1, -1, 200, 0, 12), now);
            That(principalPlan.Options is not null, "无实体券的当前角色可规划余额本金寄售");
            var principalCommit = session.RegisterListing(service, expected, principalPlan.Options!);
            long principalMine = Query(path, "SELECT max(listing_id) FROM auction_listings");
            That(principalCommit.Listing.Error == AuctionRegisterError.None &&
                session.Selected!.Inventory.Gold == 1_990_000 && session.Selected.Inventory.Items.IsEmpty &&
                Query(path, $"SELECT count(*) FROM auction_listings WHERE listing_id={principalMine} AND custody_source=1 AND price_currency=1") == 1,
                "正式Session提交扣100万本金及1万押金，新行保存余额来源/Cera，未铸造或扣实体券");
            using var otherOwner = owners.Acquire("auction-mode-other", () => { });
            var principalSeller = repository.Create(otherOwner, new("ModeSeller", Room, null)
                { Level = 95, Inventory = new([], Gold: 3_000_000) });
            var otherPlan = service.PlanRegister(principalSeller, new(1, 0, 0, goldTicket, 1, -1, 300, 0, 12), now);
            That(otherPlan.Options is not null &&
                service.Register(otherOwner, principalSeller, otherPlan.Options!).Error == AuctionRegisterError.None,
                "另一账号也通过真实注册事务形成300 Cera本金挂牌");
            long principalOther = Query(path, "SELECT max(listing_id) FROM auction_listings");
            before = Dump(path);
            myLists = AuctionProbe.Parse("mylist=a21-151,head-only");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [1]));
            That(sent[0].Action == "auction_my_list_consignment" && sent[0].Body.Length == 3 + 151 &&
                sent[0].Body[1] == 1 && sent[0].Body[2] == 1 && BitConverter.ToInt32(sent[0].Body, 3) == principalMine,
                "188 mode=1 仅显示本人的新本金行，既不混入旧实体券也不显示他人的本金");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [0]));
            That(sent[0].Body.Length == 3 + 2 * 151 && sent[0].Body[1] == 0 && sent[0].Body[2] == 2 &&
                BitConverter.ToInt32(sent[0].Body, 3) == mine && BitConverter.ToInt32(sent[0].Body, 3 + 151) == goldMine,
                "有数据的mode1仍不消耗候选：下一次mode0保留装备和旧实体券，新本金不混入Gold窗口");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 188, [0]));
            That(sent[0].Body.SequenceEqual<byte>([1, 0, 0]), "有数据金市请求之后，第二次mode0才轮到head-only");
            myLists = AuctionProbe.Parse("off");
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 186, goldSearch));
            That(sent[0].Action == "auction_search_consignment_reply" && sent[0].Body[1] == 1 &&
                BitConverter.ToInt32(sent[0].Body, 2) == 2 && BitConverter.ToUInt16(sent[0].Body, 6) == 2 &&
                sent[0].Body.Length == 8 + 2 * 168 && BitConverter.ToInt32(sent[0].Body, 8) == principalMine &&
                BitConverter.ToInt32(sent[0].Body, 8 + 168) == principalOther &&
                BitConverter.ToInt32(sent[0].Body, 8 + 13) == 200 && BitConverter.ToInt32(sent[0].Body, 8 + 168 + 13) == 300,
                "186 mode1同模板只返回两笔新本金/Cera价，168B布局及200/300价格不被旧800000 Gold污染");
            That(BodyContains(sent[0].Body, goldTicket) && !BodyContains(sent[0].Body, SampleTemplate),
                "新本金投影仍用金币面额模板，不混入装备");
            foreach (byte mode in new byte[] { 0, 1 })
            {
                sent.Clear();
                await commands.DispatchAsync(context, new Packet(1, 187, CategorySearchBody(mode)));
                long first = mode == 0 ? goldMine : principalMine;
                long second = mode == 0 ? goldOther : principalOther;
                That(sent[0].Opcode == 186 && sent[0].Body[1] == mode && sent[0].Body.Length == 8 + 2 * 168 &&
                    BitConverter.ToInt32(sent[0].Body, 2) == 2 && BitConverter.ToUInt16(sent[0].Body, 6) == 2 &&
                    BitConverter.ToInt32(sent[0].Body, 8) == first && BitConverter.ToInt32(sent[0].Body, 8 + 168) == second,
                    "187金币分类按窗口隔离旧实体/Gold价与新本金/Cera价，记录布局和mode回显均保留");
            }
            That(Dump(path) == before, "有新旧同模板来源时，列表与两种搜索仍整库零写入");

            // 关键词候选首项没有挂牌时，后续命中的模板仍要返回；重复候选不能复制记录。
            before = Dump(path);
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 186, ItemSearchBody(0, 999_999, SampleTemplate, SampleTemplate, goldTicket)));
            That(BitConverter.ToInt32(sent[0].Body, 2) == 4 && BitConverter.ToUInt16(sent[0].Body, 6) == 4,
                "186 匹配全部模板候选并去重，普通窗口保留装备和旧实体券，排除同模板新本金");
            var truncated = ItemSearchBody(0, SampleTemplate);
            truncated[7] = 2;
            foreach (var invalid in new[] { truncated, ItemSearchBody(0, 0), ItemSearchBody(0, -1), new byte[9], new byte[10] })
            {
                sent.Clear();
                await commands.DispatchAsync(context, new Packet(1, 186, invalid));
                That(sent.Count == 1 && BitConverter.ToInt32(sent[0].Body, 2) == 0 && sent[0].Body.Length == 8,
                    "截断、非法或空候选返回空列表，不退回全表或只用首个候选");
            }
            sent.Clear();
            await commands.DispatchAsync(context, new Packet(1, 186,
                ItemSearchBody(0, Enumerable.Range(1, 254).Append(SampleTemplate).ToArray())));
            That(BitConverter.ToInt32(sent[0].Body, 2) == 2 && Dump(path) == before,
                "186 的255个候选上限完整解析，后续模板命中且搜索零写库");
        }
        finally
        {
            TestFiles.DeleteDirectory(root, recursive: true);
        }
    }

    /// <summary>186：mode、偏移、强化范围、候选数量、分类、连续模板候选。</summary>
    static byte[] ItemSearchBody(byte mode, params int[] templates)
    {
        if (templates.Length == 0)
            templates = [SampleTemplate];
        var body = new byte[10 + templates.Length * sizeof(int)];
        body[0] = mode;
        body[6] = 31;
        body[7] = checked((byte)templates.Length);
        for (int index = 0; index < templates.Length; index++)
            BitConverter.GetBytes(templates[index]).CopyTo(body, 10 + index * sizeof(int));
        return body;
    }

    /// <summary>187（按分类搜索）请求体：20 字节，mode + 分类 id @5（其余为实机样本的固定位）。</summary>
    static byte[] CategorySearchBody(byte mode, int categoryId = 40101)
    {
        var body = new byte[20];
        body[0] = mode;
        body[5] = (byte)categoryId;
        body[6] = (byte)(categoryId >> 8);
        body[7] = 0x07;
        body[9] = 0x1F;
        body[19] = 0x08;
        return body;
    }

    /// <summary>插入一条挂牌并返回 listing_id（真实批量插入入口，不经业务上架）。</summary>
    static bool BodyContains(byte[] body, int value)
    {
        var needle = BitConverter.GetBytes(value);
        for (int index = 0; index <= body.Length - needle.Length; index++)
        {
            if (body.AsSpan(index, needle.Length).SequenceEqual(needle))
                return true;
        }
        return false;
    }

    static long SeedGold(string path, CharacterRepository repository, long? sellerId, string sellerName, long now, int itemId)
    {
        var core = new ItemCore(itemId, ItemKind.Material, 1);
        repository.InsertListings([new(sellerId, sellerName, itemId, (byte)ItemKind.Material, 1,
            AuctionPackets.ItemEntrySnapshot(core), 700_000, 800_000, now, now + 86_400)]);
        return Query(path, "SELECT max(listing_id) FROM auction_listings");
    }

    static long Seed(string path, CharacterRepository repository, long? sellerId, string sellerName, int buyout, long now)
    {
        var core = new ItemCore(SampleTemplate, ItemKind.Equipment, 1_000_000 + (int)(sellerId ?? 0)) { Attr = 2, Durability = 45 };
        repository.InsertListings([new(sellerId, sellerName, SampleTemplate, (byte)ItemKind.Equipment, 1,
            AuctionPackets.ItemEntrySnapshot(core), buyout - 1_000, buyout, now, now + 86_400)]);
        return Query(path, "SELECT max(listing_id) FROM auction_listings");
    }

    /// <summary>整库逐表 dump：任何一个字节的变化都会让「零副作用」断言失败。</summary>
    static string Dump(string path)
    {
        using var db = Open(path);
        using var command = db.CreateCommand();
        var tables = new List<string>();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                tables.Add(reader.GetString(0));
        var rows = new List<object>();
        foreach (string table in tables)
        {
            command.CommandText = "SELECT * FROM [" + table + "] ORDER BY rowid";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add(new { Table = table, Values = Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue).ToArray() });
        }
        return JsonSerializer.Serialize(rows);
    }

    static long Query(string path, string sql)
    {
        using var db = Open(path);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            ForeignKeys = true
        }.ToString());
        db.Open();
        return db;
    }

    /// <summary>读回服务器日志里某一类记录（真实 jsonl 行，共享读写打开）。</summary>
    static List<JsonElement> Logged(string path, string kind)
    {
        var details = new List<JsonElement>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.GetProperty("Kind").GetString() == kind)
                details.Add(document.RootElement.GetProperty("Detail").Clone());
        }
        return details;
    }
}
