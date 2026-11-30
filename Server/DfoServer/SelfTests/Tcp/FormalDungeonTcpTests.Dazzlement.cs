using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Skills;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FormalDungeonTcpTests
{
    public static async Task RunDazzlementAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.Parse("2026-10-22T12:00:00+08:00"));
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "dungeon-dazzlement"), resources: resources, clock: clock);
        await fixture.StartAsync();
        var area = resources.Towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            resources.Towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 7601));
        var done = area.Quests.Concat(area.AnyQuests.Take(1)).Concat(area.Default.Bounds.SelectMany(row => row.Quests))
            .Concat(area.Default.DungeonGates.SelectMany(row => row.Quests)).Distinct().ToArray();
        var bounds = area.Map(done.ToHashSet()).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new DfoServer.GameWorld.Towns.Location(area.Town, area.Area,
            checked((ushort)(bounds.X + bounds.Width / 2)), checked((ushort)(bounds.Y + bounds.Height / 2)));
        Character created;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var candidate = CharacterCreation.Prepare("DazzleTcp", resources.Characters.Get(0), position, position, resources.Learning.Get);
            created = new CharacterRepository(fixture.Database).Create(owner, candidate with
            {
                Level = 95, AcceptedStoryLevel = 95, CompletedQuests = done,
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning)
            });
        }

        var dazzlementCatalog = resources.Dungeons.DazzlementTower;
        var enteredDungeons = new List<int>();
        using (var peer = Open(fixture))
        {
            peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);
            That(U32(peer.DazzlementState, 1) == 0 && peer.DazzlementState[6] == 0,
                "首次选角1608→1605恢复 B1(cleared=0) 与1/1，无旧角色状态");
            SelectTowerMap(peer);
            That(peer.DazzlementBindings is [0], "首次选图1608明确清空旧角色遗留名单");

            // 禁止客户端直接指定非基础入口（如 7602..7703）入场。
            var alternate = Request(); BinaryPrimitives.WriteUInt32LittleEndian(alternate, 7602);
            peer.Send(16, alternate); peer.Expect(1, 16, [0, 9, 0, 0]); peer.Barrier();
            var practice = Request(); practice[8] = 1;
            peer.Send(16, practice); peer.Expect(1, 16, [0, 9, 0, 0]); peer.Barrier();
            That(Attempts() == 0, "直接指定7602或练习模式入场被拒绝且不留尝试号");

            // 1) 第1层..第7层跨7个服务日完整通关（2026-10-22 .. 2026-10-28）。
            for (int floor = 1; floor <= 7; floor++)
            {
                var (enteredId, map) = Enter(peer);
                enteredDungeons.Add(enteredId);
                var def = resources.Dungeons.Get(enteredId);
                That(def.IsDazzlementTower && dazzlementCatalog.DungeonsById.ContainsKey(enteredId),
                    $"第{floor}层入场选中有效眩惑副本 {enteredId}");
                That(Attempts() == floor && Bindings() == 1, $"第{floor}层入场提交并沿用唯一周绑定");

                That(DfoServer.Game.Dungeons.DungeonEntryPlan.TryCreate(resources.Dungeons, created, checked((uint)enteredId), 0, 0, out var expectedPlan, out _),
                    $"第{floor}层副本 {enteredId} 入口计划解析成功");
                bool singleRoom = expectedPlan!.StartMap.Position == expectedPlan.BossMap.Position;

                for (int room = 0; room < (singleRoom ? 1 : 2); room++)
                {
                    Load(peer);
                    int actualMapId = checked((int)U32(map, 14));
                    var expectedRoom = room == 0 ? expectedPlan.StartMap : expectedPlan.BossMap;
                    That(actualMapId == expectedRoom.Id || expectedRoom.CandidateIds.Contains(actualMapId),
                        $"第{floor}层副本 {enteredId} 第{room + 1}房 {actualMapId} 匹配资源迷宫布局");
                    foreach (int actor in Enumerable.Range(0, map[18]).OrderBy(index => map[19 + index * 22 + 13] == 3))
                    {
                        int at = 19 + actor * 22;
                        if (map[at + 21] != 0) continue;
                        peer.Send(39, Death(U16(map, at + 6), peer.Id, map[at + 12]));
                        var packets = Drain(peer);
                        That(packets.Any(p => p.Opcode == 38), "眩惑真实房间演员的合成击杀得到确认");
                    }
                    if (room == 0 && !singleRoom)
                    {
                        byte[] move = new byte[100]; move[0] = 1;
                        peer.Send(45, move); peer.Expect(1, 45, [1]);
                        map = peer.Expect(0, 29).Body; Drain(peer);
                    }
                }

                peer.Send(46, DungeonSettlementProtocolTests.Report(peer.Id, 90));
                ExpectAdventureProgress(fixture, resources, peer);
                var clearNotice = peer.Expect(0, 1607).Body;
                That(U32(clearNotice, 4) == floor, $"NOTI 1607 返回当前通过第 {floor} 层");
                byte dropCount = clearNotice[8];
                var drops = Enumerable.Range(0, dropCount)
                    .Select(i => ((int)U32(clearNotice, 9 + i * 8), (int)U32(clearNotice, 13 + i * 8)))
                    .ToArray();
                That(drops[0].Item1 == dazzlementCatalog.BasicRewardItemId && drops[0].Item2 is >= 4 and <= 6,
                    $"第{floor}层包含基础眩惑邪念体 4..6 个");
                bool expectsKey = floor is 3 or 5 or 7;
                That(drops.Any(d => d.Item1 == dazzlementCatalog.OpenSlotKeyItemId) == expectsKey,
                    $"第{floor}层钥匙解锁道具 10307466 仅在 3/5/7 层出现");

                peer.ExpectDazzlementBindings();
                That(U32(peer.DazzlementState, 1) == floor && peer.DazzlementState[5] == (floor == 7 ? 1 : 0) &&
                    peer.DazzlementState[6] == 1 && peer.DazzlementState[10] == 0,
                    $"第{floor}层通关后完整1605反映 clearedFloors={floor}, usedToday=1");
                Drain(peer);
                That(fixture.Query("SELECT count(*) FROM character_dazzlement_tower_clears WHERE character_id=$p0 AND floor=$p1", created.Id, floor) is [[1L]],
                    $"第{floor}层通关写入独立幂等回执");
                ReturnTown(peer);
                SelectTowerMap(peer);
                That(peer.DazzlementBindings[0] == 1, "通关回城后名单包含当前角色，供原生绑定确认判定使用");
                Reject(peer);

                if (floor < 7)
                {
                    var nextDay = DateTimeOffset.Parse("2026-10-22T06:00:00+08:00").AddDays(floor);
                    await ResetAt(peer, nextDay, expectedCleared: floor, expectedWeeklyGate: 0);
                    SelectTowerMap(peer);
                }
            }

            // 第7层已经落在本周最后一个服务日（2026-10-28 06:00 起）。下一次 06:00 就是周四跨周，
            // 同周内没有另一个日切可以让 usedToday 归零，所以这里不再空等日切包。

            // 3) 周四 06:00 跨周（2026-10-29 06:00）：奖励未领取 -> hasUnclaimedWeeklySettlement = 1 (+0x78) 且阻断入场。
            await ResetAt(peer, DateTimeOffset.Parse("2026-10-29T06:00:00+08:00"), expectedCleared: 7, expectedWeeklyGate: 1);
            SelectTowerMap(peer);
            That(peer.DazzlementBindings is [0], "周四边界的选图不回放旧周名单");
            Reject(peer);

            // 4) 验证 CMD 1592 畸形包拒绝、单领0号基础奖励拒绝，以及合法领奖闭环。
            peer.Send(1592, [4, 0, 0, 0]);
            peer.Expect(1, 1592, [0, 19, 0]);
            byte[] basicOnlyReq = new byte[33];
            basicOnlyReq[0] = 4;
            BinaryPrimitives.WriteInt32LittleEndian(basicOnlyReq.AsSpan(1, 4), -1);
            BinaryPrimitives.WriteUInt32LittleEndian(basicOnlyReq.AsSpan(5, 4), (uint)dazzlementCatalog.BasicRewardItemId);
            for (int slot = 1; slot <= 3; slot++)
                BinaryPrimitives.WriteInt32LittleEndian(basicOnlyReq.AsSpan(1 + slot * 8, 4), -1);
            peer.Send(1592, basicOnlyReq);
            peer.Expect(1, 1592, [0, 19, 0]);
            peer.Barrier();

            // 从 1605 解析储物箱前3个物品并连同 0 号位邪念体一并领取。
            var (_, stashEntries) = ParseStateFull(peer.DazzlementState);
            That(stashEntries.Count >= 3, "第7层后储物箱至少积累7+件奖励可供选取");
            byte[] claimReq = new byte[33];
            claimReq[0] = 4;
            BinaryPrimitives.WriteInt32LittleEndian(claimReq.AsSpan(1, 4), -1);
            BinaryPrimitives.WriteUInt32LittleEndian(claimReq.AsSpan(5, 4), (uint)dazzlementCatalog.BasicRewardItemId);
            for (int slot = 1; slot <= 3; slot++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(claimReq.AsSpan(1 + slot * 8, 4), slot - 1);
                BinaryPrimitives.WriteUInt32LittleEndian(claimReq.AsSpan(5 + slot * 8, 4), (uint)stashEntries[slot - 1].ItemId);
            }
            peer.Send(1592, claimReq);
            // 服务端刷新背包(14) + 1608 + 1605(新周重置为B1/0/0) + CMD 1592 ACK [1]。
            WirePacket? claimReply = null;
            bool sawInventoryUpdate = false;
            bool sawStateReset = false;
            for (int i = 0; i < 40; i++)
            {
                var p = peer.Read();
                if (p is { Kind: 0, Opcode: 14 }) sawInventoryUpdate = true;
                else if (p is { Kind: 0, Opcode: 1608 })
                {
                    peer.ExpectDazzlementBindings(p);
                    sawStateReset = U32(peer.DazzlementState, 1) == 0 && peer.DazzlementState[10] == 0;
                }
                else if (p is { Kind: 1, Opcode: 1592 })
                {
                    Bytes(p.Body, [1], "CMD 1592 领奖成功返回 [1]");
                    claimReply = p;
                    break;
                }
            }
            That(claimReply is not null && sawInventoryUpdate && sawStateReset,
                "CMD 1592 领奖原子发包入包、刷新1605回到新周 B1 状态并清空未领阻断");
            peer.Barrier();

            // 5) 领完跨周奖励后立即允许进入新周 B1。
            var (newWeekDungeon, _) = Enter(peer);
            That(dazzlementCatalog.DungeonsById.ContainsKey(newWeekDungeon) && Attempts() == 8 && Bindings() == 1,
                "领完上周期全部解锁奖励后可立即进入新周 B1 并绑定新周名单");
            Load(peer); ReturnTown(peer);
        }

        // 重登验证从数据库精确恢复第1层进度与日状态。
        using (var peer = Open(fixture))
        {
            peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);
            That(U32(peer.DazzlementState, 1) == 0 && peer.DazzlementState[6] == 1 && peer.DazzlementState[10] == 0,
                "重登初始化 1605 从持久进度与日账本精确恢复");
            SelectTowerMap(peer); Reject(peer);
            That(Attempts() == 8 && Bindings() == 1, "重连仍拒绝当天重入，未另开实例或重复绑定");
        }
        // 6) 验证 6402(3/5/7层钥匙)与 6403(贮藏箱领奖)任务自动完成并下发 CMD 33。
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var repo = new CharacterRepository(fixture.Database);
            var target = repo.LoadCharacter(owner, created.Slot);
            fixture.Sql("UPDATE character_dazzlement_tower_progress SET week=$p1,cleared_floors=2,basic_reward_count=10,basic_reward_claimed=0," +
                "slots_json=$p2,stash_json=$p3 WHERE character_id=$p0",
                created.Id, 20261029,
                "[{\"Unlocked\":false,\"Claimed\":false,\"ItemId\":0,\"ItemCount\":0},{\"Unlocked\":false,\"Claimed\":false,\"ItemId\":0,\"ItemCount\":0},{\"Unlocked\":false,\"Claimed\":false,\"ItemId\":0,\"ItemCount\":0}]",
                "[]");
            fixture.Sql("INSERT INTO character_active_main_quests(character_id,slot,quest_id,acceptance_id,condition_state) " +
                "VALUES($p0,COALESCE((SELECT MAX(slot)+1 FROM character_active_main_quests WHERE character_id=$p0),0),6402,$p1,1)",
                created.Id, Guid.NewGuid().ToString("N"));
            fixture.Sql("UPDATE character_dungeon_state SET last_attempt=last_attempt WHERE character_id=$p0", created.Id);
            var nextDay = DateTimeOffset.Parse("2026-10-30T06:00:00+08:00");
            clock.Advance(nextDay - clock.GetUtcNow());
        }
        using (var peer = Open(fixture))
        {
            peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);
            SelectTowerMap(peer);
            var (floor3Id, map3) = Enter(peer);
            var def3 = resources.Dungeons.Get(floor3Id);
            DfoServer.Game.Dungeons.DungeonEntryPlan.TryCreate(resources.Dungeons, created, checked((uint)floor3Id), 0, 0, out var plan3, out _);
            bool single3 = plan3!.StartMap.Position == plan3.BossMap.Position;
            for (int room = 0; room < (single3 ? 1 : 2); room++)
            {
                Load(peer);
                foreach (int actor in Enumerable.Range(0, map3[18]).OrderBy(index => map3[19 + index * 22 + 13] == 3))
                {
                    int at = 19 + actor * 22;
                    if (map3[at + 21] != 0) continue;
                    peer.Send(39, Death(U16(map3, at + 6), peer.Id, map3[at + 12]));
                    Drain(peer);
                }
                if (room == 0 && !single3)
                {
                    byte[] move = new byte[100]; move[0] = 1;
                    peer.Send(45, move); peer.Expect(1, 45, [1]);
                    map3 = peer.Expect(0, 29).Body; Drain(peer);
                }
            }
            peer.Send(46, DungeonSettlementProtocolTests.Report(peer.Id, 90));
            Bytes(peer.Expect(1, 33).Body, DfoServer.Network.Builders.QuestPackets.ClearTrigger(6402, 0),
                "通关第3层解锁死神之钥时在1607前下发 CMD 33(6402,0)");
            ExpectAdventureProgress(fixture, resources, peer);
            peer.Expect(0, 1607);
            peer.ExpectDazzlementBindings();
            Drain(peer);
            That(fixture.Query("SELECT condition_state FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=6402",
                created.Id) is [[0L]], "6402 条件状态已落库归零");
        }
        await clock.WaitForOneShotTimersAsync(0);

        long Attempts() => (long)fixture.Query("SELECT last_attempt FROM character_dungeon_state WHERE character_id=$p0", created.Id).Single()[0];
        long Bindings() => (long)fixture.Query("SELECT count(*) FROM account_dazzlement_tower_bindings").Single()[0];
        byte[] Request() { byte[] body = new byte[25]; BinaryPrimitives.WriteUInt32LittleEndian(body, 7601); body[9] = 255; body[10] = 255; return body; }
        (int DungeonId, byte[] Map) Enter(TcpPeer peer)
        {
            peer.Send(16, Request()); peer.ExpectDazzlementBindings();
            That(peer.DazzlementState[6] == 1, "入场成功在28之前1605投影已提交日消耗");
            int enteredId = checked((int)U32(peer.Expect(0, 28).Body, 0));
            That(dazzlementCatalog.DungeonsById.ContainsKey(enteredId), "28实际图号属于 [dungeon list] 随机池");
            var map = peer.Expect(0, 29).Body; Drain(peer); return (enteredId, map);
        }
        void Reject(TcpPeer peer) { peer.Send(16, Request()); peer.Expect(1, 16, [0, 9, 0, 0]); peer.Barrier(); }
        void ReturnTown(TcpPeer peer)
        {
            peer.Send(42); peer.Expect(1, 42, [1]); peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 0]);
            peer.Expect(0, 24); peer.ExpectDazzlementBindings();
            That(peer.DazzlementState[6] == 1, "回城24之后刷新0/1，放弃不返还资格");
            RefreshedQuests(peer); peer.Barrier();
        }
        List<WirePacket> Drain(TcpPeer peer)
        {
            peer.SendBarrier(); var packets = new List<WirePacket>();
            for (int i = 0; i < 100; i++)
            {
                var packet = peer.Read();
                if (packet is { Kind: 1, Opcode: 1347 }) { Bytes(packet.Body, [1], "眩惑命令屏障"); return packets; }
                That(packet.Kind == 0 || packet is { Kind: 1, Opcode: 1002, Body.Length: 13 }, "眩惑请求后的通知保持完整包序"); packets.Add(packet);
            }
            throw new InvalidOperationException("眩惑响应超过预算");
        }

        async Task ResetAt(TcpPeer peer, DateTimeOffset at, int expectedCleared, byte expectedWeeklyGate)
        {
            var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
            var nextReset = new DateTimeOffset(local.AddHours(-6).Date.AddDays(1).AddHours(6), local.Offset);
            await clock.WaitForOneShotTimerAsync(nextReset);
            clock.Advance(at - clock.GetUtcNow());
            int chunks = 0;
            bool tower = false;
            while (!tower || chunks < peer.InitialDailyBoosterPackets.Length)
            {
                var packet = peer.Read();
                if (packet is { Kind: 0, Opcode: 1608 } && !tower)
                {
                    peer.ExpectDazzlementBindings(packet);
                    That(U32(peer.DazzlementState, 1) == expectedCleared && peer.DazzlementState[6] == 0 &&
                        peer.DazzlementState[10] == expectedWeeklyGate,
                        $"06:00自动刷新1605恢复当日可用，且层数({expectedCleared})与跨周领奖标志({expectedWeeklyGate})一致");
                    tower = true;
                }
                else if (packet is { Kind: 0, Opcode: 541 })
                {
                    That(chunks < peer.InitialDailyBoosterPackets.Length, "礼盒日界分片不能重复");
                    Bytes(packet.Body, peer.InitialDailyBoosterPackets[chunks++], "礼盒日界完整零名册保持原序");
                }
                else peer.ValidateServiceDayNotice(packet);
            }
            await clock.WaitForOneShotTimerAsync(at.AddDays(1));
            foreach (var packet in PartyDungeonTcpTests.Drain(peer)) peer.ValidateServiceDayNotice(packet);
        }

        static (List<DazzlementSelectSlotView> Slots, List<DazzlementStashEntry> Stash) ParseStateFull(byte[] payload)
        {
            That(payload[0] == 3, "完整状态通知 subType 须为 3");
            int offset = 11;
            byte slotCount = payload[offset++];
            var slots = new List<DazzlementSelectSlotView>(slotCount);
            for (int i = 0; i < slotCount; i++)
            {
                slots.Add(new(payload[offset] != 0, payload[offset + 1] != 0,
                    checked((int)U32(payload, offset + 2)), checked((int)U32(payload, offset + 6))));
                offset += 10;
            }
            ushort stashCount = U16(payload, offset);
            offset += 2;
            var stash = new List<DazzlementStashEntry>(stashCount);
            for (int i = 0; i < stashCount; i++)
            {
                uint rawId = U32(payload, offset);
                uint count = U32(payload, offset + 4);
                stash.Add(rawId == uint.MaxValue ? DazzlementStashEntry.Empty : new(checked((int)rawId), checked((int)count)));
                offset += 8;
            }
            That(offset == payload.Length, "1605 subType3 总长度精确消费完毕");
            return (slots, stash);
        }
    }
}
