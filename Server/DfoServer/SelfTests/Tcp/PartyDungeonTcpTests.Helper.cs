using System.Buffers.Binary;
using System.Text;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Management;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static async Task RunHelperHellAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "helper-hell"), resources: resources, gm: true);
        await fixture.StartAsync();
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "infinite-fatigue off", out _), "轮换TCP使用正常疲劳");
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort,
            "support-profile wangfugui,guangbing,nen-emperor entry entry entry", out string supportReply) &&
            supportReply.StartsWith("OK ", StringComparison.Ordinal), "真实GM启用一奶、光兵及念皇三人名单");
        const uint initial = 291100308;
        var area = resources.Towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            resources.Towns.DungeonMaps[world].Options.Any(option => option.DungeonId == initial));
        var selection = resources.Towns.DungeonMaps[area.DungeonWorldMap!.Value];
        var done = area.Quests.Concat(area.AnyQuests.Take(1)).Concat(selection.HellQuests).ToHashSet();
        var bounds = area.Map(done).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new Location(area.Town, area.Area, (ushort)(bounds.X + bounds.Width / 2), (ushort)(bounds.Y + bounds.Height / 2));
        using var group = new Coop(fixture, resources, "helperhell", position, done.ToArray(), 95, 1, tickets: 90);
        var peer = group.Peers[0]; group.Join();
        peer.Send(870, Encoding.ASCII.GetBytes($"95_HELPER_CAPS/1 {new string('d', 32)} {peer.Id}"));
        var caps = Drain(peer);
        That(caps.Length == 1 && caps[0] is { Kind: 0, Opcode: 1709 } &&
            Notice(caps[0].Body).Title == "95_HELPER_CAPS/1" &&
            Notice(caps[0].Body).Text.Split('|') is ["1", var capNonce, var capCharacter, _, "hell,cargo"] &&
            capNonce == new string('d', 32) && capCharacter == peer.Id.ToString(),
            "只有主动870精确探测收到能力回执，不进入聊天或加载资产");
        peer.Send(870, Encoding.ASCII.GetBytes($"95_HELPER_CAPS/1 {new string('d', 32)} {peer.Id + 1}"));
        That(Drain(peer).Length == 0, "错误角色能力探测静默拒绝");
        Set(true, 'a');
        peer.Send(17, Chat($"#95-helper/1 {new string('b', 32)} {peer.Id + 1} hell 0"));
        That(!Drain(peer).Any(p => p.Opcode is 12 or 1709), "错误角色命令不改设置、不广播或伪造回执");
        group.Open(); peer.Send(16, Coop.Selection(initial, 0, 4, true));
        var initialPackets = group.All();
        That(!initialPackets[0].Any(p => p.Opcode == 0x7FF0 && p.Body.Length == 96), "首次普通深渊入场不下发柱旁落点");
        group.ReadEntry(initialPackets);
        var companions = CompanionRows(group.Map);
        That(companions.Length == 3 && companions.Any(id => id is >= 36901 and <= 36925) &&
            companions.Any(id => id is >= 9600 and <= 9628) && companions.Any(id => id is >= 20903 and <= 20905),
            "真实首个29冻结三个专用模板，念皇采用完整稀有套装变体");
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "support-companions off", out _),
            "首轮已发布后修改GM名单，轮换仍应保留原三人快照");
        group.Load();
        That(Tickets() == 60, "首次正常入场只扣一份30张门票");
        string cargoNonce = new('e', 32);
        long ticketsBeforeCargo = Tickets();
        peer.Send(17, Chat($"#95-helper/1 {cargoNonce} {peer.Id} cargo 1"));
        var cargoPackets = Drain(peer);
        int listIndex = Array.FindIndex(cargoPackets, p => p is { Kind: 0, Opcode: 13, Body: [2, ..] });
        int receiptIndex = Array.FindIndex(cargoPackets, p => p is { Kind: 0, Opcode: 1709 });
        That(listIndex >= 0 && receiptIndex > listIndex && U16(cargoPackets[listIndex].Body, 1) > 0 &&
            Notice(cargoPackets[receiptIndex].Body) is { Title: "95_HELPER_CARGO/1" } cargoNotice &&
            cargoNotice.Text.Split('|') is ["1", var cargoId, var cargoCharacter, _, "ok", "1"] &&
            cargoId == cargoNonce && cargoCharacter == peer.Id.ToString() && Tickets() == ticketsBeforeCargo && !cargoPackets.Any(p => p.Opcode == 12),
            "副本助手个人金库先完整真实容量清单再成功回执，门票不动且机器消息不广播");
        peer.Send(17, Chat($"#95-helper/1 {new string('f', 32)} {peer.Id} cargo 2"));
        var missingAccount = Drain(peer);
        That(!missingAccount.Any(p => p.Opcode == 13) && missingAccount.Single(p => p.Opcode == 1709) is { } missingReceipt &&
            Notice(missingReceipt.Body).Text.Split('|') is ["1", _, _, _, "rejected", "2"],
            "未购买账号仓库不伪造容量或成功");
        var catalog = SelfTestCatalogs.Dungeons(resources.Archive);
        var maze = catalog.Get((int)initial).Mazes.Single(row => row.SourceOrdinal == group.Information[7]);
        var path = QuestStoryRouteTests.Path(maze.StaticTopology, new(group.Map[0], group.Map[1]), maze.HellParty!.Room);
        That(path.Length > 1, "首次仍须正常走到柱子房");
        foreach (var next in path.Skip(1)) { group.Clear(); group.Move((byte)next.X, (byte)next.Y); group.Load(); }
        var target = path[^2];
        string before = fixture.Snapshot();
        var blocked = group.Move((byte)target.X, (byte)target.Y, expect: false)[0];
        That(blocked.Any(p => p is { Kind: 1, Opcode: 45, Body: [0, 19, 0] }) && !blocked.Any(p => p.Opcode is 27 or 28 or 29) &&
            fixture.Snapshot() == before, "未清波次走门拒绝，保持旧图、门票及疲劳");
        uint previous = initial;
        for (int rotation = 0; rotation < 2; rotation++)
        {
            group.Clear();
            var oldKeys = Enumerable.Range(0, group.Map[18]).Select(i => U16(group.Map, 19 + i * 22 + 6)).ToHashSet();
            long fatigue = Fatigue();
            var rows = group.Move((byte)target.X, (byte)target.Y, expect: false);
            var packets = rows[0];
            int ack = Array.FindIndex(packets, p => p is { Kind: 1, Opcode: 45, Body: [1] });
            int scene = Array.FindIndex(packets, p => p is { Kind: 0, Opcode: 27 });
            int info = Array.FindIndex(packets, p => p is { Kind: 0, Opcode: 28 });
            int start = Array.FindIndex(packets, p => p is { Kind: 0, Opcode: 29 });
            That(ack >= 0 && scene > ack && info > scene && start > info &&
                packets.Count(p => p is { Kind: 0, Opcode: 29 }) == 1, "真实45依次确认、重建27场景、28地下城、29首图，只有一次加载");
            int landing = Array.FindIndex(packets, p => p is { Kind: 0, Opcode: 0x7FF0, Body.Length: 96 });
            That(landing > info && landing < start && packets[landing].Body.AsSpan(0, 4).SequenceEqual("MAI4"u8) &&
                U32(packets[landing].Body, 8) == U32(packets[info].Body) &&
                U32(packets[landing].Body, 12) == U32(packets[start].Body, 14) &&
                U32(packets[landing].Body, 16) == U32(packets[start].Body, 3) &&
                U32(packets[landing].Body, 80) == 1 && U32(packets[landing].Body, 92) == 0,
                "轮换MAI4在28后29前，严格绑定同一地下城/地图/seed并指定地面落点");
            group.ReadEntry(rows);
            That(CompanionRows(group.Map).Length == 0, "连续轮换29不重复投放原三名专用支援兵");
            uint nextDungeon = U32(group.Information);
            var nextMaze = catalog.Get((int)nextDungeon).Mazes.Single(row => row.SourceOrdinal == group.Information[7]);
            var landingRoom = SelfTestCatalogs.Rooms(resources.Archive).Get(new("map",
                new(group.Map[0], group.Map[1]), checked((int)U32(group.Map, 14)), nextMaze.HellPartyPath!), requirePassiveDefinitions: false);
            byte exits = nextMaze.GreedGrid.Cells![group.Map[1] * nextMaze.Width + group.Map[0]].Index;
            That(landingRoom.HelperDoorLandings.Any(door => (door.Exit & exits) != 0 &&
                door.Point.X == U32(packets[landing].Body, 84) && door.Point.Y == U32(packets[landing].Body, 88)),
                "真实网络MAI4携带连通出口门内侧坐标，不沿用柱子点");
            That(nextDungeon != previous && selection.Options.Any(row => row.DungeonId == nextDungeon) &&
                nextMaze.HellParty is { } hell && group.Map[0] == hell.Room.X && group.Map[1] == hell.Room.Y &&
                U32(group.Map, 14) == hell.MapId && group.Information[4] == 4 && group.Map[7] == 1,
                "目标为同地区另一真实柱子图，固定首次难度且直接加载柱子房");
            That(Enumerable.Range(0, group.Map[18]).All(i => !oldKeys.Contains(U16(group.Map, 19 + i * 22 + 6))) &&
                Tickets() == 30 - rotation * 30 && Fatigue() == fatigue, "新实例演员key独立，入场扣一次票，加载完成前不扣房间疲劳");
            group.Load();
            That(Fatigue() == fatigue - 1, "完整加载37后沿普通链只扣一次房间疲劳");
            peer.Send(37, new byte[8]); Drain(peer);
            That(Fatigue() == fatigue - 1, "重复加载不重复扣疲劳或发奖");
            previous = nextDungeon;
            var pillar = nextMaze.HellParty!.Room;
            target = (nextMaze.StaticTopology.Links ?? []).Select(link => link.First == pillar ? (DungeonPoint?)link.Second :
                link.Second == pillar ? link.First : null).First(point => point is not null)!.Value;
        }
        group.Clear(); before = fixture.Snapshot();
        var exhausted = group.Move((byte)target.X, (byte)target.Y, expect: false)[0];
        That(exhausted.Any(p => p is { Kind: 1, Opcode: 45, Body: [0, 19, 0] }) &&
            !exhausted.Any(p => p.Opcode is 27 or 28 or 29) && fixture.Snapshot() == before,
            "票不足留在当前房间，不加载、不额外扣费、不降级成普通过门");
        Set(false, 'c');
        var ordinary = group.Move((byte)target.X, (byte)target.Y, expect: false)[0];
        That(ordinary.Any(p => p is { Kind: 1, Opcode: 45, Body: [1] }) && ordinary.Any(p => p is { Kind: 0, Opcode: 29 }) &&
            !ordinary.Any(p => p.Opcode is 27 or 28), "明确关闭后恢复普通过门，无总暂停恢复模式");
        That(!ordinary.Any(p => p.Opcode == 0x7FF0 && p.Body.Length == 96), "同一轮换实例后续普通过门不重放首房落点");

        long Tickets() => Convert.ToInt64(fixture.Query("SELECT coalesce(sum(json_extract(item_core,'$.Value')),0) FROM character_inventory_items WHERE character_id=$p0 AND json_extract(item_core,'$.ItemId')=3330", peer.Id)[0][0]);
        static uint[] CompanionRows(byte[] map) => Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
            .Where(at => map[at + 21] == 1).Select(at => U32(map, at + 8))
            .Where(id => id is >= 9600 and <= 9628 or >= 20903 and <= 20905 or >= 36901 and <= 36925).ToArray();
        long Fatigue() => Convert.ToInt64(fixture.Query("SELECT remaining FROM character_fatigue WHERE character_id=$p0", peer.Id)[0][0]);
        void Set(bool enabled, char nonceCharacter)
        {
            string nonce = new(nonceCharacter, 32);
            peer.Send(17, Chat($"#95-helper/1 {nonce} {peer.Id} hell {(enabled ? 1 : 0)}"));
            var replies = Drain(peer);
            That(!replies.Any(p => p.Opcode == 12) && replies.Count(p => p is { Kind: 0, Opcode: 1709 }) == 1,
                "机器命令只回当前连接，不进入普通聊天或广播");
            var body = replies.Single(p => p.Opcode == 1709).Body;
            int titleLength = checked((int)U32(body));
            int textLength = checked((int)U32(body, 4 + titleLength));
            string text = Encoding.UTF8.GetString(body, 8 + titleLength, textLength);
            var fields = text.Split('|');
            That(Encoding.UTF8.GetString(body, 4, titleLength) == "95_HELPER/1" && fields.Length == 6 &&
                fields[0] == "1" && fields[1] == nonce && fields[2] == peer.Id.ToString() && long.Parse(fields[3]) > 0 &&
                fields[4] == "ok" && fields[5] == (enabled ? "1" : "0"), "真实聊天Handler返回匹配nonce、角色、epoch和明确开关");
        }
        static byte[] Chat(string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text); byte[] body = new byte[11 + bytes.Length]; body[0] = 3;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(7), (uint)bytes.Length); bytes.CopyTo(body, 11); return body;
        }
        static (string Title, string Text) Notice(byte[] body)
        {
            int length = checked((int)U32(body));
            return (Encoding.UTF8.GetString(body, 4, length),
                Encoding.UTF8.GetString(body, 8 + length, checked((int)U32(body, 4 + length))));
        }
    }
}
