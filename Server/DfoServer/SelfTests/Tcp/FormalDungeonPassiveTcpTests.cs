using System.Buffers.Binary;
using System.Text;
using DfoServer.Development.Dungeons;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FormalDungeonTcpTests
{
    public static async Task RunPassiveAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        DungeonPassiveDropTests.RunResources(resources);
        var dungeons = SelfTestCatalogs.Dungeons(resources.Archive);
        var maze = dungeons.Get(3).Mazes.Single(row => row.ConnectsQuest(3145));
        var start = maze.MapSpecification!.Single(map => map.Position == maze.Starts.Single());
        if (!SelfTestCatalogs.Rooms(resources.Archive).Get(start).SpecialObjects.Any(parent => parent.Children.Any(child => child.Kind == "[item]")))
        {
            Console.WriteLine("SKIP 3145入口特殊树TCP：当前PVF的3145入口未声明item测试树；继续执行格兰迪建筑物掉宝TCP回归");
        }
        else
        {
            int before = Count;
            await using var fixture = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DungeonEntryProbeMode.Disabled },
                Path.Combine(root, "dungeon-passive-items"), resources: resources);
            await fixture.StartAsync();
            using var peer = Open(fixture);
            peer.Create("PassiveTcp");
            peer.Select();
            EntryTown(peer);
            byte[] map = Enter(peer);
            int at = 19 + map[18] * 22, count = map[at];
            That(map.Length == at + 4 + 21 * count && map[^1] == 255,
                "生产Runtime入房按21B物品列表发布，演员和三字节尾部完整保留");
            That(Convert.ToInt32(fixture.Query("SELECT count(*) FROM character_dungeon_passive_pickups WHERE character_id=$p0", peer.Id)[0][0]) == 0,
                "真实入房不保存特殊物品生成记录，只有成功拾取才写回执");
            var keys = new HashSet<uint>();
            for (int index = 0; index < count; index++)
            {
                int offset = at + 1 + index * 21;
                uint key = U32(map, offset + 1);
                That(keys.Add(key) && U16(map, offset + 18) == 0 && map[offset + 20] == 0,
                    "特殊物品地面key、可见性和尾部绑定实际入房数据");
                byte[] pickup = new byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(pickup, key);
                peer.Send(43, pickup);
                peer.Expect(1, 43, [0, 19, 0]);
            }
            Load(peer);
            int picked = 0;
            for (int index = 0; index < count; index++)
            {
                int offset = at + 1 + index * 21;
                uint key = U32(map, offset + 1), item = U32(map, offset + 5);
                byte[] pickup = new byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(pickup, key);
                peer.Send(43, pickup);
                var notice = peer.Expect(0, 39).Body;
                That(U32(notice, 0) == key && notice.Length == (item == 0 ? 55 : 19), "无需伪造树死亡报告即可拾取原入房物品");
                peer.Expect(0, 14);
                peer.Expect(1, 43, [1]);
                peer.Send(43, pickup);
                peer.Expect(1, 43, [0, 19, 0]);
                peer.Barrier();
                That(Convert.ToInt32(fixture.Query("SELECT count(*) FROM character_dungeon_passive_pickups WHERE character_id=$p0", peer.Id)[0][0]) == 0,
                    "真实TCP同key重复拾取由当前实例缓存拒绝，不新增SQL临时回执");
                picked++;
            }
            That(Convert.ToInt32(fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts WHERE character_id=$p0", peer.Id)[0][0]) == 0,
                "特殊树入房与拾取不制造战斗死亡或经验来源");
            Console.WriteLine($"PASS {Count - before} 特殊物品真实TCP断言；入房{count}件，拾取{picked}件（未操作客户端）");
        }
        await RunGrandinePassiveAsync(source, root, resources);
    }

    static async Task RunGrandinePassiveAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var dungeons = SelfTestCatalogs.Dungeons(resources.Archive);
        if (!dungeons.ContainsDungeon(104)) return;
        var grandine = dungeons.Get(104);
        if (grandine.Mazes.Count == 0 ||
            grandine.Mazes[0].MapSpecification?.SingleOrDefault(row => row.Id == 42003) is not { } room42003)
            return;
        var rooms = SelfTestCatalogs.Rooms(resources.Archive);
        var roomObjects = rooms.Get(room42003).SpecialObjects;
        int expectedStones = roomObjects.Count(parent => parent.Children.Any(child => child.Kind == "[item]"));
        if (expectedStones == 0) return;

        int before = Count;
        await using var fixture = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DungeonEntryProbeMode.Disabled },
            Path.Combine(root, "grandine-passive-items"), resources: resources);
        await fixture.StartAsync();

        var area = resources.Towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            resources.Towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 104 && option.QuestId == -1));
        var done = area.Quests.Concat(area.AnyQuests.Take(1)).ToHashSet();
        done.UnionWith(area.Map(done).DungeonGates.Where(gate => gate.Conditions.Length == 0).SelectMany(gate => gate.Quests));
        var bounds = area.Map(done).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new Location(area.Town, area.Area, checked((ushort)(bounds.X + bounds.Width / 2)),
            checked((ushort)(bounds.Y + bounds.Height / 2)));
        Character created;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var candidate = CharacterCreation.Prepare("GrandineMag", resources.Characters.Get(0), position, position, resources.Learning.Get);
            var learning = SkillPointLedger.Synchronize(0, 0, 85, candidate.InitialLearning with
                { Experience = resources.Growth.GetLevelStartExperience(85) }, resources.Learning);
            created = new CharacterRepository(fixture.Database).Create(owner, candidate with
            {
                Level = 85, AcceptedStoryLevel = 85, CompletedQuests = done.ToArray(), InitialLearning = learning
            });
        }

        using var peer = Open(fixture);
        peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);
        string helperNonce = new('a', 32);
        peer.Send(870, Encoding.ASCII.GetBytes($"95_HELPER_CAPS/2 {helperNonce} {peer.Id}"));
        var capNotice = Notice(peer.Expect(0, 1709).Body);
        That(capNotice.Title == "95_HELPER_CAPS/2" &&
            capNotice.Text.Split('|') is ["1", var capN, var capId, _, var capList] &&
            capN == helperNonce && capId == peer.Id.ToString() && capList.Split(',').Contains("direct-bag/1"),
            "格兰迪TCP会话确认支持助手直入包能力(95_HELPER_CAPS/2 -> direct-bag/1)");
        peer.Send(17, Chat($"#95-helper/1 {helperNonce} {peer.Id} pickup 1"));
        var pickupNotice = Notice(peer.Expect(0, 1709).Body);
        That(pickupNotice.Title == "95_HELPER_PICKUP/1" &&
            pickupNotice.Text.Split('|') is ["1", var pickN, var pickId, _, "ok", "1"] &&
            pickN == helperNonce && pickId == peer.Id.ToString(),
            "格兰迪TCP会话成功开启助手直入包(HelperDirectPickupEnabled=true)");
        int bossStones = rooms.Get(grandine.Mazes[0].MapSpecification!.Single(row => row.Id == 42009)).SpecialObjects
            .Count(parent => parent.Children.Any(child => child.Kind == "[item]"));
        int picked = 0;
        for (int attempt = 0; attempt < 10 && picked == 0; attempt++)
        {
            SelectMap(peer, incompleteHellQuest: HasIncompleteHellQuest(resources, created));
            byte[] request = Selection(0);
            BinaryPrimitives.WriteUInt32LittleEndian(request, 104);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16), 0);
            peer.Send(16, request);
            var entered = peer.Expect(0, 28).Body;
            byte[] map = peer.Expect(0, 29).Body;
            That(entered.Length == 36 && U32(entered, 0) == 104 && U32(map, 14) == 42001,
                "格兰迪发电站普通16入场先进入42001起点房");

            foreach (var step in new (byte X, byte Y, uint ExpectedMap)[] { (1, 0, 42002), (2, 0, 42003) })
            {
                Load(peer, fatigue: false);
                peer.Expect(0, 36);
                ClearRoomMonsters(peer, map);
                byte[] move = new byte[100];
                move[0] = step.X;
                move[1] = step.Y;
                peer.Send(45, move);
                peer.Expect(1, 45, [1]);
                map = peer.Expect(0, 29).Body;
                That(U32(map, 14) == step.ExpectedMap, $"CMD 45过房进入格兰迪房间 {step.ExpectedMap}");
            }

            picked += CheckAndPickupRoom(fixture, peer, created.Slot, map, expectedStones, 42003);
            foreach (var step in new (byte X, byte Y, uint ExpectedMap)[]
                { (2, 1, 42005), (2, 2, 42007), (3, 2, 42008), (3, 1, 42009) })
            {
                ClearRoomMonsters(peer, map);
                byte[] move = new byte[100];
                move[0] = step.X;
                move[1] = step.Y;
                peer.Send(45, move);
                peer.Expect(1, 45, [1]);
                map = peer.Expect(0, 29).Body;
                That(U32(map, 14) == step.ExpectedMap, $"CMD 45过房进入格兰迪房间 {step.ExpectedMap}");
                if (step.ExpectedMap != 42009)
                {
                    Load(peer, fatigue: false);
                    peer.Expect(0, 36);
                }
            }
            picked += CheckAndPickupRoom(fixture, peer, created.Slot, map, bossStones, 42009);
            if (picked == 0)
            {
                peer.Send(42);
                peer.Expect(1, 42, [1]);
                peer.SendBarrier();
                while (peer.Read() is not { Kind: 1, Opcode: 1347 }) { }
            }
        }
        peer.Barrier();
        int magtoniumCount = ReadMagtonium(fixture, created.Slot);
        That(picked > 0 && magtoniumCount >= picked &&
            Convert.ToInt32(fixture.Query("SELECT count(*) FROM character_dungeon_passive_pickups WHERE character_id=$p0", peer.Id)[0][0]) == 0,
            "开启助手直入包后格兰迪建筑物CMD 43拾取真实入库魔刹石数量一致且不写入临时回执表");
        Console.WriteLine($"PASS {Count - before} 格兰迪发电站建筑物掉宝与CMD 43拾取TCP断言（拾取魔刹石x{picked}, 库存总计x{magtoniumCount}）");

        static int ReadMagtonium(TcpTestFixture fixture, ushort slot)
        {
            using var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { });
            var reloaded = new CharacterRepository(fixture.Database).LoadCharacter(owner, slot);
            return reloaded.Inventory.Items.Where(item => item.Core.ItemId == 3341).Sum(item => item.Core.Count);
        }

        static int CheckAndPickupRoom(TcpTestFixture fixture, TcpPeer peer, ushort slot, byte[] roomMap, int maxStones, uint mapId)
        {
            int at = 19 + roomMap[18] * 22, count = roomMap[at];
            That(count <= maxStones && roomMap.Length == at + 4 + 21 * count && roomMap[^1] == 255,
                $"格兰迪{mapId}房间NOTI 29 21B掉落条目数量({count}<={maxStones})与三字节尾部完整");
            var keys = new HashSet<uint>();
            for (int index = 0; index < count; index++)
            {
                int offset = at + 1 + index * 21;
                uint key = U32(roomMap, offset + 1), item = U32(roomMap, offset + 5), amount = U32(roomMap, offset + 9);
                That(roomMap[offset] < maxStones && keys.Add(key) && item == 3341 && amount == 1 &&
                    U16(roomMap, offset + 18) == 0 && roomMap[offset + 20] == 0,
                    $"非item建筑物16145跳过后格兰迪{mapId}掉落关联槽({roomMap[offset]}<{maxStones})与魔刹石3341字段有效");
                byte[] earlyPickup = new byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(earlyPickup, key);
                peer.Send(43, earlyPickup);
                peer.Expect(1, 43, [0, 19, 0]);
            }

            Load(peer, fatigue: false);
            peer.Expect(0, 36);
            peer.Barrier();
            int beforeRoom = ReadMagtonium(fixture, slot);
            int roomPicked = 0;
            for (int index = 0; index < count; index++)
            {
                int offset = at + 1 + index * 21;
                uint key = U32(roomMap, offset + 1);
                byte[] pickup = new byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(pickup, key);
                peer.Send(43, pickup);
                var notice = peer.Expect(0, 39).Body;
                That(U32(notice, 0) == key && notice.Length == 19, "格兰迪魔刹石CMD 43无需伪造建筑死亡报告即可拾取入包");
                peer.Expect(0, 14);
                peer.Expect(1, 43, [1]);
                peer.Send(43, pickup);
                peer.Expect(1, 43, [0, 19, 0]);
                roomPicked++;
            }
            peer.Barrier();
            int afterRoom = ReadMagtonium(fixture, slot);
            That(afterRoom - beforeRoom == roomPicked,
                $"开启助手直入包状态下格兰迪{mapId}房间PassiveOrigin魔刹石仅经CMD 43精准入包({afterRoom - beforeRoom}=={roomPicked})");
            return roomPicked;
        }

        static void ClearRoomMonsters(TcpPeer peer, byte[] roomMap)
        {
            for (int index = 0; index < roomMap[18]; index++)
            {
                int at = 19 + 22 * index;
                if (roomMap[at + 13] > 3 || roomMap[at + 21] != 0) continue;
                ushort key = U16(roomMap, at + 6);
                peer.Send(39, Death(key, peer.Id, roomMap[at + 12]));
                var death = peer.Expect(0, 38).Body;
                That(U16(death, 0) == key, "清房前置死亡通知绑定实际怪物");
                peer.SendBarrier();
                while (peer.Read() is not { Kind: 1, Opcode: 1347 }) { }
            }
            peer.Barrier();
        }

        static byte[] Chat(string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            byte[] body = new byte[11 + bytes.Length];
            body[0] = 3;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(7), (uint)bytes.Length);
            bytes.CopyTo(body, 11);
            return body;
        }

        static (string Title, string Text) Notice(byte[] body)
        {
            int length = checked((int)U32(body));
            return (Encoding.UTF8.GetString(body, 4, length),
                Encoding.UTF8.GetString(body, 8 + length, checked((int)U32(body, 4 + length))));
        }
    }
}
