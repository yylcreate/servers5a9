using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class RevisedBeastTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.UtcNow);
        await using var f = new TcpTestFixture(source with { DevelopmentDungeonEntryProbe = DfoServer.Development.Dungeons.DungeonEntryProbeMode.Disabled }, Path.Combine(root, "revised-beast"), resources: resources, clock: clock);
        const string account = "beast-tcp";
        const string leaderAccount = "beast-tcp-lead";
        const string teammateAccount = "beast-tcp-teammate";
        Character[] roles;
        using (var owner = new AccountOwners().Acquire(account, () => { }))
        {
            var repository = new CharacterRepository(f.Database, resources.Quests);
            roles = Enumerable.Range(0, 4).Select(index =>
            {
                byte level = index == 1 ? (byte)95 : index == 2 ? (byte)89 : (byte)90;
                var seed = CharacterCreation.Prepare("BeastTcp" + (char)('A' + index), resources.Characters.Get(0),
                    resources.Towns.Room, resources.Towns.InitialReturn, resources.Learning.Get);
                var role = repository.Create(owner, seed with
                {
                    Level = level, AcceptedStoryLevel = level, CompletedQuests = index == 3 ? [] : [5927],
                    ActiveMainQuests = index == 1 ? [new(0, 5970, 0) { AcceptanceId = Guid.NewGuid() }] : [],
                    InitialLearning = SkillPointLedger.Synchronize(0, 0, level, seed.InitialLearning with
                        { Experience = resources.Growth.GetLevelStartExperience(level) }, resources.Learning)
                });
                var inventory = new InventoryService(resources.ItemResources.Items, resources.ItemResources.GoldLimits,
                    resources.ItemResources.EpicPieces);
                return InventoryService.Commit(repository, owner, role, inventory.Grant(role, [new(10303752, 20)]));
            }).ToArray();
        }
        var partyLeader = PreparePartyCharacter(leaderAccount, "BeastLead");
        var teammate = PreparePartyCharacter(teammateAccount, "BeastMate");
        const string defeatLeaderAccount = "beast-tcp-fail-lead";
        const string defeatMateAccount = "beast-tcp-fail-mate";
        var defeatLeader = PreparePartyCharacter(defeatLeaderAccount, "BeastFailA");
        var defeatMate = PreparePartyCharacter(defeatMateAccount, "BeastFailB");

        Character PreparePartyCharacter(string partyAccount, string name)
        {
            using var owner = new AccountOwners().Acquire(partyAccount, () => { });
            var repository = new CharacterRepository(f.Database, resources.Quests);
            var seed = CharacterCreation.Prepare(name, resources.Characters.Get(0),
                resources.Towns.Room, resources.Towns.InitialReturn, resources.Learning.Get);
            var character = repository.Create(owner, seed with
            {
                Level = 90, AcceptedStoryLevel = 90, CompletedQuests = [5927],
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 90, seed.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(90) }, resources.Learning)
            });
            var inventory = new InventoryService(resources.ItemResources.Items, resources.ItemResources.GoldLimits,
                resources.ItemResources.EpicPieces);
            return InventoryService.Commit(repository, owner, character, inventory.Grant(character, [new(10303752, 20)]));
        }
        await f.StartAsync();
        foreach (var role in roles.Skip(2))
        {
            string before = f.Snapshot("SELECT * FROM characters WHERE id=$p0", role.Id);
            using var peer = Open(f, account, gamePort: ChannelTcpTests.Endpoints(f)[49], channelNumber: 49);
            peer.Send(8, [255, 255, 2]); // 原生首次名册确认只消费请求，不重复下发登录名册。
            peer.Send(4, Build(writer => writer.Write(role.Slot)));
            peer.Expect(1, 4, [0, 96, 0]);
            // 拒绝后仍在选角阶段，使用该阶段可用的只读名册请求核对连接。
            peer.Send(8, [255, 255, 2]);
            peer.Expect(0, 2);
            That(f.Snapshot("SELECT * FROM characters WHERE id=$p0", role.Id) == before,
                "89级已完成5927及90级未完成5927均拒绝选角，连接继续且完整角色不变");
        }
        foreach (var role in roles.Take(2))
        {
            string ReturnSnapshot() => f.Snapshot("SELECT return_town,return_area,return_x,return_y,return_direction FROM characters WHERE id=$p0", role.Id);
            string ordinaryReturn = ReturnSnapshot();
            using (var peer = Open(f, account, gamePort: ChannelTcpTests.Endpoints(f)[49], channelNumber: 49))
            {
                That(peer.LoginEndpoint[3] == 40, "魔兽49号入口登录投影真实type40");
                peer.Select(role.Slot, prepared: true, nativeSwitch: true);
                peer.Barrier();
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[38L, 1L]] && ReturnSnapshot() == ordinaryReturn,
                    "魔兽选角进入共享赛丽亚房间38/1，完整普通返回地区保持不变");
                var done = new HashSet<int> { 5927 };
                var street = ChannelAreaLanding.DecideArea(resources.Towns, 51, 1, 95, done).Spot!;
                // bottom发送空body1426，沿真实频道出房规则解析落点，不用普通36模拟出房。
                peer.Travel(51, 1, street.X, street.Y, 38, 1, bottom: true);
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[51L, 1L]] && ReturnSnapshot() == ordinaryReturn,
                    "1426以23/24直达魔兽街道51/1，不覆盖普通返回地区");
                var waiting = resources.Towns.Entrance(street, new Location(51, 2, 0, 0), done)!;
                peer.Travel(51, 2, waiting.X, waiting.Y, 51, 1);
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[51L, 2L]] && ReturnSnapshot() == ordinaryReturn,
                    "进入魔兽候战区51/2仍保留完整普通返回地区");
                string active = f.Snapshot("SELECT * FROM character_active_main_quests WHERE character_id=$p0", role.Id);
                peer.Send(15, new byte[4]);
                peer.Expect(1, 15, [1]);
                peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 1]);
                peer.Expect(0, 1444, [0,0,0,0,0,0,0,0,2,4,2,4]);
                byte[] selection = peer.Expect(0, 27).Body;
                int dungeon = RevisedBeastSelection.DailyDungeon(f.UtcNow);
                That(selection.Length == 46 && selection[41] == 1 && U32(selection, 42) == dungeon,
                    "真实选图只发布业务日唯一魔兽图");
                byte[] entry = new byte[25];
                BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)dungeon);
                entry[4] = checked((byte)role.Slot); entry[9] = entry[10] = 255;
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(16), role.Slot == 0 ? 0u : 5970u);
                peer.Send(16, entry);
                peer.Expect(0, 1444, [1,0,0,0,1,0,0,0,2,4,2,4]);
                var info = peer.Expect(0, 28).Body;
                That(U32(info) == dungeon && info[4] == role.Slot, "0和5970上下文均进入真实对应难度实例");
                var map = peer.Expect(0, 29).Body;
                // 正式装配在入场后发布实际记次，任务记录不得因兼容入口被改写。
                peer.Barrier(packet => That(packet.Opcode is 1444 or 14 or 36 or 550,
                    $"入场仅接收费用和次数投影，实际{packet.Opcode}: {Convert.ToHexString(packet.Body)}"));
                That(f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=5335", role.Id)
                    is [[1L, 1L]], "五图入场提交共享5335账本");
                That(f.Snapshot("SELECT * FROM character_active_main_quests WHERE character_id=$p0", role.Id) == active,
                    "5970接取身份与材料进度不因入图被清除或自动完成");
                // 合成击杀走真实TCP死亡、阶段奖励及终局提交，结果菜单不能借普通翻牌资格。
                peer.Send(72, [1, 1]); peer.Barrier();
                That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id=$p0", role.Id) is [[0L]],
                    "未终局不能借选择其他地下城产生奖励或退场");
                FormalDungeonTcpTests.Load(peer); peer.Barrier();
                var move = new byte[100]; move[0] = 1;
                peer.Send(45, move);
                map = PartyDungeonTcpTests.Drain(peer).Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
                FormalDungeonTcpTests.Load(peer); peer.Barrier();
                var beast = SelfTestCatalogs.Rooms(resources.Archive).RevisedBeastEncounter(checked((byte)role.Slot))!;
                var bosses = Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                    .OrderBy(at => U32(map, at + 8) == beast.AnneId ? 0 : 1).ToArray();
                That(bosses.Length == 2, "改版遭遇房同时部署两名领主");
                foreach (int at in bosses)
                {
                    peer.Send(39, FormalDungeonTcpTests.Death(U16(map, at + 6), peer.Id, map[at + 12]));
                    bool anne = U32(map, at + 8) == beast.AnneId;
                    if (anne) peer.Expect(1, 39, [0,0,0,map[at + 6],map[at + 7]]);
                    else
                    {
                        var death = peer.Expect(0, 38).Body;
                        That(U16(death) == U16(map, at + 6), "领主真实死亡广播保持对象键");
                    }
                    int results = 0, announcements = 0;
                    peer.Barrier(packet =>
                    {
                        That(packet.Opcode is 14 or 502 or 1409 or 1410 or 1444, "魔兽死亡只发布资产、阶段/终局、公告及次数");
                        if (packet.Opcode == 1409) results++;
                        if (packet.Opcode == 502)
                        {
                            RaidClearAnnouncementTests.CheckChat(packet.Body, "魔兽完整讨伐");
                            announcements++;
                        }
                    });
                    That(results == (anne ? 0 : 1), "仅歇罗死亡发布一次终局结果");
                    That(announcements == (anne ? 0 : 1), "阶段击杀不公告，完整成功仅公告一次");
                }
                That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id=$p0", role.Id) is [[1L]],
                    "真实双领主死亡提交专用终局");
                string settled = f.Snapshot();
                byte option = role.Slot == 0 ? (byte)1 : (byte)2;
                peer.Send(72, [2, option]); peer.Expect(1, 72, [1, 2, option]); peer.Barrier();
                That(f.Snapshot() == settled, "结果焦点请求只确认菜单，不退场或再次发奖");
                peer.Send(72, [1, option]); peer.Expect(1, 72, [1, 1, option]);
                if (option == 1)
                {
                    peer.Expect(1, 15, [1]);
                    peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 1]);
                    peer.Expect(0, 1444, [1,0,0,0,1,0,0,0,1,3,1,3]);
                    selection = peer.Expect(0, 27).Body;
                    That(selection.Length == 46 && selection[41] == 1 && U32(selection, 42) == dungeon,
                        "选择其他地下城发布完整魔兽选图与真实入场/领奖次数");
                    peer.Barrier();
                    peer.Send(72, [1, 1]); peer.Barrier();
                    That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id=$p0", role.Id) is [[1L]],
                        "重复旧结果请求不能再次退场、扣次或发奖");
                    peer.Send(132); peer.Expect(1, 132, [1]);
                }
                peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 0]);
                if (option == 1)
                    That(U16(peer.Expect(0, 23).Body) == peer.Id, "取消重选同步本人候场区位置");
                peer.Expect(0, 24);
                if (option == 2) peer.Expect(0, 21);
                if (option == 2) peer.Expect(0, 356);
                peer.Barrier();
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[51L, 2L]] && ReturnSnapshot() == ordinaryReturn,
                    "副本退场恢复魔兽候场区并保留普通返回地区，仍可继续使用频道");
            }
            using var ordinary = Open(f, account);
            ordinary.Select(role.Slot, prepared: true, nativeSwitch: true);
            ordinary.Barrier();
            That(f.Query("SELECT town,area FROM characters WHERE id=$p0", role.Id) is [[38L, 1L]] && ReturnSnapshot() == ordinaryReturn,
                "离开魔兽频道回普通共享房间及原返回地区，不复用51号快照");
        }

        VerifyParty(leaderAccount, partyLeader, teammateAccount, teammate, defeat: false);
        VerifyParty(defeatLeaderAccount, defeatLeader, defeatMateAccount, defeatMate, defeat: true);

        void VerifyParty(string leaderAccount, Character leaderRole, string teammateAccount, Character mateRole, bool defeat)
        {
            int beastPort = ChannelTcpTests.Endpoints(f)[49];
            using var leader = Open(f, leaderAccount, gamePort: beastPort, channelNumber: 49);
            using var member = Open(f, teammateAccount, gamePort: beastPort, channelNumber: 49);
            leader.Select(leaderRole.Slot, prepared: true, nativeSwitch: true);
            member.Select(mateRole.Slot, prepared: true, nativeSwitch: true);
            var peers = new[] { leader, member };
            var completed = new HashSet<int> { 5927 };
            var partyStreet = ChannelAreaLanding.DecideArea(resources.Towns, 51, 1, 90, completed).Spot!;
            var partyWaiting = resources.Towns.Entrance(partyStreet, new Location(51, 2, 0, 0), completed)!;
            foreach (var player in peers)
            {
                player.Send(1426);
                PartyDungeonTcpTests.Drain(player);
                player.Send(36, Area(51, 2, partyWaiting.X, partyWaiting.Y, 51, 1));
                foreach (var other in peers) PartyDungeonTcpTests.Drain(other);
                That(f.Query("SELECT town,area FROM characters WHERE id=$p0", player.Id) is [[51L, 2L]], "队伍成员通过实际移动进入候场");
            }
            for (int index = 0; index < peers.Length; index++)
            {
                peers[index].Send(2, Build(writer =>
                {
                    writer.Write((byte)5);
                    writer.Write(0x0100007fu);
                    writer.Write(0x0100007fu);
                    writer.Write(checked((ushort)(30000 + index)));
                    writer.Write(512u);
                }));
                PartyDungeonTcpTests.Drain(peers[index]);
            }
            leader.Send(10, Invite(member.Id, true));
            That(PartyDungeonTcpTests.Drain(leader).Any(packet => packet is { Kind: 1, Opcode: 10, Body: [1] }) &&
                PartyDungeonTcpTests.Drain(member).Any(packet => packet is { Kind: 0, Opcode: 7 }), "魔兽候场可真实邀请同频道队员");
            member.Send(11, Invite(leader.Id, false));
            foreach (var player in new[] { member, leader })
                That(PartyDungeonTcpTests.Drain(player).Any(packet => packet is { Kind: 0, Opcode: 9 }), "两个账号收到正式队伍名册");
            int partyDungeon = RevisedBeastSelection.DailyDungeon(f.UtcNow);
            leader.Send(15, new byte[4]);
            foreach (var player in peers)
            {
                var packets = PartyDungeonTcpTests.Drain(player);
                That(packets.Any(packet => packet is { Kind: 0, Opcode: 27, Body.Length: 46 } &&
                    packet.Body[41] == 1 && U32(packet.Body, 42) == partyDungeon) &&
                    packets.Any(packet => packet is { Kind: 0, Opcode: 1444 }), "全队收到魔兽选图和各自的真实次数");
            }
            var partyEntry = new byte[25];
            BinaryPrimitives.WriteUInt32LittleEndian(partyEntry, (uint)partyDungeon);
            partyEntry[9] = 255;
            partyEntry[10] = 255;
            leader.Send(16, partyEntry);
            foreach (var player in peers)
            {
                var packets = PartyDungeonTcpTests.Drain(player);
                That(packets.Any(packet => packet is { Kind: 0, Opcode: 28 } && U32(packet.Body) == partyDungeon) &&
                    packets.Any(packet => packet is { Kind: 0, Opcode: 29 }) &&
                    packets.Any(packet => packet is { Kind: 0, Opcode: 1444 }), "队长确认后全队收到场景和扣次");
            }
            That(f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=5335", leader.Id)
                is [[1L, 1L]] && f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=5335", member.Id)
                is [[1L, 1L]], "两名队员各自只扣一次");

            LoadParty();
            var nextRoom = new byte[100];
            nextRoom[0] = 1;
            leader.Send(45, nextRoom);
            var leaderMap = PartyDungeonTcpTests.Drain(leader).Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
            var memberMap = PartyDungeonTcpTests.Drain(member).Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
            Bytes(leaderMap, memberMap, "两名队员使用相同的正式遭遇和对象编号");
            LoadParty();
            var rules = SelfTestCatalogs.Rooms(resources.Archive).RevisedBeastEncounter(0);
            foreach (int targetId in defeat ? new[] { rules.AnneId } : [rules.AnneId, rules.HierroId])
            {
                int actor = Enumerable.Range(0, leaderMap[18]).Select(index => 19 + index * 22)
                    .Single(start => U32(leaderMap, start + 8) == targetId);
                ushort key = U16(leaderMap, actor + 6);
                byte[] report = FormalDungeonTcpTests.Death(key, leader.Id, leaderMap[actor + 12]);
                leader.Send(39, report);
                foreach (var player in peers)
                {
                    if (targetId == rules.AnneId)
                        player.Expect(1, 39, [0, 0, 0, (byte)key, (byte)(key >> 8)]);
                    var packets = new List<WirePacket>();
                    player.Barrier(packets.Add);
                    if (targetId == rules.AnneId)
                        That(packets.Count(packet => packet is { Kind: 0, Opcode: 1410 }) == 1 &&
                            packets.All(packet => packet.Opcode != 1409), "第一阶段分别提交并投影真实的队员奖励");
                    else
                        That(packets.Count(packet => packet is { Kind: 0, Opcode: 1409 }) == 1,
                            "最后击杀向两个账号各发布一次终局");
                }
                string settled = f.Snapshot();
                member.Send(39, report);
                foreach (var player in new[] { member, leader })
                    player.Barrier(packet => That(packet.Opcode is not (1409 or 1410), "另一队员重放同一次击杀不重复发奖"));
                That(f.Snapshot() == settled, "重复击杀不改变持久化账本");
            }
            if (defeat)
            {
                foreach (var player in peers)
                {
                    player.Send(40, [0x74, 0, 4, 1, 0, 0]);
                    That(PartyDungeonTcpTests.Drain(player).Any(packet => packet is { Kind: 0, Opcode: 32 }),
                        "收到队员死亡，进入复活等待");
                }
                PartyDungeonTcpTests.Drain(leader);
                clock.Advance(1 + (int)Math.Ceiling(rules.CoinTimeoutMilliseconds / 1000.0));
                foreach (var player in peers)
                {
                    var packets = PartyDungeonTcpTests.Drain(player);
                    That(packets.Count(packet => packet is { Kind: 0, Opcode: 1409 }) == 1,
                        "第一阶段已完成时，全队复活期限届满应各收一份魔兽失败结算");
                    That(f.Query("SELECT success,awarded FROM character_revised_beast_rewards WHERE character_id=$p0", player.Id)
                        is [[0L, 0L]], "全队失败各有终局凭据且不发成功奖励");
                }
            }
            else
            {
                foreach (var player in peers)
                    That(f.Query("SELECT count(*) FROM character_revised_beast_rewards WHERE character_id=$p0", player.Id)
                        is [[1L]], "每名成员都拥有自己的终局回执");
            }
            leader.Send(72, [1, 2]);
            foreach (var player in peers)
            {
                var packets = PartyDungeonTcpTests.Drain(player);
                That(packets.Any(packet => packet is { Kind: 1, Opcode: 72, Body: [1, 1, 2] }) &&
                    f.Query("SELECT town,area FROM characters WHERE id=$p0", player.Id) is [[51L, 2L]],
                    "队长从结果页返回时确认两人退场并恢复候战区");
            }

            void LoadParty()
            {
                leader.Send(37, new byte[8]);
                That(PartyDungeonTcpTests.Drain(leader).All(packet => packet is not { Kind: 0, Opcode: 30 }),
                    "共享房间等待另一名队员加载");
                member.Send(37, new byte[8]);
                foreach (var player in new[] { member, leader })
                    That(PartyDungeonTcpTests.Drain(player).Any(packet => packet is { Kind: 0, Opcode: 30 }),
                        "两人加载确认后共同释放共享房间");
            }
        }

        static byte[] Invite(ushort id, bool request) => Build(writer =>
        {
            writer.Write(id);
            writer.Write((byte)0);
            writer.Write(0u);
            if (request) writer.Write(new byte[6]);
        });
    }
}
