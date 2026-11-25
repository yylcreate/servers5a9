using System.Buffers.Binary;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Skills;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FormalDungeonTcpTests
{
    public static async Task RunOperationHopeAsync(ServerOptions source,string root,TcpTestResources resources)
    {
        OperationHopeSessionTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources);
        await using var f = new TcpTestFixture(source,Path.Combine(root,"operation-hope"),gm:true,resources:resources);
        var dungeons = SelfTestCatalogs.Dungeons(resources.Archive);
        var rooms = SelfTestCatalogs.Rooms(resources.Archive);
        var hope = OperationHopeCatalog.Load(resources.Archive,dungeons,resources.Quests,rooms);
        var area = resources.Towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            resources.Towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 8523));
        var done = area.Quests.Concat(area.AnyQuests.Take(1)).ToHashSet();
        done.UnionWith(resources.Towns.DungeonMaps[area.DungeonWorldMap!.Value].Options
            .Where(option => option.DungeonId == 8523 && option.QuestId > 0 && !option.InProgress).Select(option => option.QuestId));
        done.UnionWith(area.Map(done).DungeonGates.Where(gate => gate.Conditions.Length == 0).SelectMany(gate => gate.Quests));
        // 已开放两条主线通路的独立角色；希望领奖不得清掉黑市阶段或区域准入完成位。
        done.UnionWith([5936,6045,6115,6201,6301]);
        var bounds = area.Map(done).DungeonGates.First(gate => gate.Conditions.Length == 0 && gate.Quests.All(done.Contains)).Bounds;
        var position = new Location(area.Town,area.Area,checked((ushort)(bounds.X+bounds.Width/2)),checked((ushort)(bounds.Y+bounds.Height/2)));
        const string account = "hope-tcp";
        Character created;
        short potion;
        using (var owner = new AccountOwners().Acquire(account,() => {}))
        {
            var seed = CharacterCreation.Prepare("HopeTcp",resources.Characters.Get(0),position,position,resources.Learning.Get);
            var repository = new CharacterRepository(f.Database,resources.Quests);
            created = repository.Create(owner,seed with { Level=95,AcceptedStoryLevel=95,
                Inventory = seed.Inventory with { Items = seed.Inventory.Items.Add(new(0, new(InventoryListType.Main, 3),
                    InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(400360000)) with { Durability = 25 })) },
                CompletedQuests=done.ToArray(),InitialLearning=SkillPointLedger.Synchronize(0,0,95,seed.InitialLearning with
                    {Experience=resources.Growth.GetLevelStartExperience(95)},resources.Learning) });
            var service = new InventoryService(resources.ItemResources.Items,resources.ItemResources.GoldLimits,resources.ItemResources.EpicPieces);
            created = InventoryService.Commit(repository,owner,created,service.Grant(created,[new(2600014,1)]));
            potion = created.Inventory.Items.Single(row => row.Core.ItemId == 2600014).Position.Index;
        }
        // 独立夹具预置当日哈林日常已领，避免自动重新分配6115掩盖“最后活动槽”边界。
        f.Sql("UPDATE characters SET quest_cycle_day=$p0 WHERE id=$p1; " +
            "UPDATE character_completed_quests SET daily_period=$p0 WHERE character_id=$p1 AND quest_id=6115",
            DfoServer.Game.Quests.QuestCycle.Day(f.UtcNow),created.Id);
        var admissionRoles = new List<(string Account,ushort Id)>();
        for (int i = 0; i < 2; i++)
        {
            string admissionAccount = "hope-admission-"+i;
            using var owner = new AccountOwners().Acquire(admissionAccount,()=>{});
            var seed = CharacterCreation.Prepare("HopeGate"+i,resources.Characters.Get(0),position,position,resources.Learning.Get);
            var repository = new CharacterRepository(f.Database,resources.Quests);
            var role = repository.Create(owner,seed with { Level=95,AcceptedStoryLevel=95,CompletedQuests=done.ToArray(),
                InitialLearning=SkillPointLedger.Synchronize(0,0,95,seed.InitialLearning with
                    {Experience=resources.Growth.GetLevelStartExperience(95)},resources.Learning) });
            if (i == 1) f.Sql("UPDATE character_fatigue SET used=maximum-3,remaining=3 WHERE character_id=$p0",role.Id);
            admissionRoles.Add((admissionAccount,role.Id));
        }
        var countRoles = new List<(string Account,ushort Id)>();
        foreach (string tag in new[] { "s5", "p1", "p2", "rt" })
        {
            string acc = "hope-" + tag;
            using var owner = new AccountOwners().Acquire(acc, () => { });
            var seed = CharacterCreation.Prepare("Hope" + tag, resources.Characters.Get(0), position, position, resources.Learning.Get);
            var repository = new CharacterRepository(f.Database, resources.Quests);
            var role = repository.Create(owner, seed with
            {
                Level = 95, AcceptedStoryLevel = 95, CompletedQuests = done.ToArray(),
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 95, seed.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning)
            });
            countRoles.Add((acc, role.Id));
        }
        await f.StartAsync(startupTimeout: TimeSpan.FromMinutes(3));
        That(DfoServer.Network.Management.DevelopmentGmClient.TryExecute(f.Options.GmPort,"infinite-fatigue off",out var mode) &&
            mode == "OK {\"infiniteFatigue\":false}","显式关闭默认开发无限疲劳，验证真实扣费");
        var entry = new byte[25];BinaryPrimitives.WriteUInt32LittleEndian(entry,8523);entry[4]=hope.Difficulty;entry[9]=255;entry[10]=255;
        {
            // 0至3及恢复扣费矩阵由Session覆盖；socket只验证代表性拒绝、取消和真实非零队伍槽。
            string State(ushort id) => f.Snapshot("SELECT * FROM characters WHERE id=$p0",id)+
                f.Snapshot("SELECT * FROM character_fatigue WHERE character_id=$p0",id)+
                f.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0",id)+
                f.Snapshot("SELECT * FROM character_dungeon_incount WHERE character_id=$p0",id)+
                f.Snapshot("SELECT * FROM character_active_main_quests WHERE character_id=$p0 ORDER BY slot",id);
            using (var solo = Open(f,admissionRoles[1].Account))
            {
                solo.Select(prepared:true,resumeTown:true,room:false);
                solo.Barrier();
                string before = State(solo.Id);
                solo.Send(1598,[]);solo.Expect(1,1598,[1,0,0,0,0]);
                solo.Send(1598,[]);solo.Expect(1,1598,[1,0,0,0,0]);
                solo.Send(15,Build(w=>w.Write((uint)8523)));solo.Expect(1,15,[1]);
                QuestLifecycleTcpTests.DrainNotifications(solo);
                solo.Send(16,entry);
                var rejected = PartyDungeonTcpTests.Drain(solo);
                That(rejected.Any(packet=>packet is {Kind:1,Opcode:16} && packet.Body.SequenceEqual(new byte[]{0,22,0,0})) &&
                    rejected.All(packet=>packet.Opcode is not (28 or 29)) && State(solo.Id) == before,
                    "希望3疲劳真实1598/15/16返回完整错误22，不接任务、不扣费或次数、不发送地图");
                solo.Send(132);solo.Expect(1,132,[1]);
                var soloReturned = PartyDungeonTcpTests.Drain(solo);
                That(soloReturned.Any(packet=>packet is {Kind:0,Opcode:24}) && soloReturned.All(packet=>packet.Opcode is not (28 or 29)),
                    "疲劳拒绝后取消选图仍沿原城镇返回通知恢复");
                solo.Send(1598,[]);solo.Expect(1,1598,[1,0,0,0,0]);solo.Barrier();
            }

            // 新连接清除单人冻结的迷宫，避免随机路线与随后队长的共享选择冲突。
            using var low = Open(f,admissionRoles[1].Account);
            low.Select(prepared:true,resumeTown:true,room:false);
            using var leader = Open(f,admissionRoles[0].Account);
            leader.Select(prepared:true,resumeTown:true,room:false);
            PartyDungeonTcpTests.Drain(leader);PartyDungeonTcpTests.Drain(low);
            foreach (var member in new[] {leader,low})
            {
                member.Send(2,Build(w=>{w.Write((byte)5);w.Write(0x0100007fu);w.Write(0x0100007fu);
                    w.Write((ushort)(31000+(ReferenceEquals(member,leader)?0:1)));w.Write(512u);}));
                PartyDungeonTcpTests.Drain(member);
            }
            leader.Send(10,Build(w=>{w.Write(low.Id);w.Write((byte)0);w.Write(0u);w.Write(new byte[6]);}));
            PartyDungeonTcpTests.Drain(leader);PartyDungeonTcpTests.Drain(low);
            low.Send(11,Build(w=>{w.Write(leader.Id);w.Write((byte)0);w.Write(0u);}));
            var joinedLow = PartyDungeonTcpTests.Drain(low);
            var joinedLeader = PartyDungeonTcpTests.Drain(leader);
            That(joinedLow.Any(packet=>packet is {Kind:0,Opcode:9}) && joinedLeader.Any(packet=>packet is {Kind:0,Opcode:9}),
                "低疲劳角色通过真实邀请成为希望队伍非零槽成员");
            leader.Send(1598,[]);leader.Expect(1,1598,[1,0,0,0,0]);
            leader.Send(15,Build(w=>w.Write((uint)8523)));
            // 组队15先退出城镇可见域，再返回应答；按原屏障收齐双方投影，不假定ACK是首包。
            foreach (var selected in new[] { PartyDungeonTcpTests.Drain(leader), PartyDungeonTcpTests.Drain(low) })
                That(selected.Count(packet=>packet is {Kind:1,Opcode:15}) == 1 &&
                    selected.Any(packet=>packet is {Kind:1,Opcode:15,Body:[1]}) &&
                    selected.All(packet=>packet.Opcode is not (28 or 29)),
                    "组队希望选图双方各收到唯一完整成功ACK15，正式入场前不发送地图");
            string partyBefore = State(leader.Id)+State(low.Id);
            leader.Send(16,entry);
            var leaderRejected = PartyDungeonTcpTests.Drain(leader);
            var lowRejected = PartyDungeonTcpTests.Drain(low);
            That(leaderRejected.Any(packet=>packet is {Kind:1,Opcode:16} && packet.Body.SequenceEqual(new byte[]{0,22,0,1})) &&
                leaderRejected.Concat(lowRejected).All(packet=>packet.Opcode is not (28 or 29)) &&
                State(leader.Id)+State(low.Id) == partyBefore,
                "组队希望疲劳拒绝携带真实成员槽1，全队不扣费、不接任务、不安装地图");
            leader.Send(132);leader.Expect(1,132,[1]);
            var leaderReturned = PartyDungeonTcpTests.Drain(leader);
            var lowReturned = PartyDungeonTcpTests.Drain(low);
            That(leaderReturned.Any(packet=>packet is {Kind:0,Opcode:24}) && lowReturned.Any(packet=>packet is {Kind:0,Opcode:24}),
                "希望组队低疲劳拒绝后队长取消恢复双方城镇上下文");
            leader.Send(1598,[]);leader.Expect(1,1598,[1,0,0,0,0]);
            PartyDungeonTcpTests.Drain(leader);PartyDungeonTcpTests.Drain(low);
        }
        using var failedPeer = Open(f,account);
        var peer = failedPeer;
        peer.Select(prepared:true);peer.Barrier();
        peer.Send(237,Build(w=>{w.Write(potion);w.Write(2600014);w.Write((byte)0);w.Write(area.Town);w.Write(area.Area);
            w.Write(position.X);w.Write(position.Y);w.Write((byte)5);}));
        That(peer.Expect(1,237).Body[0]==1,"真实传送道具进入满足6170的希望城镇");
        for(int read=0;read<16 && peer.Read() is not {Kind:0,Opcode:24};read++) {}
        QuestLifecycleTcpTests.DrainNotifications(peer);
        long fatigueBefore=(long)f.Query("SELECT remaining FROM character_fatigue WHERE character_id=$p0",created.Id)[0][0];
        long activeBefore=(long)f.Query("SELECT count(*) FROM character_active_main_quests WHERE character_id=$p0",created.Id)[0][0];
        peer.Send(1598,[]);peer.Expect(1,1598,[1,0,0,0,0]);
        peer.Send(1598,[]);peer.Expect(1,1598,[1,0,0,0,0]);
        That((long)f.Query("SELECT count(*) FROM character_active_main_quests WHERE character_id=$p0",created.Id)[0][0]==activeBefore,
            "选择阶段仅准备实例，尚未新增希望任务");
        peer.Send(15,Build(w=>w.Write((uint)8523)));peer.Expect(1,15,[1]);
        peer.Expect(0,3,[1,(byte)peer.Id,(byte)(peer.Id>>8),1]);QuestLifecycleTcpTests.DrainNotifications(peer);
        string CountState() => f.Snapshot("SELECT * FROM character_dungeon_incount WHERE character_id=$p0 ORDER BY dungeon",created.Id);
        string initialCounts = CountState();
        string initialAttempt = f.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0",created.Id);
        f.Sql("CREATE TRIGGER hope_tcp_entry_fail AFTER INSERT ON character_active_main_quests WHEN NEW.quest_id BETWEEN 6171 AND 6179 BEGIN SELECT RAISE(ABORT,'hope entry rollback'); END");
        peer.Send(16,entry); peer.Closed();
        That(CountState() == initialCounts && f.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0",created.Id) == initialAttempt &&
            (long)f.Query("SELECT remaining FROM character_fatigue WHERE character_id=$p0",created.Id)[0][0] == fatigueBefore &&
            (long)f.Query("SELECT count(*) FROM character_active_main_quests WHERE character_id=$p0",created.Id)[0][0] == activeBefore,
            "真实ServerApplication装配的希望SQL失败无成功帧，次数/疲劳/尝试号/任务整笔回滚");
        f.Sql("DROP TRIGGER hope_tcp_entry_fail");
        using var retryPeer = Open(f,account); peer = retryPeer;
        // 换频道式重连保留已成功传送的真实城镇快照；普通名册选角会回个人房间。
        peer.Select(prepared:true,resumeTown:true,room:false); peer.Barrier();
        That(f.Query("SELECT count(*) FROM character_active_main_quests WHERE character_id=$p0",created.Id) is [[0L]],
            "希望单任务回归在入场前没有其它活动任务");
        peer.Send(1598,[]);peer.Expect(1,1598,[1,0,0,0,0]);
        peer.Send(15,Build(w=>w.Write((uint)8523)));peer.Expect(1,15,[1]);
        peer.Expect(0,3,[1,(byte)peer.Id,(byte)(peer.Id>>8),1]);QuestLifecycleTcpTests.DrainNotifications(peer);
        peer.Send(16,entry);
        var assigned=peer.Expect(1,31).Body;
        ushort quest=U16(assigned,1);
        That(assigned[0]==1 && hope.Missions.ContainsKey(quest),"1598后16提交原生31希望任务");
        var info=peer.Expect(0,28).Body;int ordinal=info[7];var maze=hope.Mazes[ordinal];
        byte[] map=peer.Expect(0,29).Body;QuestLifecycleTcpTests.DrainNotifications(peer);
        var incountRow = DungeonIncountCatalog.Load(resources.Archive).Find(8523) ?? throw new InvalidDataException("希望缺少次数行");
        That(f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=$p1",created.Id,incountRow.CountKey) is [[1L,1L]],
            "真实socket失败后重连重试只扣一次希望日周次数");
        var path=Route(new(map[0],map[1]),false);
        int progressTransitions = 0, clearAnnouncements = 0;
        for(int index=0;index<path.Count;index++)
        {
            Load(peer);QuestLifecycleTcpTests.DrainNotifications(peer);
            uint scalar = checked((uint)(long)f.Query("SELECT condition_state FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=$p1", created.Id, quest)[0][0]);
            var revision = f.Query("SELECT revision FROM characters WHERE id=$p0", created.Id)[0][0];
            peer.Send(33, Build(w => { w.Write((ushort)33); w.Write(quest); w.Write((byte)0x10); w.Write((ushort)0); }));
            peer.Expect(1, 33, Build(w => { w.Write((byte)1); w.Write(quest); w.Write(scalar); }));
            QuestLifecycleTcpTests.DrainNotifications(peer);
            That(Equals(f.Query("SELECT revision FROM characters WHERE id=$p0", created.Id)[0][0], revision), "希望原生33回读不会写进度或revision");
            foreach(int at in Enumerable.Range(0,map[18]).Select(i=>19+22*i).Where(at=>map[at+13]!=9 && map[at+21]==0).OrderBy(at=>map[at+13]==3))
            {
                peer.Send(39,Death(U16(map,at+6),peer.Id,map[at+12]));
                peer.Expect(0,38);
                var notices = new List<WirePacket>();
                DrainDeath(notices);
                foreach (var notice in notices.Where(row => row is { Kind: 0, Opcode: 502 }))
                {
                    That(index + 1 == path.Count, "希望非终点房间不发布通关公告");
                    RaidClearAnnouncementTests.CheckChat(notice.Body, "代号：希望");
                    clearAnnouncements++;
                }
                foreach (var notice in notices.Where(row => row.Kind == 1 && row.Opcode == 33))
                {
                    Bytes(notice.Body, Build(w => { w.Write((byte)1); w.Write(quest); w.Write(0u); }), "希望目标死亡按单任务33投影完成，不重建任务槽");
                    progressTransitions++;
                    That(!notices.Any(row => row.Kind == 0 && row.Opcode == 574), "只有希望进度改变时不发整表574");
                }
            }
            if(index+1==path.Count)break;
            var next=path[index+1];var move=new byte[100];move[0]=checked((byte)next.X);move[1]=checked((byte)next.Y);
            peer.Send(45,move);peer.Expect(1,45,[1]);map=peer.Expect(0,29).Body;
        }
        That((long)f.Query("SELECT remaining FROM character_fatigue WHERE character_id=$p0",created.Id)[0][0]==fatigueBefore-16,
            "真实网络完整四区域仅扣16疲劳");
        var energy = JsonSerializer.Deserialize<ItemCore>((string)f.Query("SELECT item_core FROM character_inventory_items i " +
            "JOIN character_inventory_slots s USING(item_uid) WHERE s.character_id=$p0 AND list_type=0 AND slot_index=3", created.Id)[0][0]);
        That(energy == created.Inventory.Find(new(InventoryListType.Main, 3))!.Core with { Durability = 9 },
            "希望完整路线按四区域疲劳16同扣能量16，同区域换房不重复扣且不改品级");
        That(progressTransitions == 1, "希望完整迷宫恰有一次权威目标完成UI转换");
        That(clearAnnouncements == 1, "希望完整迷宫终点恰有一次通关公告");
        peer.Send(46,DungeonSettlementProtocolTests.Report(peer.Id,99));
        QuestLifecycleTcpTests.DrainNotifications(peer);
        That(f.Query("SELECT count(*) FROM character_operation_hope_reward_receipts WHERE character_id=$p0",created.Id) is [[0L]] &&
            f.Query("SELECT count(*) FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=$p1",created.Id,quest) is [[1L]],
            "翻牌完成前不自动提交已达成任务，任务仍保留到牌面提交");
        peer.Send(69);
        PartyDungeonTcpTests.Drain(peer);
        peer.Send(70);
        PartyDungeonTcpTests.Drain(peer);
        peer.Send(71,[0,0]);
        var rewardNotices = PartyDungeonTcpTests.Drain(peer).ToList();
        int cardAckIndex = rewardNotices.FindIndex(packet => packet.Kind == 1 && packet.Opcode == 71);
        int finishIndex = rewardNotices.FindIndex(packet => packet.Kind == 1 && packet.Opcode == 34);
        int activeIndex = rewardNotices.FindIndex(packet => packet.Opcode == 574);
        int historyIndex = rewardNotices.FindIndex(packet => packet.Opcode == 356);
        That(cardAckIndex >= 0 && finishIndex > cardAckIndex && activeIndex > finishIndex &&
            historyIndex > activeIndex && rewardNotices[activeIndex].Body.AsSpan().SequenceEqual(new byte[4]),
            "已达成希望任务在免费牌提交后自动ACK34、清活动槽并回放完成历史；实际通知="+
            string.Join(',',rewardNotices.Select(packet => packet.Kind+":"+packet.Opcode)));
        var history = rewardNotices[historyIndex].Body;
        That(U32(history) == 30000 && Enumerable.Range(1,29999).All(id => history[4+id] ==
                (done.Contains(id) || id == 13700 ? 1 : 0)),
            "自动交付完整回放原完成位和显示兼容位，不把希望任务写成普通完成或伪造其它通路");
        That(f.Query("SELECT count(*) FROM character_operation_hope_reward_receipts WHERE character_id=$p0",created.Id) is [[1L]] &&
            f.Query("SELECT count(*) FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=$p1",created.Id,quest) is [[0L]] &&
            f.Query("SELECT count(*) FROM character_completed_quests WHERE character_id=$p0 AND quest_id=$p1",created.Id,quest) is [[0L]],
            "自动交付只写实例收据、清本次接取且不污染普通完成历史");
        // 独立测试库模拟最后一次已耗尽；不改变在线角色快照或通关回执。
        f.Sql("UPDATE character_dungeon_incount SET daily_used=$p0,weekly_used=$p1 WHERE character_id=$p2 AND dungeon=$p3",
            incountRow.Limit,Math.Max(incountRow.WeeklyLimit,1),created.Id,incountRow.CountKey);
        string countsBeforeRetry = CountState();
        string attemptBeforeRetry = f.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0",created.Id);
        string rewardsBeforeRetry = f.Snapshot("SELECT * FROM character_operation_hope_reward_receipts WHERE character_id=$p0",created.Id);
        peer.Send(72,[2,0]);peer.Expect(1,72,[1,2,0]);
        peer.Send(72,[1,0]);
        var returned = PartyDungeonTcpTests.Drain(peer);
        int ack = Array.FindIndex(returned,p => p is {Kind:1,Opcode:72,Body:[1,1,2]});
        int state = Array.FindIndex(returned,p => p is {Kind:0,Opcode:3,Body:[1,_,_,0]});
        int townNotice = Array.FindIndex(returned,p => p is {Kind:0,Opcode:24});
        That(ack >= 0 && state > ack && townNotice > state && returned.All(p => p.Opcode is not (28 or 29)) &&
            returned.Any(p => p is {Kind:0,Opcode:550} && p.Body.SequenceEqual(new byte[]{0x4B,0x21,0,0,0,0})),
            "希望次数耗尽再次挑战必须确认回城并补发实际550(0/0)且结束旧场景，不能静默丢弃72");
        That(CountState() == countsBeforeRetry &&
            f.Snapshot("SELECT * FROM character_dungeon_state WHERE character_id=$p0",created.Id) == attemptBeforeRetry &&
            f.Snapshot("SELECT * FROM character_operation_hope_reward_receipts WHERE character_id=$p0",created.Id) == rewardsBeforeRetry,
            "希望拒绝重试不重扣次数、不创建尝试、不重复专属奖励");
        peer.Send(72,[1,0]);peer.Barrier();
        peer.Send(1598,[]);peer.Expect(1,1598,[1,0,0,0,0]);
        peer.Send(15,Build(w=>w.Write((uint)8523)));peer.Expect(1,15,[1]);
        QuestLifecycleTcpTests.DrainNotifications(peer);
        peer.Send(16,entry);peer.Expect(1,16,[0,246,0,0]);peer.Barrier();
        That(CountState() == countsBeforeRetry,"返回选图仍拒绝已耗尽次数，不绕过准入");
        peer.Send(132);peer.Expect(1,132,[1]);QuestLifecycleTcpTests.DrainNotifications(peer);
        f.Sql("UPDATE character_dungeon_incount SET daily_used=0,weekly_used=0 WHERE character_id=$p0 AND dungeon=$p1",
            created.Id,incountRow.CountKey);
        peer.Send(1598,[]);peer.Expect(1,1598,[1,0,0,0,0]);
        peer.Send(15,Build(w=>w.Write((uint)8523)));peer.Expect(1,15,[1]);QuestLifecycleTcpTests.DrainNotifications(peer);
        peer.Send(16,entry);That(peer.Expect(1,31).Body[0] == 1,"次数恢复后可重新选择希望并分配新任务");
        peer.Expect(0,28);peer.Expect(0,29);QuestLifecycleTcpTests.DrainNotifications(peer);
        peer.Send(42);peer.Expect(1,42,[1]);QuestLifecycleTcpTests.DrainNotifications(peer);
        var current = position;
        foreach (var (town,region) in new (byte,byte)[] { (54,1),(60,3),(60,1),(60,3),(54,1),(54,3),(63,0),(54,3),(54,1) })
        {
            var next = resources.Towns.Entrance(current,new(town,region,0,0),done) ??
                throw new InvalidDataException("主线往返缺少实际入口："+town+"/"+region);
            peer.Travel(town,region,next.X,next.Y,current.Town,current.Area);
            current = next;
        }
        That(peer.CompletedQuestHistory[4+6045] == 1 && peer.CompletedQuestHistory[4+6201] == 1 &&
            peer.CompletedQuestHistory[4+6301] == 1 &&
            f.Query("SELECT town,area FROM characters WHERE id=$p0",created.Id) is [[54L,1L]],
            "希望领奖返城后黑市→灰色墓地及黑市→中央竞技场主线通路均可往返，完成位保持");

        byte[] Hope550(byte daily, byte weekly) => [0x4B, 0x21, 0, 0, daily, weekly];
        WirePacket[] SingleHope550(WirePacket[] packets) =>
            packets.Where(packet => packet is { Kind: 0, Opcode: 550 } && U32(packet.Body, 0) == 8523).ToArray();
        bool ClearSoloHope(TcpPeer client, ushort activeQuest, byte[] runInfo, byte[] runMap, bool completeMission = true)
        {
            int runOrdinal = runInfo[7];
            var runMaze = hope.Mazes[runOrdinal];
            var missionMaps = runMaze.MissionMaps[activeQuest];
            var start = new DungeonPoint(runMap[0], runMap[1]);
            List<DungeonPoint>? avoidPath = completeMission ? null : TryRouteAvoiding(runMaze, missionMaps.ToHashSet(), start);
            var runPath = completeMission
                ? RouteFor(runMaze, activeQuest, start, false)
                : avoidPath ?? RouteFor(runMaze, activeQuest, start, false);
            for (int at = 0; at < runPath.Count; at++)
            {
                Load(client); QuestLifecycleTcpTests.DrainNotifications(client);
                foreach (int offset in Enumerable.Range(0, runMap[18]).Select(i => 19 + 22 * i)
                    .Where(offset => runMap[offset + 13] != 9 && runMap[offset + 21] == 0)
                    .OrderBy(offset => runMap[offset + 13] == 3))
                {
                    client.Send(39, Death(U16(runMap, offset + 6), client.Id, runMap[offset + 12]));
                    client.Expect(0, 38);
                    DrainDeathFor(client, []);
                }
                if (at + 1 == runPath.Count) break;
                var next = runPath[at + 1];
                var move = new byte[100];
                move[0] = checked((byte)next.X);
                move[1] = checked((byte)next.Y);
                client.Send(45, move);
                client.Expect(1, 45, [1]);
                runMap = client.Expect(0, 29).Body;
            }
            client.Send(46, DungeonSettlementProtocolTests.Report(client.Id, 99));
            PartyDungeonTcpTests.Drain(client);
            client.Send(69); PartyDungeonTcpTests.Drain(client);
            client.Send(70); PartyDungeonTcpTests.Drain(client);
            client.Send(71, [0, 0]); PartyDungeonTcpTests.Drain(client);
            return avoidPath is not null;
        }

        // #1257：完整 3 次单人希望（入场 HUD + 42 返城 + 72{1,1} 选图 + 72{1,0} 回城 + 4次拒绝 + 重连）真实 NOTI 550 验证。
        using (var solo = Open(f, countRoles[0].Account))
        {
            solo.Select(prepared: true, resumeTown: true, room: false);
            Bytes(solo.EnterCounts.Single(body => U32(body, 0) == 8523), Hope550(3, 3), "选角入城初始化希望 550 为 3/3");

            // 第1次：入场 550=3/3（HUD 3-1=2/3），42 回城 550=2/2（世界地图 2/3）。
            solo.Send(1598, []); solo.Expect(1, 1598, [1, 0, 0, 0, 0]);
            solo.Send(15, Build(w => w.Write((uint)8523))); solo.Expect(1, 15, [1]);
            PartyDungeonTcpTests.Drain(solo);
            solo.Send(16, entry);
            var enter1 = PartyDungeonTcpTests.Drain(solo);
            That(SingleHope550(enter1).Single().Body.SequenceEqual(Hope550(3, 3)) &&
                f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=$p1",
                    countRoles[0].Id, incountRow.CountKey) is [[1L, 1L]],
                "第1次希望入场数据库记1/1，副本内550保持3/3使HUD显示2/3");
            Load(solo); PartyDungeonTcpTests.Drain(solo);
            solo.Send(42);
            var exit1 = PartyDungeonTcpTests.Drain(solo);
            That(exit1.Any(p => p is { Kind: 1, Opcode: 42, Body: [1] }) &&
                SingleHope550(exit1).Single().Body.SequenceEqual(Hope550(2, 2)),
                "第1次42离场回城550刷新为实际剩余2/2");

            // 第2次：入场 550=2/2（HUD 2-1=1/3），通关后72{1,1}选其他副本 550=1/1 且在 27 之前送达。
            solo.Send(1598, []); solo.Expect(1, 1598, [1, 0, 0, 0, 0]);
            solo.Send(15, Build(w => w.Write((uint)8523))); solo.Expect(1, 15, [1]);
            PartyDungeonTcpTests.Drain(solo);
            solo.Send(16, entry);
            var enter2 = PartyDungeonTcpTests.Drain(solo);
            That(SingleHope550(enter2).Single().Body.SequenceEqual(Hope550(2, 2)) &&
                f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=$p1",
                    countRoles[0].Id, incountRow.CountKey) is [[2L, 2L]],
                "第2次希望入场数据库记2/2，副本内550为2/2使HUD显示1/3");
            ushort q2 = U16(enter2.Single(p => p is { Kind: 1, Opcode: 31 }).Body, 1);
            var info2 = enter2.Single(p => p is { Kind: 0, Opcode: 28 }).Body;
            var map2 = enter2.Single(p => p is { Kind: 0, Opcode: 29 }).Body;
            ClearSoloHope(solo, q2, info2, map2);
            solo.Send(72, [2, 1]); solo.Expect(1, 72, [1, 2, 1]);
            solo.Send(72, [1, 1]);
            var otherSel = PartyDungeonTcpTests.Drain(solo);
            int idx550 = Array.FindIndex(otherSel, p => p is { Kind: 0, Opcode: 550 } && U32(p.Body, 0) == 8523);
            int idx27 = Array.FindIndex(otherSel, p => p is { Kind: 0, Opcode: 27 });
            That(idx550 >= 0 && idx27 > idx550 && otherSel[idx550].Body.SequenceEqual(Hope550(1, 1)),
                "第2次72{1,1}选择其他副本离场在NOTI 27之前发送实际550(1/1)");
            solo.Send(132); solo.Expect(1, 132, [1]); PartyDungeonTcpTests.Drain(solo);

            // 第3次：入场 550=1/1（HUD 1-1=0/3 耗尽色），通关后72{1,0}按回城确认且 550=0/0。
            solo.Send(1598, []); solo.Expect(1, 1598, [1, 0, 0, 0, 0]);
            solo.Send(15, Build(w => w.Write((uint)8523))); solo.Expect(1, 15, [1]);
            PartyDungeonTcpTests.Drain(solo);
            solo.Send(16, entry);
            var enter3 = PartyDungeonTcpTests.Drain(solo);
            That(SingleHope550(enter3).Single().Body.SequenceEqual(Hope550(1, 1)) &&
                f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=$p1",
                    countRoles[0].Id, incountRow.CountKey) is [[3L, 3L]],
                "第3次希望入场数据库记3/3，副本内550为1/1使HUD显示0/3");
            ushort q3 = U16(enter3.Single(p => p is { Kind: 1, Opcode: 31 }).Body, 1);
            var info3 = enter3.Single(p => p is { Kind: 0, Opcode: 28 }).Body;
            var map3 = enter3.Single(p => p is { Kind: 0, Opcode: 29 }).Body;
            ClearSoloHope(solo, q3, info3, map3);
            solo.Send(72, [2, 0]); solo.Expect(1, 72, [1, 2, 0]);
            solo.Send(72, [1, 0]);
            var retryRet = PartyDungeonTcpTests.Drain(solo);
            That(retryRet.Any(p => p is { Kind: 1, Opcode: 72, Body: [1, 1, 2] }) &&
                retryRet.Any(p => p is { Kind: 0, Opcode: 24 }) &&
                SingleHope550(retryRet).Length >= 1 &&
                SingleHope550(retryRet).All(b => b.Body.SequenceEqual(Hope550(0, 0))),
                "第3次72{1,0}按回城确认，回城与兜底补发的550均为0/0");

            // 第4次入场拒绝。
            solo.Send(1598, []); solo.Expect(1, 1598, [1, 0, 0, 0, 0]);
            solo.Send(15, Build(w => w.Write((uint)8523))); solo.Expect(1, 15, [1]);
            PartyDungeonTcpTests.Drain(solo);
            solo.Send(16, entry);
            solo.Expect(1, 16, [0, 246, 0, 0]);
            PartyDungeonTcpTests.Drain(solo);
            solo.Send(132); solo.Expect(1, 132, [1]); PartyDungeonTcpTests.Drain(solo);
        }
        using (var relog = Open(f, countRoles[0].Account))
        {
            relog.Select(prepared: true, resumeTown: true, room: false);
            Bytes(relog.EnterCounts.Single(body => U32(body, 0) == 8523), Hope550(0, 0),
                "3次用尽重连城镇550保持实际0/0");
        }

        // #1307：结算页"再次挑战"仍有次数时应原地重进，不再回城；独立角色避免污染既有计次断言。
        using (var retry = Open(f, countRoles[3].Account))
        {
            retry.Select(prepared: true, resumeTown: true, room: false);
            Bytes(retry.EnterCounts.Single(body => U32(body, 0) == 8523), Hope550(3, 3),
                "再次挑战角色选角入城初始化希望550为3/3");
            retry.Send(1598, []); retry.Expect(1, 1598, [1, 0, 0, 0, 0]);
            retry.Send(15, Build(w => w.Write((uint)8523))); retry.Expect(1, 15, [1]);
            PartyDungeonTcpTests.Drain(retry);
            retry.Send(16, entry);
            var retryEnter = PartyDungeonTcpTests.Drain(retry);
            That(SingleHope550(retryEnter).Single().Body.SequenceEqual(Hope550(3, 3)) &&
                f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=$p1",
                    countRoles[3].Id, incountRow.CountKey) is [[1L, 1L]],
                "再次挑战角色首入数据库记1/1，副本内550保持3/3");
            ushort retryQuest = U16(retryEnter.Single(p => p is { Kind: 1, Opcode: 31 }).Body, 1);
            var retryInfo = retryEnter.Single(p => p is { Kind: 0, Opcode: 28 }).Body;
            var retryMap = retryEnter.Single(p => p is { Kind: 0, Opcode: 29 }).Body;
            // #1317：首轮不击杀希望目标只打Boss，验证未完成旧任务原地替换且31必须在27清scene之后才到达。
            bool avoidedMission = ClearSoloHope(retry, retryQuest, retryInfo, retryMap, completeMission: false);
            var beforeRetryRows = f.Query("SELECT acceptance_id,condition_state FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=$p1",
                countRoles[3].Id, retryQuest);
            if (avoidedMission)
                That(beforeRetryRows is [[string, 1L]], "首轮未完成希望任务保留condition_state=1进入结算再次挑战");
            string? beforeAcceptance = beforeRetryRows is [[string acc, 1L]] ? acc : null;
            retry.Send(72, [2, 0]); retry.Expect(1, 72, [1, 2, 0]);
            retry.Send(72, [1, 0]);
            var retried = PartyDungeonTcpTests.Drain(retry);
            int questIdx = Array.FindIndex(retried, p => p is { Kind: 1, Opcode: 31 });
            int ackIdx = Array.FindIndex(retried, p => p is { Kind: 1, Opcode: 72, Body: [1, 1, 0] });
            int sceneIdx = Array.FindIndex(retried, p => p is { Kind: 0, Opcode: 27 });
            int infoIdx = Array.FindIndex(retried, p => p is { Kind: 0, Opcode: 28 });
            int mapIdx = Array.FindIndex(retried, p => p is { Kind: 0, Opcode: 29 });
            That(ackIdx >= 0 && sceneIdx > ackIdx && questIdx > sceneIdx && infoIdx > questIdx && mapIdx > infoIdx &&
                retried.All(p => p.Opcode is not 24),
                "希望再次挑战沿ACK72{1,1,0}→27→任务31→28→29原地重进，不回城镇");
            ushort retriedQuest = U16(retried[questIdx].Body, 1);
            var afterRetryRows = f.Query("SELECT quest_id,acceptance_id,condition_state FROM character_active_main_quests WHERE character_id=$p0 AND quest_id BETWEEN 6171 AND 6179",
                countRoles[3].Id);
            That(hope.Missions.ContainsKey(retriedQuest) &&
                afterRetryRows is [[long dbQuest, string afterAcceptance, 1L]] &&
                dbQuest == retriedQuest && (beforeAcceptance is null || afterAcceptance != beforeAcceptance),
                "希望再次挑战按新接取身份原子替换未完成旧任务或重开写入唯一新接取，不残留旧任务");
            That(SingleHope550(retried).Single().Body.SequenceEqual(Hope550(2, 2)) &&
                f.Query("SELECT daily_used,weekly_used FROM character_dungeon_incount WHERE character_id=$p0 AND dungeon=$p1",
                    countRoles[3].Id, incountRow.CountKey) is [[2L, 2L]],
                "希望再次挑战只多记一次入场，副本内550为实际2/2(HUD显示1/3)");
            ClearSoloHope(retry, retriedQuest, retried[infoIdx].Body, retried[mapIdx].Body);
            retry.Send(72, [1, 2]);
            var retryLeave = PartyDungeonTcpTests.Drain(retry);
            That(retryLeave.Any(p => p is { Kind: 1, Opcode: 72, Body: [1, 1, 2] }) &&
                retryLeave.Any(p => p is { Kind: 0, Opcode: 24 }),
                "希望再次挑战新实例可正常72{1,2}回城");
        }

        // #1257：组队希望真实 TCP 入场(550=3/3)与离场(550=2/2)。
        using (var pLeader = Open(f, countRoles[1].Account))
        using (var pMember = Open(f, countRoles[2].Account))
        {
            pLeader.Select(prepared: true, resumeTown: true, room: false);
            pMember.Select(prepared: true, resumeTown: true, room: false);
            PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            foreach (var member in new[] { pLeader, pMember })
            {
                member.Send(2, Build(w =>
                {
                    w.Write((byte)5); w.Write(0x0100007fu); w.Write(0x0100007fu);
                    w.Write((ushort)(31100 + (ReferenceEquals(member, pLeader) ? 0 : 1))); w.Write(512u);
                }));
                PartyDungeonTcpTests.Drain(member);
            }
            pLeader.Send(10, Build(w => { w.Write(pMember.Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); }));
            PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            pMember.Send(11, Build(w => { w.Write(pLeader.Id); w.Write((byte)0); w.Write(0u); }));
            var pJoinedM = PartyDungeonTcpTests.Drain(pMember);
            var pJoinedL = PartyDungeonTcpTests.Drain(pLeader);
            That(pJoinedM.Any(packet => packet is { Kind: 0, Opcode: 9 }) && pJoinedL.Any(packet => packet is { Kind: 0, Opcode: 9 }),
                "组队希望双方确认已加入同一队伍");

            pLeader.Send(1598, []); pLeader.Expect(1, 1598, [1, 0, 0, 0, 0]);
            pLeader.Send(15, Build(w => w.Write((uint)8523)));
            PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            pLeader.Send(16, entry);
            var pEnterL = PartyDungeonTcpTests.Drain(pLeader);
            var pEnterM = PartyDungeonTcpTests.Drain(pMember);
            That(SingleHope550(pEnterL).Single().Body.SequenceEqual(Hope550(3, 3)) &&
                SingleHope550(pEnterM).Single().Body.SequenceEqual(Hope550(3, 3)),
                "组队希望第1次入场双方均收到进入前550(3/3，HUD显示2/3)");
            pLeader.Send(42);
            var pExitL = PartyDungeonTcpTests.Drain(pLeader);
            var pStayM = PartyDungeonTcpTests.Drain(pMember);
            That(SingleHope550(pExitL).Single().Body.SequenceEqual(Hope550(2, 2)) &&
                !SingleHope550(pStayM).Any(),
                "组队希望仅队长离场回城时队长刷新实际550(2/2)，仍在图内的队员不提前刷新");
            pMember.Send(42);
            var pExitM = PartyDungeonTcpTests.Drain(pMember);
            PartyDungeonTcpTests.Drain(pLeader);
            That(SingleHope550(pExitM).Single().Body.SequenceEqual(Hope550(2, 2)),
                "组队希望队员随后离场回城也刷新实际550(2/2)");

            // #1317：42离场已拆开首轮2人队且pMember保留单人队；离队重邀后验证组队希望再次挑战31晚于27到达及替换旧任务。
            pMember.Send(13); PartyDungeonTcpTests.Drain(pMember);
            pLeader.Send(10, Build(w => { w.Write(pMember.Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); }));
            PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            pMember.Send(11, Build(w => { w.Write(pLeader.Id); w.Write((byte)0); w.Write(0u); }));
            var pRejoinedM = PartyDungeonTcpTests.Drain(pMember);
            var pRejoinedL = PartyDungeonTcpTests.Drain(pLeader);
            That(pRejoinedM.Any(packet => packet is { Kind: 0, Opcode: 9 }) && pRejoinedL.Any(packet => packet is { Kind: 0, Opcode: 9 }),
                "组队希望重开前双方确认重新组队");
            pLeader.Send(1598, []); pLeader.Expect(1, 1598, [1, 0, 0, 0, 0]);
            pLeader.Send(15, Build(w => w.Write((uint)8523)));
            PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            pLeader.Send(16, entry);
            var pEnterL2 = PartyDungeonTcpTests.Drain(pLeader);
            var pEnterM2 = PartyDungeonTcpTests.Drain(pMember);
            ushort pQuestL = U16(pEnterL2.Single(p => p is { Kind: 1, Opcode: 31 }).Body, 1);
            ushort pQuestM = U16(pEnterM2.Single(p => p is { Kind: 1, Opcode: 31 }).Body, 1);
            var pInfo2 = pEnterL2.Single(p => p is { Kind: 0, Opcode: 28 }).Body;
            var pMap2 = pEnterL2.Single(p => p is { Kind: 0, Opcode: 29 }).Body;
            var pMaze2 = hope.Mazes[pInfo2[7]];
            var pStart = new DungeonPoint(pMap2[0], pMap2[1]);
            var pAvoid = pMaze2.MissionMaps[pQuestL].Concat(pMaze2.MissionMaps[pQuestM]).ToHashSet();
            var avoidBoth = TryRouteAvoiding(pMaze2, pAvoid, pStart);
            var pPath = avoidBoth
                ?? TryRouteAvoiding(pMaze2, pMaze2.MissionMaps[pQuestL].ToHashSet(), pStart)
                ?? TryRouteAvoiding(pMaze2, pMaze2.MissionMaps[pQuestM].ToHashSet(), pStart)
                ?? RouteFor(pMaze2, pQuestL, pStart, false);
            for (int at = 0; at < pPath.Count; at++)
            {
                pLeader.Send(37, new byte[8]); PartyDungeonTcpTests.Drain(pLeader);
                pMember.Send(37, new byte[8]); PartyDungeonTcpTests.Drain(pMember); PartyDungeonTcpTests.Drain(pLeader);
                foreach (int offset in Enumerable.Range(0, pMap2[18]).Select(i => 19 + 22 * i)
                    .Where(offset => pMap2[offset + 13] != 9 && pMap2[offset + 21] == 0)
                    .OrderBy(offset => pMap2[offset + 13] == 3))
                {
                    pLeader.Send(39, Death(U16(pMap2, offset + 6), pLeader.Id, pMap2[offset + 12]));
                    PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
                }
                if (at + 1 == pPath.Count) break;
                var next = pPath[at + 1];
                var move = new byte[100]; move[0] = checked((byte)next.X); move[1] = checked((byte)next.Y);
                pLeader.Send(45, move);
                PartyDungeonTcpTests.Drain(pLeader);
                var stepM = PartyDungeonTcpTests.Drain(pMember);
                pMap2 = stepM.Single(p => p is { Kind: 0, Opcode: 29 }).Body;
            }
            var pReport = DungeonSettlementProtocolTests.Report((pLeader.Id, 99), (pMember.Id, 99));
            pLeader.Send(46, pReport);
            PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            pMember.Send(46, pReport);
            PartyDungeonTcpTests.Drain(pMember); PartyDungeonTcpTests.Drain(pLeader);
            foreach (var member in new[] { pLeader, pMember })
            {
                member.Send(69); PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
                member.Send(70); PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
                member.Send(71, [0, 0]); PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            }
            string? beforePartyL = f.Query("SELECT acceptance_id FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=$p1", countRoles[1].Id, pQuestL)
                .FirstOrDefault()?[0] as string;
            string? beforePartyM = f.Query("SELECT acceptance_id FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=$p1", countRoles[2].Id, pQuestM)
                .FirstOrDefault()?[0] as string;
            if (avoidBoth is not null)
                That(beforePartyL is not null && beforePartyM is not null, "避开双方任务房间时队长和队员旧任务均等待重开替换");
            pLeader.Send(72, [2, 0]);
            PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            pLeader.Send(72, [1, 0]);
            var pRetryL = PartyDungeonTcpTests.Drain(pLeader);
            var pRetryM = PartyDungeonTcpTests.Drain(pMember);
            foreach (var (name, packets, charId, beforeAcc) in new[] {
                ("队长", pRetryL, countRoles[1].Id, beforePartyL),
                ("队员", pRetryM, countRoles[2].Id, beforePartyM) })
            {
                int ack72 = Array.FindIndex(packets, p => p is { Kind: 1, Opcode: 72, Body: [1, 1, 0] });
                int noti27 = Array.FindIndex(packets, p => p is { Kind: 0, Opcode: 27 });
                int ack31 = Array.FindIndex(packets, p => p is { Kind: 1, Opcode: 31 });
                int noti28 = Array.FindIndex(packets, p => p is { Kind: 0, Opcode: 28 });
                int noti29 = Array.FindIndex(packets, p => p is { Kind: 0, Opcode: 29 });
                That(ack72 >= 0 && noti27 > ack72 && ack31 > noti27 && noti28 > ack31 && noti29 > noti28,
                    $"组队希望再次挑战{name}侧沿ACK72→27→31→28→29发送，保证27清scene后才安装新任务");
                ushort newQuest = U16(packets[ack31].Body, 1);
                That(hope.Missions.ContainsKey(newQuest) &&
                    f.Query("SELECT quest_id,acceptance_id FROM character_active_main_quests WHERE character_id=$p0 AND quest_id BETWEEN 6171 AND 6179", charId)
                        is [[long qRow, string accRow]] && qRow == newQuest && (beforeAcc is null || accRow != beforeAcc),
                    $"组队希望再次挑战{name}原子替换未完成旧任务并写入新接取身份");
            }
            pLeader.Send(42); PartyDungeonTcpTests.Drain(pLeader); PartyDungeonTcpTests.Drain(pMember);
            pMember.Send(42); PartyDungeonTcpTests.Drain(pMember); PartyDungeonTcpTests.Drain(pLeader);
        }

        void DrainDeath(List<WirePacket> notices) => DrainDeathFor(peer, notices);

        void DrainDeathFor(TcpPeer client, List<WirePacket> notices)
        {
            client.SendBarrier();
            for (int read = 0; read < 64; read++)
            {
                var packet = client.Read();
                if (packet is { Kind: 1, Opcode: 1347 }) { Bytes(packet.Body, [1], "希望死亡投影完成屏障"); return; }
                That(packet.Kind == 0 || packet is { Kind: 1, Opcode: 33 }, "希望死亡只允许通知及已确认的单任务进度ACK");
                notices.Add(packet);
            }
            throw new InvalidDataException("希望死亡通知超过有界数量");
        }

        List<DungeonPoint> RouteFor(OperationHopeMaze targetMaze, ushort targetQuest, DungeonPoint start, bool met)
        {
            var queue = new Queue<(DungeonPoint Point, bool Met, List<DungeonPoint> Path)>();
            var seen = new HashSet<(DungeonPoint, bool)>(); queue.Enqueue((start, met, []));
            while (queue.TryDequeue(out var node))
            {
                var current = targetMaze.Layout.MapSpecification!.Single(row => row.Position == node.Point);
                bool hit = node.Met || targetMaze.MissionMaps[targetQuest].Contains(current.Id);
                if (!seen.Add((node.Point, hit))) continue;
                var path = node.Path.Append(node.Point).ToList();
                if (hit && OperationHopePlan.IsDeclaredTerminal(hope, targetMaze.Layout.SourceOrdinal, current.Id)) return path;
                foreach (var next in targetMaze.Layout.MapSpecification!)
                    if (OperationHopePlan.IsDeclaredTransition(hope, targetMaze.Layout.SourceOrdinal, node.Point, next.Position))
                        queue.Enqueue((next.Position, hit, path));
            }
            throw new InvalidDataException("真实希望迷宫没有经过本次任务目标的终点路线");
        }

        List<DungeonPoint> Route(DungeonPoint start, bool met) => RouteFor(maze, quest, start, met);

        List<DungeonPoint>? TryRouteAvoiding(OperationHopeMaze targetMaze, IReadOnlySet<int> avoidMaps, DungeonPoint start)
        {
            var startMap = targetMaze.Layout.MapSpecification!.Single(row => row.Position == start);
            if (avoidMaps.Contains(startMap.Id))
                return null;
            var queue = new Queue<(DungeonPoint Point, List<DungeonPoint> Path)>();
            var seen = new HashSet<DungeonPoint> { start };
            queue.Enqueue((start, [start]));
            while (queue.TryDequeue(out var node))
            {
                var current = targetMaze.Layout.MapSpecification!.Single(row => row.Position == node.Point);
                if (OperationHopePlan.IsDeclaredTerminal(hope, targetMaze.Layout.SourceOrdinal, current.Id) &&
                    !avoidMaps.Contains(current.Id))
                    return node.Path;
                foreach (var next in targetMaze.Layout.MapSpecification!)
                    if (!avoidMaps.Contains(next.Id) &&
                        OperationHopePlan.IsDeclaredTransition(hope, targetMaze.Layout.SourceOrdinal, node.Point, next.Position) &&
                        seen.Add(next.Position))
                        queue.Enqueue((next.Position, [.. node.Path, next.Position]));
            }
            return null;
        }
    }
}
