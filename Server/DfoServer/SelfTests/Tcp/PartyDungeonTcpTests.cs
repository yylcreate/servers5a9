using System.Buffers.Binary;
using DfoServer.Development.Dungeons;
using DfoServer.GameWorld.Dungeons;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    sealed class FrameClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        OrdinaryLukePartyTests.Run(resources);
        DfoServer.Testing.Inventory.SpringTreasureDropTests.RunPartyResources(resources.ItemResources);
        await RunQuickSlotEnergyAsync(source, root, resources);
        await RunLukeAsync(source, root, resources);
        await RunPreyNormalAsync(source, Path.Combine(root, "party-dungeon"), resources);
        await RunPartyAsync(source, root, resources, 2);
        await RunPartyAsync(source, root, resources, 4);
        await RunPartyAsync(source, root, resources, 2, rollback: true);
        await RunPartyAsync(source, root, resources, 2, rejectRetry: true);
        await RunDeparturesAsync(source, root, resources);
        await DungeonBestClearTimeTests.RunPartyTcpAsync(source, root, resources);
    }

    static async Task RunQuickSlotEnergyAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "party-quick-slot-energy"), gm: true, resources: resources);
        await fixture.StartAsync();
        foreach (bool entryCost in new[] { false, true })
        {
            var entrance = entryCost ? OrdinaryLukePartyTests.Entrance(resources) :
                (Position: new DfoServer.GameWorld.Towns.Location(38, 2, 1085, 249), Completed: new[] { 3145 });
            string accountPrefix = entryCost ? "energyluke" : "energyroom";
            const int memberCount = 2;
            for (int member = 0; member < memberCount; member++)
                That(DfoServer.Network.Management.DevelopmentGmClient.TryExecute(fixture.Options.GmPort,
                    $"account {accountPrefix}{member} infinite-fatigue off", out var energyReply) &&
                    energyReply == "OK {\"infiniteFatigue\":false}", "组队能量回归使用真实有限疲劳");
            using var group = new Coop(fixture, resources, accountPrefix, entrance.Position,
                entrance.Completed, 95, memberCount, rewards: [new(400360000, 1), new(2683829, 1)]);
            var cores = new DfoServer.Game.Inventory.Models.ItemCore[2];
            var uids = new long[2];
            var initialFatigue = new long[2];
            for (int member = 0; member < 2; member++)
            {
                var peer = group.Peers[member];
                var slot = fixture.Query("""
                    SELECT s.slot_index,i.item_uid FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                    WHERE s.character_id=$p0 AND json_extract(i.item_core,'$.ItemId')=400360000
                    """, peer.Id).Single();
                short sourceSlot = Convert.ToInt16(slot[0]);
                uids[member] = Convert.ToInt64(slot[1]);
                peer.Send(19, Build(w =>
                {
                    w.Write((byte)0); w.Write(sourceSlot); w.Write(400360000); w.Write(0);
                    w.Write((byte)0); w.Write((short)3); w.Write(0); w.Write(0); w.Write(-1); w.Write((byte)0); w.Write((byte)0);
                }));
                peer.Expect(1, 19, Build(w =>
                { w.Write((byte)1); w.Write((byte)0); w.Write(sourceSlot); w.Write(1); w.Write((byte)0); w.Write((short)3); }));
                group.All(peer);
                if (member == 0)
                {
                    int chargeSlot = Convert.ToInt32(fixture.Query("""
                        SELECT s.slot_index FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                        WHERE s.character_id=$p0 AND json_extract(i.item_core,'$.ItemId')=2683829
                        """, peer.Id).Single()[0]);
                    peer.Send(1113, Build(w => { w.Write(new byte[13]); w.Write(3); w.Write(chargeSlot); }));
                    peer.Expect(1, 1113, Build(w => { w.Write((byte)1); w.Write(0u); w.Write(3); w.Write(0u); w.Write(100); }));
                    group.All(peer);
                }
                cores[member] = ReadCore(member);
                initialFatigue[member] = Convert.ToInt64(fixture.Query("SELECT remaining FROM character_fatigue WHERE character_id=$p0", peer.Id)[0][0]);
            }
            That(uids[0] != uids[1] && cores[0].Durability == 200 && cores[1].Durability == 100,
                "两名真实角色持有不同UID和不同能量，避免把队长快照误发队友仍通过");
            group.Join();
            group.Open();
            uint dungeon = entryCost ? 5101u : 3u;
            group.Peers[0].Send(16, Coop.Selection(dungeon, 0, entryCost ? (byte)2 : (byte)0));
            var entered = group.All();
            group.ReadEntry(entered);
            int charged = entryCost ? 8 : 0;
            CheckEnergy(entered, charged, entryCost);
            Load(charged + (entryCost ? 0 : 1), !entryCost);
            charged += entryCost ? 0 : 1;
            Replay(charged);
            if (!entryCost)
            {
                var origin = new DungeonPoint(group.Map[0], group.Map[1]);
                var maze = SelfTestCatalogs.Dungeons(resources.Archive).Get(3).Mazes[group.Information[7]];
                group.Clear();
                var next = maze.StaticTopology.Links!.SelectMany(link => new[] { (link.First, link.Second), (link.Second, link.First) })
                    .First(edge => edge.Item1 == origin).Item2;
                CheckEnergy(group.Move((byte)next.X, (byte)next.Y), charged, false);
                Load(++charged, true);
                Replay(charged);
                group.Clear();
                CheckEnergy(group.Move((byte)origin.X, (byte)origin.Y), charged, false);
                Load(charged, false);
                Replay(charged);
            }

            DfoServer.Game.Inventory.Models.ItemCore ReadCore(int member) => System.Text.Json.JsonSerializer.Deserialize<DfoServer.Game.Inventory.Models.ItemCore>(
                (string)fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", uids[member])[0][0]!)!;
            string State() => fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items ORDER BY item_uid") +
                fixture.Snapshot("SELECT * FROM character_fatigue ORDER BY character_id");
            void CheckEnergy(WirePacket[][] rows, int consumed, bool notified)
            {
                for (int member = 0; member < 2; member++)
                {
                    var deltas = rows[member].Where(packet => packet is { Kind: 0, Opcode: 14 }).ToArray();
                    That(deltas.Length == (notified ? 1 : 0), "只在本人真实扣能量提交后发送一次N14，不广播队友差量");
                    int energy = cores[member].Durability - consumed;
                    if (notified)
                    {
                        byte[] body = deltas[0].Body;
                        That(body.Length == 126 && body[0] == 0 && U16(body, 1) == 1 && U16(body, 3) == 3 &&
                            U32(body, 5) == 400360000 && U16(body, 14) == energy && U32(body, 9) == (uint)cores[member].Value,
                            "每个连接N14独立消费本人快捷格、品级及实际剩余能量");
                    }
                    That(ReadCore(member) == cores[member] with { Durability = checked((ushort)energy) } &&
                        fixture.Query("SELECT item_uid FROM character_inventory_slots WHERE character_id=$p0 AND list_type=0 AND slot_index=3", group.Peers[member].Id)
                            is [[long uid]] && uid == uids[member] &&
                        Convert.ToInt64(fixture.Query("SELECT remaining FROM character_fatigue WHERE character_id=$p0", group.Peers[member].Id)[0][0]) == initialFatigue[member] - consumed,
                        "真实库同时保持本人UID完整核心，能量与疲劳按实际费用一致扣除");
                }
            }
            void Load(int consumed, bool notified)
            {
                string before = State();
                group.Peers[0].Send(37, new byte[8]);
                var waiting = group.All();
                That(waiting.All(rows => rows.All(packet => packet is not { Kind: 0, Opcode: 14 or 30 })) && State() == before,
                    "组队加载屏障未齐不扣能量、不发能量差量或释放帧");
                group.Peers[1].Send(37, new byte[8]);
                var loaded = group.All(group.Peers[1]);
                That(loaded.All(rows => rows.Any(packet => packet is { Kind: 0, Opcode: 30 })), "两个真实连接共同释放加载屏障");
                CheckEnergy(loaded, consumed, notified);
            }
            void Replay(int consumed)
            {
                string before = State();
                foreach (var peer in group.Peers)
                {
                    peer.Send(37, new byte[8]);
                    CheckEnergy(group.All(peer), consumed, false);
                }
                That(State() == before, "两连接重复37和旧房回访均不重复扣费或发布能量差量");
            }
        }
    }

    static async Task RunPartyAsync(ServerOptions source, string root, TcpTestResources resources, int count, bool rollback = false,
        bool rejectRetry = false)
    {
        bool checkFatigue = count == 2 && !rollback;
        bool checkFrames = count == 2 && !rollback && !rejectRetry;
        var frameClock = checkFrames ? new FrameClock() : null;
        var cardClock = rejectRetry ? new Inventory.DailyBoosterTestClock(DateTimeOffset.UtcNow) : null;
        await using var fixture = new TcpTestFixture(source with
        {
            DevelopmentDungeonEntryProbe = DungeonEntryProbeMode.Disabled,
            CardSelectionWindow = cardClock is not null ? source.EffectiveCardSelectionWindow : source.CardSelectionWindow
        }, Path.Combine(root, "party-dungeon-" + count + (rollback ? "-rollback" : rejectRetry ? "-retry-rejected" : "")),
            gm: checkFatigue, resources: resources, clock: (TimeProvider?)cardClock ?? frameClock);
        await fixture.StartAsync();
        string[] accounts = count == 4 ? ["partyalpha", "partybeta", "partygamma", "partydelta"] : ["partyalpha", "partybeta"];
        if (checkFatigue)
            foreach (string account in accounts)
                That(DfoServer.Network.Management.DevelopmentGmClient.TryExecute(fixture.Options.GmPort,
                    $"account {account} infinite-fatigue off", out var initialReply) && initialReply == "OK {\"infiniteFatigue\":false}",
                    "组队入场拒绝使用实际疲劳余额");
        using var alpha = Open(fixture, accounts[0]);
        using var beta = Open(fixture, accounts[1]);
        using var gamma = count == 4 ? Open(fixture, accounts[2]) : null;
        using var delta = count == 4 ? Open(fixture, accounts[3]) : null;
        var participants = count == 4 ? new[] { alpha, beta, gamma!, delta! } : new[] { alpha, beta };
        for (int i = 0; i < participants.Length; i++) participants[i].Create("PartyMember" + i);
        Dictionary<TcpPeer, WirePacket[]> All(TcpPeer requester)
        {
            var rows = new Dictionary<TcpPeer, WirePacket[]> { [requester] = Drain(requester) };
            foreach (var peer in participants.Where(p => !ReferenceEquals(p, requester))) rows.Add(peer, Drain(peer));
            return rows;
        }
        void BeginStory(TcpPeer peer, byte type)
        {
            peer.Send(191, [0, type]);
            That(All(peer).Values.All(rows => rows.Any(p => p is { Kind: 0, Opcode: 170, Body.Length: 4 } &&
                U16(p.Body) == peer.Id && p.Body[2] == 0 && p.Body[3] == type)), "剧情通知保留实际来源成员和原生类型");
        }
        foreach (var peer in participants)
        {
            // 只准备普通路线的前置资格；战斗、奖励和清图均经过真实生产协议。
            fixture.Sql("INSERT INTO character_completed_quests(character_id,quest_id) VALUES($p0,3145)", peer.Id);
            fixture.Sql("UPDATE characters SET revive_coins=1 WHERE id=$p0", peer.Id);
            // 成功拾取核对完整随机金币；在选角前准备容量，保持等级及生产上限规则不变。
            int goldCapacity = DfoServer.Game.Currency.CurrencyService.ExpandedLimit(4);
            fixture.Sql("UPDATE characters SET gold_carry_limit=$p0 WHERE id=$p1", goldCapacity, peer.Id);
            That(fixture.Query("SELECT gold_carry_limit FROM characters WHERE id=$p0", peer.Id) is [[long capacity]] && capacity == goldCapacity,
                "组队成功拾取角色已准备独立金币携带容量");
            if (checkFrames)
            {
                int member = Array.IndexOf(participants, peer);
                string account = accounts[member];
                That(DfoServer.Network.Management.DevelopmentGmClient.TryExecute(fixture.Options.GmPort,
                    $"account {account} black-diamond PartyMember{member} 30", out var reply) && reply.StartsWith("OK ", StringComparison.Ordinal),
                    "两名成员沿实际契约入口准备独立黑钻附加牌");
                fixture.Sql("UPDATE characters SET gold=1000 WHERE id=$p0", peer.Id);
            }
            if (count == 4) fixture.Sql("UPDATE characters SET gold=1000 WHERE id=$p0", peer.Id);
            if (checkFatigue && ReferenceEquals(peer, rejectRetry ? alpha : beta))
                fixture.Sql("UPDATE character_fatigue SET used=maximum,remaining=0 WHERE character_id=$p0", peer.Id);
            if (count == 4 && ReferenceEquals(peer, participants[^1]))
                fixture.Sql("UPDATE character_dungeon_state SET next_object_key=65536 WHERE character_id=$p0", peer.Id);
            var frames = DfoServer.Game.Inventory.Models.SkinStorageState.Empty with
                { PartyFrames = [new(420000001, 0), new(420000002, checked((int)(frameClock?.Now.ToUnixTimeSeconds() ?? 0) + 120))],
                    Emoticons = checkFrames ? [new(410000046, 0)] : [] };
            if (checkFrames && ReferenceEquals(peer, alpha))
                fixture.Sql("INSERT INTO account_skin_storage(account,state_json) SELECT account,$p1 FROM characters WHERE id=$p0",
                    peer.Id, System.Text.Json.JsonSerializer.Serialize(frames));
            peer.Select(prepared: true, accountSkins: checkFrames && ReferenceEquals(peer, alpha) ? frames : null);
            peer.Send(1426); Drain(peer);
            peer.Send(36, Area(38, 2, 1085, 249, 38, 0, kind: 5)); Drain(peer);
        }
        foreach (var peer in participants) Drain(peer);
        if (checkFrames)
        {
            alpha.Send(1573, Build(w => { w.Write(0); w.Write(420000001); w.Write(new byte[36]); }));
            var selectedFrame = Drain(alpha);
            WeaponSkinTcpTests.AssertFrameActor(selectedFrame.Single(p => p is { Kind: 0, Opcode: 2 }), 420000001, alpha.Id);
        }
        for (int slot = 0; slot < count; slot++)
        {
            participants[slot].Send(2, Build(w =>
            {
                w.Write((byte)5); w.Write(0x0100007fu); w.Write(0x0100007fu);
                w.Write(checked((ushort)(30000 + slot))); w.Write(512u);
            }));
            Drain(participants[slot]);
        }
        byte[] Peer(ushort id, bool invitation) => Build(w =>
        {
            w.Write(id); w.Write((byte)0); w.Write(0u);
            if (invitation) w.Write(new byte[6]);
        });
        foreach (var invited in participants.Skip(1))
        {
            alpha.Send(10, Peer(invited.Id, true));
            That(Drain(alpha).Any(p => p is { Kind: 1, Opcode: 10, Body: [1] }), "队长发起真实组队邀请");
            That(Drain(invited).Any(p => p is { Kind: 0, Opcode: 7 }), "另一连接收到邀请");
            invited.Send(11, Peer(alpha.Id, false));
            var accepted = All(invited);
            That(participants.Take(Array.IndexOf(participants, invited) + 1).All(peer => accepted[peer].Any(p => p is { Kind: 0, Opcode: 9 })),
                "接受后为所有已加入成员更新真实队伍");
            if (checkFrames)
                foreach (var rows in accepted.Values)
                    WeaponSkinTcpTests.AssertFrameActor(rows.Single(p => p is { Kind: 0, Opcode: 2 } && p.Body[0] == 0 &&
                        U16(p.Body, 121) == alpha.Id), 420000001, alpha.Id);
        }
        if (checkFrames)
        {
            SelectFrame(20000, false); SelectFrame(420000001, false);
            beta.Send(36, Area(38, 0, 622, 196, 38, 2, kind: 5)); All(beta);
            beta.Send(36, Area(38, 2, 1085, 249, 38, 0, kind: 5));
            var rejoined = All(beta)[beta];
            WeaponSkinTcpTests.AssertFrameActor(rejoined.Single(p => p is { Kind: 0, Opcode: 2 } && p.Body[0] == 0 &&
                U16(p.Body, 121) == alpha.Id), 420000001, alpha.Id);
        }
        OpenSelection();
        if (checkFrames)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                ReturnSelection();
                OpenSelection(direct: attempt == 0);
            }
        }
        byte[] selection = Convert.FromHexString("030000000000000000FFFF0000000000000000000000000000");
        alpha.Send(15, BitConverter.GetBytes(3u));
        That(Drain(alpha).Any(p => p is { Kind: 1, Opcode: 15, Body: [1] }) &&
            participants.Skip(1).All(peer => !Drain(peer).Any(p => p is { Kind: 0, Opcode: 27 })), "确认所选副本不会重复打开队员选图层");
        if (rollback)
        {
            string before = fixture.Snapshot();
            string objects = fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id");
            fixture.Sql("CREATE TRIGGER reject_party_member BEFORE UPDATE ON character_dungeon_state WHEN NEW.character_id=" + beta.Id +
                " BEGIN SELECT RAISE(ABORT,'party entry rollback'); END");
            alpha.Send(16, selection);
            alpha.ClosedAfterOptionalPartyRemoval();
            That(!Drain(beta).Any(p => p is { Kind: 0, Opcode: 28 or 29 }),
                "入场事务失败不向另一成员安装副本或发送入场成功");
            That(fixture.Snapshot() == before && fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id") == objects &&
                fixture.Query("SELECT count(*) FROM character_dungeon_fatigue_receipts") is [[0L]],
                "后续成员预留失败时，全员revision、尝试号、对象高水位及疲劳整笔回滚");
            return;
        }
        if (checkFatigue)
        {
            string before = fixture.Snapshot();
            alpha.Send(16, selection);
            var rejected = All(alpha);
            byte failedSlot = rejectRetry ? (byte)0 : (byte)1;
            That(rejected[alpha].Any(p => p is { Kind: 1, Opcode: 16 } && p.Body.SequenceEqual(new byte[] { 0, 22, 0, failedSlot })) &&
                rejected.Values.All(rows => rows.All(p => p.Opcode is not (28 or 29))) && fixture.Snapshot() == before,
                "组队疲劳不足的拒绝指向实际失败成员槽，整队不扣费或安装实例");
            foreach (string account in accounts)
                That(DfoServer.Network.Management.DevelopmentGmClient.TryExecute(fixture.Options.GmPort,
                    $"account {account} infinite-fatigue on", out var enabledReply) && enabledReply == "OK {\"infiniteFatigue\":true}",
                    "随后开启无限疲劳，验证同一队伍拒绝后仍可重新入场");
        }
        alpha.Send(16, selection);
        var entered = All(alpha); var enteredA = entered[alpha];
        That(enteredA.Any(p => p is { Kind: 0, Opcode: 29 }),
            "多人普通路线入场必须成功，实际回应：" + string.Join(";", enteredA.Select(p =>
                $"{p.Kind}/{p.Opcode}:{Convert.ToHexString(p.Body)}")));
        var map = enteredA.Single(p => p is { Kind: 0, Opcode: 29 }).Body;
        foreach (var rows in entered.Values)
        {
            CheckRoster(rows, 28);
            Bytes(map, rows.Single(p => p is { Kind: 0, Opcode: 29 }).Body, "全员收到相同地图、种子及怪物对象key");
        }
        That(fixture.Query("SELECT count(DISTINCT instance_id) FROM character_dungeon_fatigue_receipts") is [[0L]],
            "加载前不提前扣逐房疲劳");
        var maze = SelfTestCatalogs.Dungeons(resources.Archive).Get(3).Mazes[enteredA.Single(p => p.Opcode == 28).Body[7]];
        var visited = new HashSet<DungeonPoint>();
        var partyExperience = participants.ToDictionary(peer => peer, _ => 0u);
        int consumablePickups = 0;
        for (int room = 0; room < 30; room++)
        {
            if(room==0 && count==2)
            {
                alpha.Send(17,Build(w=> { w.Write((byte)2);w.Write(alpha.Id);w.Write(0u);w.Write(7u);w.Write("loading"u8); }));
                foreach(var rows in All(alpha).Values)
                {
                    var text=rows.Single(p=>p is {Kind:0,Opcode:12}).Body;
                    That(text[0]==2 && U16(text,1)==alpha.Id && U32(text,4)==7 && text.AsSpan(8,7).SequenceEqual("loading"u8),
                        "已进入世界但尚未提交37的副本Loading阶段仍收到真实队伍广播");
                    That(rows.All(p=>p is not {Kind:0,Opcode:30} && p is not {Kind:1,Opcode:37}),
                        "聊天不提前释放副本加载屏障，不把房间Loading混同于选角未Ready");
                }
            }
            foreach (var peer in participants.Take(count - 1)) { peer.Send(37, new byte[8]); Drain(peer); }
            alpha.NoFrame(40, "缺少最后一人加载确认时不能释放屏障", (0, 30), (1, 37));
            participants[^1].Send(37, new byte[8]);
            foreach (var loaded in All(participants[^1]).Values)
                That(loaded.Any(p => p is { Kind: 0, Opcode: 30 }) && loaded.Count(p => p is { Kind: 0, Opcode: 3 }) == count,
                    "全员加载完成后释放屏障并激活全部队员");
            if (room == 0)
            {
                if (checkFrames)
                {
                    string beforeEmoticon = fixture.Snapshot();
                    alpha.Send(1559, Build(w => w.Write(410000046)));
                    var emotes = All(alpha);
                    foreach (var rows in emotes.Values)
                    {
                        Bytes(rows.Single(p => p is { Kind: 0, Opcode: 1535 }).Body,
                            Build(w => { w.Write(alpha.Id); w.Write(410000046); }), "真实组队副本内本人及队友按同一成员编号播放表情");
                        That(rows.All(p => p.Opcode != 1559 && p.Opcode != 14), "即时表情不伪造ACK或发送库存变更");
                    }
                    That(fixture.Snapshot() == beforeEmoticon, "副本播放表情不修改资产、进度或revision");
                    SelectFrame(20000, true); SelectFrame(420000001, true); SelectFrame(420000002, true);
                    frameClock!.Now += TimeSpan.FromSeconds(121);
                    alpha.Send(1426);
                    var expired = All(alpha);
                    That(expired[alpha].Any(p => p is { Kind: 0, Opcode: 1558 } && p.Body[0] == 0 && U32(p.Body, 1) == 20000),
                        "限时边框在线到期恢复仓库默认选择");
                    CheckFrameUpdates(expired, 20000, true);
                    SelectFrame(420000001, true);
                }
                beta.Send(40, [0x74, 0, 4, 1, 0, 0]);
                That(All(beta).Values.All(rows => rows.Any(p => p is { Kind: 0, Opcode: 32 } && U16(p.Body) == beta.Id && p.Body[2] == 0)),
                    "成员死亡向全员同步，其他成员仍可继续战斗");
            }
            if (room == 1)
            {
                beta.Send(41, BitConverter.GetBytes(beta.Id));
                var revived = All(beta);
                That(revived.Values.All(rows => rows.Any(p => p is { Kind: 0, Opcode: 32 } && U16(p.Body) == beta.Id && p.Body[2] == 1)) &&
                    revived[beta].Any(p => p is { Kind: 1, Opcode: 41 }), "死亡队员跟随过房后可扣本人复活币并同步复活");
            }
            var point = new DungeonPoint(map[0], map[1]);
            visited.Add(point);
            if (map.Length > 18)
            {
                int actualMapId = checked((int)U32(map, 14));
                var actualMap = new DungeonMap("map", point, actualMapId,
                    SelfTestCatalogs.Dungeons(resources.Archive).MapPath(actualMapId) ??
                    throw new InvalidDataException("线上地图缺少PVF路径"));
                var roomSource = SelfTestCatalogs.Rooms(resources.Archive).Get(actualMap, requirePassiveDefinitions: false);
                int promoted = 0;
                foreach (int offset in Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                    .Where(i => map[i + 13] < 5 && map[i + 14] == 0))
                {
                    var sourceMonster = roomSource.Monsters[checked((int)U32(map, offset + 2))];
                    if (sourceMonster.RankKind == "[normal]")
                    {
                        That(map[offset + 13] <= 1, "组队普通怪只能保持普通或提升为精英，不能变成超级精英或Boss");
                        if (map[offset + 13] == 1) promoted++;
                    }
                    else if (sourceMonster.RankKind == "[boss]")
                        That(map[offset + 13] == 3, "普通组队Boss保持原生类型3");
                }
                That(promoted <= 1, "真实TCP共享地图每房最多一只随机增益怪，全员沿同一冻结演员完成击杀");
            }
            bool boss = false;
            if (map.Length > 18)
            foreach (int offset in Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                .Where(i => map[i + 13] != 9 && map[i + 14] == 0).OrderBy(i => map[i + 13] == 3))
            {
                ushort key = U16(map, offset + 6);
                byte[] report = FormalDungeonTcpTests.Death(key, alpha.Id, map[offset + 12]);
                var experienceBefore = participants.ToDictionary(peer => peer,
                    peer => (long)fixture.Query("SELECT experience FROM characters WHERE id=$p0", peer.Id)[0][0]!);
                alpha.Send(39, report);
                var reported = All(alpha);
                foreach (var (peer, packets) in reported)
                {
                    byte[] experience = packets.Single(packet => packet is { Kind: 0, Opcode: 37 }).Body;
                    uint basis = checked((uint)(long)fixture.Query(
                        "SELECT amount FROM character_dungeon_growth_receipts WHERE character_id=$p0 AND monster_key=$p1", peer.Id, key)[0][0]!);
                    That(experience.Length == 91 && BinaryPrimitives.ReadUInt64LittleEndian(experience.AsSpan(1)) == (ulong)experienceBefore[peer] + basis &&
                        U32(experience, 9) == basis - basis / (uint)count && U32(experience, 25) == 0 &&
                        U32(experience, 34) == 0 && U32(experience, 42) == 0,
                        "真实多人击杀按PVF拆出队伍播报，累计经验仍与原奖励账本相同，不串入契约或疲劳分量");
                    partyExperience[peer] = checked(partyExperience[peer] + U32(experience, 9));
                }
                var deaths = reported.ToDictionary(row => row.Key,
                    row => row.Value.Single(p => p is { Kind: 0, Opcode: 38 } && U16(p.Body) == key));
                That(deaths.Count == count, "同步同一怪物的死亡事实，每人携带自己的掉落集合");
                That(fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts WHERE monster_key=$p0", key) is [[long receipts]] && receipts == count,
                    "共享击杀分别提交所有角色的真实经验账本");
                beta.Send(39, report);
                That(All(beta).Values.All(rows => !rows.Any(p => p is { Kind: 0, Opcode: 38 or 37 })) &&
                    fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts WHERE monster_key=$p0", key) is [[long unchanged]] && unchanged == count,
                    "另一连接重复报告不再发奖或重新抽掉落");
                foreach (var (peer, loot) in deaths)
                for (int ordinal = 0; ordinal < U16(loot.Body, 2); ordinal++)
                {
                    int at = 4 + ordinal * 131;
                    uint ground = U32(loot.Body, at);
                    byte[] pickup = new byte[20]; BinaryPrimitives.WriteUInt32LittleEndian(pickup, ground);
                    var goldBefore = participants.ToDictionary(p => p.Id,
                        p => (long)fixture.Query("SELECT gold FROM characters WHERE id=$p0", p.Id)[0][0]!);
                    peer.Send(43, pickup);
                    var pickups = All(peer); var received = pickups[peer];
                    That(received.Any(p => p is { Kind: 1, Opcode: 43, Body: [1] }) &&
                        received.Any(p => p is { Kind: 0, Opcode: 39 } && U32(p.Body) == ground) &&
                        pickups.Where(row => !ReferenceEquals(row.Key, peer)).All(row => !row.Value.Any(p => p is { Kind: 0, Opcode: 39 })),
                        $"每人独立领取，另一客户端的地面物品不被清除，角色={peer.Id} 地面={ground} 道具={U32(loot.Body, at + 6)} 回应=" +
                        string.Join(";", pickups.SelectMany(row => row.Value.Select(p =>
                            $"{row.Key.Id}:{p.Kind}/{p.Opcode}:{Convert.ToHexString(p.Body)}"))));
                    if (U32(loot.Body, at + 6) == 0)
                    {
                        uint goldAmount = U32(loot.Body, at + 10);
                        That(participants.All(p => fixture.Query("SELECT gold FROM characters WHERE id=$p0", p.Id) is [[long gold]] &&
                            gold == goldBefore[p.Id] + (ReferenceEquals(p, peer) ? goldAmount : 0)), "独立金币完整到账，其他队员余额不变");
                        var goldNotice = received.Single(p => p is { Kind: 0, Opcode: 39 }).Body;
                        int cursor = 6;
                        for (int slot = 0; slot < 8; slot++)
                        {
                            bool own = slot == Array.IndexOf(participants, peer);
                            That(goldNotice[cursor++] == (own ? 1 : 0) && U32(goldNotice, cursor) == (own ? goldAmount : 0),
                                "金币原生表现只激活领取者的真实队伍槽位");
                            cursor += own ? 13 : 4;
                        }
                        That(cursor == goldNotice.Length, "完整消费金币通知而不遗漏扩展成员字段");
                    }
                    int itemId = checked((int)U32(loot.Body, at + 6));
                    if (itemId != 0 && resources.ItemResources.Items.Get(itemId).Kind == DfoServer.GameWorld.Items.ItemKind.Consumable)
                    {
                        consumablePickups++;
                        ushort destination = U16(received.Single(p => p is { Kind: 0, Opcode: 39 }).Body, 16);
                        That(destination is >= 65 and <= 120 && fixture.Query("""
                            SELECT s.slot_index FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                            WHERE s.character_id=$p0 AND s.list_type=0 AND json_extract(i.item_core,'$.ItemId')=$p1
                            """, peer.Id, itemId).Any(row => Convert.ToInt64(row[0]) == destination),
                            "组队真实消耗品地面拾取进入本人背包，通知槽与独立文件库一致，不自动占空快捷栏");
                    }
                    peer.Send(43, pickup);
                    That(Drain(peer).Any(p => p is { Kind: 1, Opcode: 43, Body: [0, 19, 0] }),
                        "本人不能重复领取自己的地面对象");
                }
                boss |= map[offset + 13] == 3;
            }
            if (boss)
            {
                if (count == 2 && !rollback) await VerifyFavorNpcNativeAsync(alpha, beta, fixture);
                string unsettled = fixture.Snapshot();
                beta.Send(46, DungeonSettlementProtocolTests.Report(alpha.Id, 99));
                That(!Drain(beta).Any(p => p is { Kind: 0, Opcode: 34 or 35 }) && fixture.Snapshot() == unsettled,
                    "报告缺少本人不能借队长行结算");
                beta.Send(46, DungeonSettlementProtocolTests.Report((beta.Id, 20), (ushort.MaxValue, 99)));
                That(!Drain(beta).Any(p => p is { Kind: 0, Opcode: 34 or 35 }) && fixture.Snapshot() == unsettled,
                    "非本次入场成员不能混入报告或写入奖励");
                var report = DungeonSettlementProtocolTests.Report(participants.Select((member, index) =>
                    (member.Id, checked((byte)(99 - index * 20)))).ToArray());
                bool storyWait = count == 4;
                if (storyWait)
                {
                    BeginStory(alpha, 1);
                    BeginStory(beta, 1);
                    BeginStory(participants[2], 2);
                    alpha.Send(191, [1, 1]);
                    That(All(alpha).Values.All(rows => rows.All(p => p is not { Kind: 0, Opcode: 170 or 34 or 35 })),
                        "一个成员先关闭对白，不能替另一成员恢复场景或开启结算");
                }
                var settled = new Dictionary<TcpPeer, WirePacket[]>();
                foreach (var peer in participants)
                {
                    // 实机每边191 [0,0]紧接自己的46，随后没有对应的191 [1,0]。
                    if (checkFrames) BeginStory(peer, 0);
                    peer.Send(46, report);
                    if (!ReferenceEquals(peer, participants[^1]) || storyWait)
                    {
                        That(All(peer).Values.All(rows => rows.All(p => p is not { Kind: 0, Opcode: 34 or 35 })) &&
                            fixture.Snapshot() == unsettled, "结果报告尚未收齐或有人仍在对白时不提前结算");
                        continue;
                    }
                    settled = All(peer);
                }
                if (storyWait)
                {
                    beta.Send(191, [1, 1]);
                    settled = All(beta);
                    foreach (var rows in settled.Values)
                    {
                        int resultAt = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 34 });
                        That(resultAt >= 2 && rows.Take(resultAt).Count(p => p is { Kind: 0, Opcode: 170, Body: [_, _, 1, 1] }) == 2,
                            "最后一人恢复后，双方先收到两人的剧情恢复，再收到结算");
                    }
                }
                else if (checkFrames)
                    That(settled.Values.All(rows => rows.Count(p => p is { Kind: 0, Opcode: 35 }) == 1 &&
                        rows.All(p => p is not { Kind: 0, Opcode: 170, Body: [_, _, 1, 0] })),
                        "复现实机类型0后直接报46：无需等待或补造191恢复，双方各结算一次");
                var initialCards = settled.ToDictionary(row => row.Key,
                    row => DungeonSettlementProtocolTests.CardRewards(row.Value.Single(p => p is { Kind: 0, Opcode: 35 }).Body));
                foreach (var peer in participants)
                {
                    int slot = Array.IndexOf(participants, peer);
                    var settledPackets = settled[peer];
                    That(U32(settledPackets.Single(p => p is { Kind: 0, Opcode: 35 }).Body, 65) == partyExperience[peer] &&
                        partyExperience[peer] > 0,
                        "结果页组队奖励等于本人各次已到账击杀通知的组队分量，重复死亡不累计");
                    var playResult = settledPackets.Single(p => p is { Kind: 0, Opcode: 34 }).Body;
                    That(playResult.Length == 9 + 7 * count && playResult[6] == 99 - slot * 20 && playResult[8] == count &&
                        Enumerable.Range(0, count).All(i => U16(playResult, 9 + 7 * i) == participants[i].Id) &&
                        settledPackets.Any(p => p is { Kind: 0, Opcode: 35 }), "真实多人报告选择本人行、按本人评分提交并发布完整名册与奖励");
                    var board = initialCards[peer];
                    That(Enumerable.Range(0, 8).All(i => board[0][i].SequenceEqual(initialCards[alpha][0][i]) &&
                        board[2][i].SequenceEqual(initialCards[alpha][2][i])) &&
                        Enumerable.Range(0, count).All(i => board[0][i].Length > 0 && (!checkFrames || board[2][i].Length > 0)),
                        "首份结算即带齐所有成员的免费牌和适用的黑钻附加牌");
                }
                string committedSettlement = fixture.Snapshot();
                alpha.Send(46, report);
                That(All(alpha).Values.All(rows => rows.All(p => p is not { Kind: 0, Opcode: 34 or 35 })) && fixture.Snapshot() == committedSettlement,
                    "多人原报告重放不再初始化任一人的界面，也不重复发奖");
                report[report.Length - 5] ^= 1;
                BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(report.Length - 4),
                    DfoServer.Network.Parsers.ClientBodyChecksum.Compute(report.AsSpan(0, report.Length - 4)));
                alpha.Send(46, report);
                That(All(alpha).Values.All(rows => rows.All(p => p is not { Kind: 0, Opcode: 34 or 35 })) && fixture.Snapshot() == committedSettlement,
                    "已冻结的多人报告即使检查值有效也不能更改");
                That(fixture.Query("SELECT count(*),count(DISTINCT instance_id) FROM character_dungeon_settlement_receipts") is [[long receiptCount, 1L]] && receiptCount == count,
                    "共享实例有两份角色结算且实例ID一致");
                foreach (var peer in participants)
                {
                    byte slot = checked((byte)Array.IndexOf(participants, peer));
                    peer.Send(69); Drain(peer);
                    peer.Send(70);
                    var cardStart = Drain(peer);
                    var rights = cardStart.Single(p => p is { Kind: 1, Opcode: 70 }).Body;
                    That(Enumerable.Range(0, 8).All(i => (U16(rights, 1 + i * 2) != ushort.MaxValue) == (i == slot)),
                        "翻牌资格只开放本人的原始队伍席位");
                    That(cardStart.All(p => p is not { Kind: 0, Opcode: 35 }) &&
                        (slot == 0 || cardStart.Any(p => p is { Kind: 1, Opcode: 71, Body: [1, ..] } &&
                            DungeonSettlementProtocolTests.CardMembers(p.Body)[0].Free == 0)),
                        "迟到打开翻牌页只同步已选席位，不重发初始牌面");
                    peer.Send(71, [0, 3]);
                    That(All(peer).Values.All(updates => updates.All(p => p is not { Kind: 0, Opcode: 34 or 35 } &&
                            (cardClock is null || p is not { Kind: 0, Opcode: 14 })) &&
                        updates.Any(p => p is { Kind: 1, Opcode: 71, Body: [1, ..] } &&
                            DungeonSettlementProtocolTests.CardMembers(p.Body)[slot].Free == slot)),
                        "每人独立选同一列免费牌，自己和队友只收到席位揭示，不重入结算");
                    string claimed = fixture.Snapshot();
                    peer.Send(71, [0, 3]);
                    That(Drain(peer).Any(p => p is { Kind: 1, Opcode: 71 }) && fixture.Snapshot() == claimed,
                        "重复领取本人牌不再次增加金币或物品");
                }
                if (checkFrames || count == 4) VerifyIndependentPaidCards();
                if (rejectRetry)
                {
                    foreach (string account in accounts)
                        That(DfoServer.Network.Management.DevelopmentGmClient.TryExecute(fixture.Options.GmPort,
                            $"account {account} infinite-fatigue off", out var restoredReply) && restoredReply == "OK {\"infiniteFatigue\":false}",
                            "结算时恢复队员的真实零疲劳，验证再挑战失败");
                    string entries = fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id");
                    string fatigue = fixture.Snapshot("SELECT * FROM character_fatigue ORDER BY character_id");
                    string assets = fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid");
                    alpha.Send(72, [1, 0]);
                    var returned = All(alpha);
                    foreach (var (peer, rows) in returned)
                    {
                        int inventory = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 14 });
                        int ack = Array.FindIndex(rows, p => p is { Kind: 1, Opcode: 72, Body: [1, 1, 2] });
                        That(inventory >= 0 && ack > inventory, "队长提前再挑战时，每个成员先收到本人已提交的翻牌资产");
                        BoosterTcpTests.Entry(rows[inventory].Body, 0, 0,
                            Convert.ToInt32(fixture.Query("SELECT gold FROM characters WHERE id=$p0", peer.Id)[0][0]));
                    }
                    That(returned.Values.All(rows => rows.Any(p => p is { Kind: 1, Opcode: 72, Body: [1, 1, 2] }) &&
                        rows.Any(p => p is { Kind: 0, Opcode: 24 }) && rows.All(p => p.Opcode is not (28 or 29))) &&
                        fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id") == entries &&
                        fixture.Snapshot("SELECT * FROM character_fatigue ORDER BY character_id") == fatigue &&
                        fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") == assets,
                        "成员疲劳不足时整队提交回城并确认选项2，不重复扣费、预留或发奖");
                    OpenSelection();
                    ReturnSelection();
                    alpha.Send(72, [1, 0]);
                    That(All(alpha).Values.All(rows => rows.All(p => p.Opcode is not (28 or 29))),
                        "退场后的旧再挑战不会安装新副本");
                    return;
                }
                alpha.Send(72, [1, count == 2 ? (byte)0 : (byte)1]);
                var result = All(alpha);
                That(result.Values.All(rows => rows.Any(p => p is { Kind: 1, Opcode: 72 })), "队长结算操作向全员确认真实结果");
                if (count == 2)
                {
                    foreach (var rows in result.Values)
                    {
                        CheckRoster(rows, 28);
                        That(rows.Any(p => p is { Kind: 0, Opcode: 29 }), "再挑战建立新的共享地图");
                    }
                    alpha.Send(37, new byte[8]); Drain(alpha);
                    beta.Dispose();
                    // 队员在加载阶段断线，剩余已就绪成员必须被释放；等待由真实通知驱动。
                    alpha.Expect(0, 6);
                    alpha.Expect(0, 26, [0]);
                    alpha.Expect(1, 37, [1]); alpha.Expect(0, 30);
                    Drain(alpha);
                    byte[] soloMap = result[alpha].Single(packet => packet is { Kind: 0, Opcode: 29 }).Body;
                    int soloTarget = Enumerable.Range(0, soloMap[18]).Select(index => 19 + index * 22)
                        .First(offset => soloMap[offset + 13] != 9 && soloMap[offset + 14] == 0);
                    alpha.Send(39, FormalDungeonTcpTests.Death(U16(soloMap, soloTarget + 6), alpha.Id, soloMap[soloTarget + 12]));
                    var soloKill = Drain(alpha).Single(packet => packet is { Kind: 0, Opcode: 37 }).Body;
                    That(U32(soloKill, 9) == 0, "队员离场后单人击杀不沿用入场时人数或旧队伍分量");
                    alpha.Send(42);
                    That(Drain(alpha).Any(p => p is { Kind: 1, Opcode: 42, Body: [1] }), "队员掉线后剩余成员可正常退场");
                }
                else
                {
                    foreach (var rows in result.Values) CheckRoster(rows, 27);
                    That(result.Values.All(rows => rows.Any(p => p is { Kind: 0, Opcode: 27 })), "结算返回选图使四人保持同一阶段");
                    ReturnSelection();
                    OpenSelection();
                    ReturnSelection();
                }
                Console.WriteLine($"INFO 组队{count}人真实消耗品拾取槽断言命中 {consumablePickups} 次（随机掉落；0次不代表覆盖）");
                return;
            }
            var next = maze.StaticTopology.Links!.SelectMany(link => new[] { (link.First, link.Second), (link.Second, link.First) })
                .Where(edge => edge.Item1 == point).Select(edge => edge.Item2).OrderBy(p => visited.Contains(p)).First();
            byte[] move = new byte[100]; move[0] = checked((byte)next.X); move[1] = checked((byte)next.Y);
            var moving = room == 0 ? alpha : beta;
            moving.Send(45, move);
            var moved = All(moving);
            map = moved[alpha].Single(p => p is { Kind: 0, Opcode: 29 }).Body;
            foreach (var rows in moved.Values)
                Bytes(map, rows.Single(p => p is { Kind: 0, Opcode: 29 }).Body, "队员触门使全员进入同一下一房间");
        }

        void VerifyIndependentPaidCards()
        {
            var instanceId = (string)fixture.Query("SELECT instance_id FROM character_dungeon_settlement_receipts WHERE character_id=$p0", alpha.Id).Single()[0]!;
            foreach (var peer in participants) Drain(peer);
            var goldBefore = participants.ToDictionary(peer => peer.Id,
                peer => (long)fixture.Query("SELECT gold FROM characters WHERE id=$p0", peer.Id)[0][0]!);
            foreach (var peer in participants) peer.Send(71, [1, 1]);
            var published = All(alpha);
            foreach (var peer in participants) published[peer] = [.. published[peer], .. Drain(peer)];
            var claims = fixture.Query("SELECT character_id FROM character_dungeon_card_options WHERE instance_id=$p0 AND paid_reward_json IS NOT NULL", instanceId);
            That(claims.Length == count && published.Values.All(packets => packets.All(p =>
                p is not { Kind: 1, Opcode: 71, Body: [0, ..] })),
                "同时选择同一位置的付费牌全部成功，各人都有独立领取回执");
            var rows = new List<(byte Free, byte Paid, (uint Item, uint Count)[] Items)[]>();
            var expectedPaid = new List<(uint Item, uint Count)[]>();
            foreach (var peer in participants)
            {
                var events = published[peer].Where(p => p is { Kind: 1, Opcode: 71, Body: [1, ..] })
                    .Select(p => DungeonSettlementProtocolTests.CardMembers(p.Body)).ToArray();
                That(events.Length == count && events.Select(members => members.Count(member => member.Paid != byte.MaxValue))
                    .SequenceEqual(Enumerable.Range(1, count)),
                    "连续快速翻牌时每次提交均向每位成员排队通知，不只收到最后一份汇总快照");
                rows.Add(events[^1]);
                var amounts = fixture.Query("SELECT paid_cost,json_extract(paid_reward_json,'$.Gold'),paid_reward_json FROM character_dungeon_card_options WHERE character_id=$p0 AND instance_id=$p1", peer.Id, instanceId);
                That(amounts is [[long cost, long gain, string]] && fixture.Query("SELECT gold FROM characters WHERE id=$p0", peer.Id) is [[long after]] &&
                    after == goldBefore[peer.Id] - cost + gain,
                    "每人只扣自己的费用、增加自己的奖励金币，不影响其他成员");
                using var reward = System.Text.Json.JsonDocument.Parse((string)amounts.Single()[2]!);
                var expectedItems = new List<(uint Item, uint Count)>();
                // 独立读取已提交核心，按合同合并同ID数量；装备Value是品级，不是件数。
                foreach (var field in new[] { "Item", "ExtraItem", "HopeEquipment", "HopeSealingItem", "TayberrsWish" })
                {
                    if (!reward.RootElement.TryGetProperty(field, out var item) || item.ValueKind == System.Text.Json.JsonValueKind.Null) continue;
                    uint itemId = checked((uint)item.GetProperty("ItemId").GetInt32());
                    var kind = (DfoServer.GameWorld.Items.ItemKind)item.GetProperty("Kind").GetByte();
                    bool stackable = kind is DfoServer.GameWorld.Items.ItemKind.Consumable or DfoServer.GameWorld.Items.ItemKind.Material or
                        DfoServer.GameWorld.Items.ItemKind.Quest or DfoServer.GameWorld.Items.ItemKind.CreatureConsumable or
                        DfoServer.GameWorld.Items.ItemKind.Emblem or DfoServer.GameWorld.Items.ItemKind.Profession or
                        DfoServer.GameWorld.Items.ItemKind.GuardianGem or DfoServer.GameWorld.Items.ItemKind.Rune;
                    uint quantity = stackable ? checked((uint)item.GetProperty("Value").GetInt32()) : 1u;
                    int index = expectedItems.FindIndex(entry => entry.Item == itemId);
                    if (index < 0) expectedItems.Add((itemId, quantity));
                    else expectedItems[index] = (itemId, checked(expectedItems[index].Count + quantity));
                }
                uint gold = checked((uint)reward.RootElement.GetProperty("Gold").GetInt32());
                // 全空牌没有条目；有物品时即使金币为0，也必须保留首项金币槽。
                expectedPaid.Add(gold == 0 && expectedItems.Count == 0 ? [] : [(0, gold), .. expectedItems]);
            }
            That(rows.All(members => Enumerable.Range(0, count).All(slot => members[slot].Free == slot && members[slot].Paid == slot &&
                    members[slot].Items.SequenceEqual(expectedPaid[slot]))) && rows.All(members => Enumerable.Range(0, 8).All(slot =>
                    members[slot].Free == rows[0][slot].Free && members[slot].Paid == rows[0][slot].Paid &&
                    members[slot].Items.SequenceEqual(rows[0][slot].Items))),
                "各客户端完整成员归属和付费奖励与各人本实例已提交回执精确一致，不因选择相同位置而覆盖结果");
            That(published.Values.All(packets => packets.All(p => p is not { Kind: 0, Opcode: 34 or 35 })),
                "连续付费翻牌也不重播结算或替换初始免费及黑钻牌面");
            string claimed = fixture.Snapshot();
            beta.Send(71, [2, 1]);
            That(Drain(beta).Any(p => p is { Kind: 1, Opcode: 71, Body: [1, ..] }) && fixture.Snapshot() == claimed,
                "已领取付费列重复请求只回放，不再扣费或发奖");
            beta.Send(71, [1, 0]);
            That(Drain(beta).Any(p => p is { Kind: 1, Opcode: 71, Body: [0, 0, 0] }) && fixture.Snapshot() == claimed,
                "已取得一张付费牌不能改选第二张，拒绝后资产保持不变");


        }
        throw new InvalidOperationException("FAIL 共享普通副本未在有界路线内完成");

        void SelectFrame(int frame, bool dungeon)
        {
            alpha.Send(1573, Build(w => { w.Write(0); w.Write(frame); w.Write(new byte[36]); }));
            var updates = All(alpha);
            That(updates[alpha].Any(p => p is { Kind: 1, Opcode: 1573 } && p.Body[0] == 1),
                "组队中选择真实账号边框成功，副本不被城镇门禁误拒绝");
            CheckFrameUpdates(updates, frame, dungeon);
        }

        void CheckFrameUpdates(Dictionary<TcpPeer, WirePacket[]> updates, int frame, bool dungeon)
        {
            foreach (var rows in updates.Values)
            {
                int actor = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 2 });
                int roster = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 9 });
                That(actor >= 0 && roster > actor && rows[roster].Body[9] == 2,
                    "真实边框先更新角色公开数据再发送成员名册，不要求退队重组");
                WeaponSkinTcpTests.AssertFrameActor(rows[actor], frame, alpha.Id);
                That(rows.Count(p => p is { Kind: 0, Opcode: 2 }) == 1 &&
                    rows.All(p => p.Kind != 0 || p.Opcode is not (11 or 26 or 153)),
                    "单项边框刷新不发送完整Player、端点、host或100%血蓝");
                int sceneOffset = 132 + checked((int)U32(rows[actor].Body, 123));
                That(rows[actor].Body[sceneOffset] == (dungeon ? 1 : 0), "边框刷新保留真实城镇或副本场景");
                That(rows[actor].Body[^18] == (dungeon ? 0 : 100),
                    "队伍边框及到期的Actor→成员增量保持场景血蓝字段，无需153补包，也不把城镇满血值写进副本");
            }
        }

        void OpenSelection(bool direct = false)
        {
            alpha.Send(15, BitConverter.GetBytes(direct ? 3u : 0u));
            foreach (var peer in participants)
            {
                var opened = Drain(peer);
                That(opened.Any(p => p is { Kind: 1, Opcode: 15, Body: [1] }) &&
                    opened.Count(p => p is { Kind: 0, Opcode: 27, Body.Length: 42 }) == 1,
                    "普通和指定3号副本的城镇直入都为全员建立一次选择场景，不限定3541");
                var players = opened.Where(p => p is { Kind: 0, Opcode: 2 } && p.Body[0] == 1).ToArray();
                That(players.Length == count && players.Select(p => U16(p.Body, 22)).ToHashSet().SetEquals(participants.Select(p => p.Id)),
                    "选图完整安装所有成员战斗属性与技能，角色ID未套用其他客户端偏移");
                That(opened.All(p => p is not { Kind: 0, Opcode: 6 }) && opened.Any(p =>
                    p is { Kind: 0, Opcode: 3, Body.Length: 7 } && p.Body[0] == 2 && U16(p.Body, 1) != peer.Id &&
                    p.Body[3] == 1 && U16(p.Body, 1) == U16(p.Body, 4) && p.Body[6] == 0),
                    "普通组队选图双向隐藏城镇实体，不发送销毁Actor及队伍引用的通知");
                CheckRoster(opened, 27);
                int host = Array.FindIndex(opened, p => p is { Kind: 0, Opcode: 26, Body: [0] });
                That(host >= 0 && host < Array.FindIndex(opened, p => p is { Kind: 0, Opcode: 27 }),
                    "重复选图及通关回城后无需交换队长，仍先同步真实主机再打开全员选图");
            }
        }

        void ReturnSelection()
        {
            alpha.Send(132);
            That(All(alpha).Values.All(rows => rows.Any(p => p is { Kind: 1, Opcode: 132, Body: [1] }) &&
                rows.Any(p => p is { Kind: 0, Opcode: 24 })), "队长取消选图，全员确认返回原城镇");
        }

        void CheckRoster(WirePacket[] rows, ushort transition)
        {
            int roster = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 9 });
            int lastPlayer = Array.FindLastIndex(rows, p => p is { Kind: 0, Opcode: 2 });
            int endpointBefore = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 11 });
            int endpointAfter = Array.FindLastIndex(rows, p => p is { Kind: 0, Opcode: 11 });
            int realtime = Array.FindIndex(rows, p => p is { Kind: 0, Opcode: 153 });
            int host = Array.FindLastIndex(rows, p => p is { Kind: 0, Opcode: 26 });
            int scene = Array.FindIndex(rows, p => p.Kind == 0 && p.Opcode == transition);
            That(lastPlayer >= 0 && endpointBefore > lastPlayer && roster > endpointBefore && endpointAfter > roster &&
                realtime > endpointAfter && host > realtime && scene > host,
                "角色更新后先恢复端点，再同步名册、端点、实时信息和主机，最后切换场景");
            var endpoints = rows[endpointBefore].Body;
            Bytes(endpoints, rows[endpointAfter].Body, "名册前后恢复同一批真实端点");
            That(endpoints.Length == 1 + count * 22 && endpoints[0] == count, "端点覆盖所有组队成员");
            for (int slot = 0; slot < count; slot++)
            {
                int offset = 1 + slot * 22;
                That(U16(endpoints, offset) == participants[slot].Id && U32(endpoints, offset + 2) == 0x0100007f &&
                    U32(endpoints, offset + 6) == 0x0100007f &&
                    BinaryPrimitives.ReadUInt16BigEndian(endpoints.AsSpan(offset + 10)) == 30000 + slot &&
                    U32(endpoints, offset + 12) != 0,
                    "名册创建peer前已有对应角色的实际内外地址、端口与非零登录关联账号");
            }
            var body = rows[roster].Body;
            // 独立按S5A9读宽消费完整名册，不能仅验证存在opcode9或复用生产Builder自证。
            That(U16(body) == 1 && U16(body, 2) == 9999 && body[9] == 0, "重绑使用完整有效队伍名册");
            int at = checked(17 + (int)U32(body, 13) + 24);
            That(body[at++] == count, "名册覆盖全部成员而非只有本人");
            for (byte slot = 0; slot < count; slot++, at += 8)
                That(body[at] == slot && U16(body, at + 1) == participants[slot].Id,
                    "每个队伍槽重新绑定原角色ID，包含队长及接收者");
            That(body.Length == at + 10 && body[at] == 0 && body[at + 2] == 0,
                "名册无跨频道附加成员，真实队长仍为槽0且完整消费正文");
        }
    }

    internal static WirePacket[] Drain(TcpPeer peer)
    {
        peer.SendBarrier();
        var rows = new List<WirePacket>();
        for (int i = 0; i < 200; i++)
        {
            var packet = peer.Read();
            if (packet is { Kind: 1, Opcode: 1347 }) { Bytes(packet.Body, [1], "组队TCP屏障"); return rows.ToArray(); }
            That(packet.Kind == 0 || packet.Opcode is 10 or 11 or 12 or 13 or 14 or 15 or 16 or 29 or 31 or 33 or 34 or 37 or 41 or 43 or 45 or 46 or 69 or 70 or 71 or 72 or 42 or 132 or 905 or 1002 or 1652 or 1573 or 1734,
                $"组队批量投影只包含已登记的应答或通知，实际{packet.Kind}/{packet.Opcode}");
            rows.Add(packet);
        }
        throw new InvalidOperationException("FAIL 组队通知超过有界预算");
    }
}
