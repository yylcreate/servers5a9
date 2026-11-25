using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.Game.Session;
using DfoServer.Game.Raids;
using DfoServer.Game.Town;
using DfoServer.Network;
using DfoServer.Network.Protocol;
using Microsoft.Data.Sqlite;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Parsers;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

// 匹配原生确认窗：只用36进入遭遇，不能靠假客户端补15/16掩盖入口缺失。
internal static partial class FiendwarAreaEntryTcpTests
{
    internal static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        foreach (bool guide in new[] { false, true })
            await VerifyAsync(source, Path.Combine(root, guide ? "guide" : "normal"), resources, guide);
        foreach (int probe in new[] { 1, 2, 3, 4, 5, 6 })
            await VerifyAsync(source, Path.Combine(root, "boundary" + probe), resources, false, probe);
    }

    static async Task VerifyAsync(ServerOptions source, string root, TcpTestResources resources, bool guide, int probe = 0)
    {
        var clock = new LukeRaidClockTests.Clock();
        await using var fixture = new TcpTestFixture(source, root, resources: resources, clock: clock);
        await fixture.StartAsync();
        var repository = new CharacterRepository(fixture.Database);
        int memberCount = guide || probe == 5 ? 1 : 4;
        for (int index = 0; index < memberCount; index++)
        {
            using var owner = new AccountOwners().Acquire("fwareaentry" + index, () => { });
            var point = new Location(38, 0, 629, 196);
            var candidate = CharacterCreation.Prepare("FwAreaEntry" + index, resources.Characters.Get(0), point, point, resources.Learning.Get);
            var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
            var character = repository.Create(owner, candidate with
                { Level = 95, AcceptedStoryLevel = 95, CompletedQuests = [8672], InitialLearning = learning });
            var items = resources.ItemResources;
            InventoryService.Commit(repository, owner, character,
                new InventoryService(items.Items, items.GoldLimits, items.EpicPieces).Grant(character,
                    [new(10306760, 2), new(10309054, 2)]));
        }
        var modes = RaidCatalog.Load(resources.Archive).PrepareResources(resources.Archive,
            SelfTestCatalogs.Dungeons(resources.Archive), resources.ItemResources.Items).Find(2)!.Resources!;
        var activeMode = guide ? modes.FiendwarGuide! : modes;
        var script = activeMode.Fiendwar!;
        var members = new List<TcpPeer>();
        var enemyAreas = new HashSet<int>();
        var monsterAreas = new HashSet<int>();
        var boardUsers = new Dictionary<TcpPeer, (WirePacket Packet, int Watermark)>();
        var sourceBoardWindows = new Dictionary<TcpPeer, (int Baseline, IReadOnlyDictionary<ushort, int> Expected)>();
        int current = 1;
        try
        {
        for (int index = 0; index < memberCount; index++)
        {
            var member = Open(fixture, "fwareaentry" + index, gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
            members.Add(member);
            Observe(member, member.Select().ToList()); ReadWithKeys(member, "native36 selected");
        }
        var peer = members[0];
        peer.Send(1426); Read("recruitment");
        peer.Send(664, Build(writer =>
        {
            writer.Write((byte)2); writer.Write(Name("FwArea"));
            writer.Write(new byte[] { guide ? (byte)1 : (byte)0, 0, 0, 7 });
        }));
        That(Read("create").Any(row => row is { Kind: 1, Opcode: 664, Body: [1, ..] }), "真实664创建待开战名册");
        foreach (var member in members.Skip(1))
        {
            peer.Send(10, AntonRaidTcpTests.Peer(member.Id, 0, true));
            Read("invite"); ReadWithKeys(member, "native36 invitation");
            member.Send(11, AntonRaidTcpTests.Peer(peer.Id, 0, false));
            That(ReadWithKeys(member, "native36 accepted").Any(row => row is { Kind: 1, Opcode: 11, Body: [1, ..] }),
                "四名真实连接分别加入普通攻坚名册");
            foreach (var other in members.Where(other => other != member)) ReadWithKeys(other, "native36 roster");
        }
        Move(guide ? 33 : 2, expectEncounter: false);
        peer.Send(666);
        That(Read("start").Any(row => row is { Kind: 1, Opcode: 666, Body: [1] }), "真实666开战并提交费用");
        foreach (var member in members.Skip(1))
            That(ReadWithKeys(member, "native36 member started").Any(row => row is { Kind: 0, Opcode: 1522 }),
                "全部真实成员进入同一Started战场");

        if (probe is 5 or 6)
        {
            await VerifyResidentArrivalAsync(ProbeSessions(), members, fixture, clock, resources, activeMode,
                destination => Move(destination, expectEncounter: false), ReadWithKeys, ReadWithoutKeys);
            return;
        }

        // 真实1526/1527决定本轮随机兵线；只经过无遭遇的区域，到达首个有真实敌人的目的地。
        int target = -1;
        var previous = new Dictionary<int, int> { [current] = -1 };
        var queue = new Queue<int>(); queue.Enqueue(current);
        while (queue.TryDequeue(out int at) && target < 0)
            foreach (int next in script.Areas[at].Neighbours.Where(next => next is not (30 or 31)))
            {
                if (previous.ContainsKey(next)) continue;
                if (enemyAreas.Contains(next) || monsterAreas.Contains(next))
                { previous.Add(next, at); target = next; break; }
                if (script.Areas[next].Roles.Any(role => role != "[ally area]")) continue;
                previous.Add(next, at); queue.Enqueue(next);
            }
        That(target > 0 && script.Areas[target].DungeonId > 0,
            "普通随机战场与官方引导均从实际1526/1527找到首个可达的真实敌军遭遇");
        if (probe == 4)
        {
            InstallFourMemberNeutralSource(ProbeSessions()[0], target);
            foreach (var member in members) ReadWithKeys(member, "native36 controlled neutral source");
        }
        var path = new List<int>();
        for (int at = target; at != current; at = previous[at]) path.Add(at);
        path.Reverse();
        List<WirePacket> entered = [];
        foreach (int next in path) entered = Move(next, expectEncounter: next == target);
        if (probe is 2 or 3) return;
        int dungeon = script.Areas[target].DungeonId;
        That(entered.TakeWhile(row => row is not { Kind: 0, Opcode: 27 })
                .Count(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } && row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer) == 1,
            "首次27之前仅36触发一份真实FWL1准备offer，不用15/16启动准备");
        That(entered.Count(row => row is { Kind: 0, Opcode: 27 }) == 1 &&
            entered.Count(row => row is { Kind: 0, Opcode: 28 }) == 1 && entered.Count(row => row is { Kind: 0, Opcode: 29 }) == 1,
            "普通和官方引导在真实grant/ready后都恰好建立一次完整副本场景");
        That(entered.FindIndex(row => row is { Kind: 0, Opcode: 27 }) < entered.FindIndex(row => row is { Kind: 0, Opcode: 28 }) &&
            entered.FindIndex(row => row is { Kind: 0, Opcode: 28 }) < entered.FindIndex(row => row is { Kind: 0, Opcode: 29 }),
            "36入口保留场景27、地下城28及地图29顺序");
        That(U32(entered.Single(row => row is { Kind: 0, Opcode: 28 }).Body) == (uint)dungeon,
            "入场地下城取本模式真实区域目录");
        var map = entered.Single(row => row is { Kind: 0, Opcode: 29 }).Body;
        var info = entered.Single(row => row is { Kind: 0, Opcode: 28 }).Body;
        var specification = activeMode.EntryCatalog!.Find(dungeon)!.Mazes.Single(row => row.SourceOrdinal == info[7])
            .MapSpecification!.Single(row => row.Position.X == map[0] && row.Position.Y == map[1]);
        var actualMap = specification with { Id = checked((int)U32(map, 14)),
            Path = SelfTestCatalogs.Dungeons(resources.Archive).MapPath(checked((int)U32(map, 14)))! };
        var room = SelfTestCatalogs.Rooms(resources.Archive).Get(actualMap);
        That(Enumerable.Range(0, map[18]).Any(index =>
        {
            int at = 19 + index * 22;
            int ordinal = checked((int)U32(map, at + 2));
            return map[at + 13] < 5 && map[at + 21] == 0 && ordinal < room.Monsters.Count &&
                room.Monsters[ordinal] is { MonsterId: > 0, SpecialChild: null } monster && U32(map, at + 8) == monster.MonsterId;
        }), "正式29携带与候选真实MAP ordinal和怪物ID相符的敌军，不能用APC对象代替有怪证据");
        var position = peer.SavedTownPosition();
        peer.Send(36, Area(57, checked((byte)target), position.X, position.Y, 57, checked((ushort)target)));
        That(!Read("duplicate while loading").Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 or FiendwarKeyLeaseRequests.Opcode }),
            "加载期重复36不能重新准备、重发场景或另建Run");
        if (probe == 1)
        {
            var pendingRows = ProbeSessions()[0].CurrentFiendwarPending()!.Members;
            VerifyTargetGuards(ProbeSessions(), dungeon, resources, clock);
            VerifyCommitWindows(ProbeSessions(), fixture, clock, resources, pendingRows);
        }
        else if (probe == 4)
        {
            foreach (var member in members) sourceBoardWindows.Remove(member);
            int sourceArea = ProbeSessions()[0].Selected!.Position.Area;
            await VerifyFourMemberTakeover(ProbeSessions(), members, fixture, clock,
                member => ReadWithKeys(member, "native36 four rejected takeover"), ReadWithoutKeys, rejectReady: true);
            InstallFourMemberNeutralSource(ProbeSessions()[0], target);
            foreach (var member in members) ReadWithKeys(member, "native36 retry neutral source");
            current = sourceArea;
            Move(target, expectEncounter: true);
            await VerifyFourMemberTakeover(ProbeSessions(), members, fixture, clock,
                member => ReadWithKeys(member, "native36 four takeover ready"), ReadWithoutKeys);
            await VerifyDefeatReturn(ProbeSessions(), members, fixture, clock, resources, ProbeSessions,
                member => ReadWithKeys(member, "native36 defeat return"));
        }
        else VerifyClearPosition(ProbeSessions(), members.ToArray(), fixture, clock, activeMode, entered,
            member => ReadWithKeys(member, "native36 clear position"));
        }
        finally { foreach (var member in members) member.Dispose(); }

        List<WirePacket> Move(int destination, bool expectEncounter)
        {
            var from = new Location(57, checked((byte)current), 0, 0);
            var to = new Location(57, checked((byte)destination), 0, 0);
            var arrival = resources.Towns.Entrance(from, to, new HashSet<int> { 8672 })
                ?? resources.Towns.Spawn(to, new HashSet<int> { 8672 })!;
            // 来源不匹配的失败36不能启动任何正式准备，也不更新已提交位置。
            var peer = members[0];
            var before = peer.SavedTownPosition();
            peer.Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, ushort.MaxValue));
            That(!Read("stale source").Any(row => row is { Kind: 0, Opcode: 23 or 27 or 28 or 29 or FiendwarKeyLeaseRequests.Opcode }) &&
                peer.SavedTownPosition() == before, "失败36不改位置、不发选图或对象键offer");
            if (expectEncounter)
            {
                BeginSourceBoardWindow();
                string snapshot = fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area FROM characters ORDER BY id");
                if (probe is 2 or 3)
                {
                    var sessions = ProbeSessions();
                    var property = typeof(GameSession).GetProperty("FiendwarAreaTravelArrived",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var original = (Func<FiendwarTransitionReceipt, Task<bool>>)property.GetValue(sessions[^1])!;
                    AntonRaidBattle.FiendwarPending? cancelled = null;
                    property.SetValue(sessions[^1], (Func<FiendwarTransitionReceipt, Task<bool>>)(travel =>
                    {
                        cancelled = travel.Pending;
                        return probe == 2 ? original(travel with { SelectionEpoch = travel.SelectionEpoch + 1 })
                            : Task.FromException<bool>(new IOException("Controlled area publication failure"));
                    }));
                    if (probe == 3)
                        foreach (var member in members) sourceBoardWindows.Remove(member);
                    peer.Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, checked((ushort)current)));
                    if (probe == 3)
                    {
                        That(SpinWait.SpinUntil(() => sessions[^1].Phase == SessionPhase.Unselected, TimeSpan.FromSeconds(10)),
                            "受控发送失败的原会话已实际断开并从Battle移除，随后只检查存活成员");
                        var remaining = members.Take(members.Count - 1).ToDictionary(member => member.Id, _ => current);
                        foreach (var member in members.Take(members.Count - 1))
                            sourceBoardWindows[member] = (boardUsers[member].Watermark, remaining);
                    }
                    foreach (var member in members.Take(probe == 3 ? members.Count - 1 : members.Count))
                    {
                        That(!ReadWithoutKeys(member).Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 or FiendwarKeyLeaseRequests.Opcode }),
                            "任一23守卫失效或发送失败均不准备FWL1，也不向存活成员发布新场景");
                        if (probe == 3 && boardUsers[member].Watermark == sourceBoardWindows[member].Baseline)
                            VerifyBoardUsers([boardUsers[member].Packet], members.ToDictionary(row => row.Id, _ => current),
                                "失败后没有新1525时仅沿用已证实四人source基线，不伪称收到三人新快照");
                    }
                    That(sessions.Take(probe == 3 ? sessions.Length - 1 : sessions.Length).All(session =>
                            session.Phase == SessionPhase.Town && session.CurrentFiendwarKeyPreparation() is null) &&
                        sessions[^1].Phase is SessionPhase.Town or SessionPhase.Unselected &&
                        members.All(member => member.SavedTownPosition() == before) &&
                        sessions.All(session => session.CurrentFiendwarPending() is null),
                        "23失败全员仍保留完整source安全位置，全部成员不残留MapSelect或共享pending");
                    That(snapshot == fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area FROM characters ORDER BY id"),
                        "23发布失败没有位置SQL，revision及返回点均保持原值");
                    if (probe == 2)
                    {
                        property.SetValue(sessions[^1], original);
                        peer.Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, checked((ushort)current)));
                        var prepared = members.Select(ReadWithoutKeys).ToArray();
                        var retry = sessions[0].CurrentFiendwarPending()!;
                        That(retry is not null && retry != cancelled && retry.IsCurrent &&
                            sessions.All(session => session.CurrentFiendwarPending() == retry && session.Phase == SessionPhase.MapSelect),
                            "23取消后原source可再次36建立独立pending，无残留目标占用");
                        cancelled!.Cancel();
                        That(retry!.IsCurrent && sessions.All(session => session.CurrentFiendwarPending() == retry),
                            "迟到旧取消仅命中原token，不拆后来准备的新pending");
                        var cancel = (byte[])prepared[0].Single(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode }).Body.Clone();
                        cancel[4] = (byte)FiendwarKeyLeaseKind.Cancel; cancel[5] = 1;
                        peer.Send(FiendwarKeyLeaseRequests.Opcode, cancel);
                        var restored = members.Select(ReadWithoutKeys).ToArray();
                        That(sessions.All(session => session.Phase == SessionPhase.Town && session.CurrentFiendwarPending() is null &&
                                session.CurrentFiendwarKeyPreparation() is null) &&
                            restored.All(rows => rows.Any(row => row is { Kind: 0, Opcode: 23 } && row.Body[2] == 57 && row.Body[3] == current)) &&
                            snapshot == fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area FROM characters ORDER BY id"),
                            "真实预入场FWL取消整队恢复source展示，清掉准确准备且不写位置SQL");
                        members[0].Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, checked((ushort)current)));
                        foreach (var member in members) ReadWithoutKeys(member);
                        VerifyQueuedTakeoverFailure(ProbeSessions()[0].CurrentFiendwarPending()!, members, fixture, returnToRoster: false)
                            .GetAwaiter().GetResult();
                        foreach (var member in members) ReadWithoutKeys(member);
                        VerifyReadyReconnect(destination, arrival);
                    }
                    return [];
                }
            }
            var early = members.Select(_ => new List<WirePacket>()).ToArray();
            TaskCompletionSource? publishing = null, release = null;
            if (expectEncounter && !guide && probe == 0)
            {
                publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
                release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var enteredPublish = publishing;
                var releasePublish = release;
                var property = typeof(GameSession).GetProperty("FiendwarAreaTravelArrived",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var session = ProbeSessions()[^1];
                var original = (Func<FiendwarTransitionReceipt, Task<bool>>)property.GetValue(session)!;
                property.SetValue(session, (Func<FiendwarTransitionReceipt, Task<bool>>)(async travel =>
                {
                    enteredPublish.TrySetResult();
                    await releasePublish.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    return await original(travel);
                }));
            }
            foreach (var member in expectEncounter ? members.Take(1) : members)
                member.Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, checked((ushort)current)));
            if (publishing is not null)
            {
                publishing.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                try
                {
                    for (int index = 1; index < members.Count; index++)
                    {
                        early[index].AddRange(ReadWithoutKeys(members[index]));
                        That(!early[index].Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 or FiendwarKeyLeaseRequests.Opcode }),
                            "末成员23发布暂停时其他原连接仍能完成1278，不持全组命令门禁也不提前准备副本");
                    }
                }
                finally { release!.TrySetResult(); }
            }
            var batches = members.Select(member => expectEncounter ? ReadWithoutKeys(member) :
                ReadWithKeys(member, "native36 move " + destination)).ToArray();
            for (int index = 0; index < batches.Length; index++) batches[index].InsertRange(0, early[index]);
            var rows = batches[0];
            That(rows.Any(row => row is { Kind: 0, Opcode: 23 } && row.Body[2] == 57 && row.Body[3] == destination),
                "原生36先完成专用目标区域展示");
            if (expectEncounter)
            {
                for (int index = 0; index < members.Count; index++)
                {
                    var frames = batches[index];
                    var offers = frames.Where(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode }).ToArray();
                    That(offers is [{ Body.Length: 80 }] && offers[0].Body[4] == (byte)FiendwarKeyLeaseKind.Offer &&
                        !frames.Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 }),
                        "一人发送36后全部同区成员各收到一份offer；真实ready前均无场景");
                    int landing = frames.FindIndex(row => row is { Kind: 0, Opcode: 23 } && U16(row.Body) == members[index].Id);
                    That(landing >= 0 && landing < frames.IndexOf(offers[0]) &&
                        members[index].SavedTownPosition().Area == current &&
                        ProbeSessions()[index].Selected!.Position.Area == current,
                        "各自23先于FWL1 offer，真实DB及Selected安全位置仍在source");
                    VerifySourceBoard(members[index], "36展示目标且尚未ready时，各接收连接实际1525的全员actor仍为source");
                    if (index + 1 < members.Count) AntonTcpProbe.ProcessFiendwarKeyNotice(members[index], offers[0]);
                }
                for (int index = 0; index < members.Count; index++)
                {
                    batches[index].AddRange(index + 1 < members.Count
                        ? ReadWithKeys(members[index], "native36 waiting last ready") : ReadWithoutKeys(members[index]));
                    That(!batches[index].Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 }),
                        "最后成员尚未ready时其他真实连接不能先建图或冻结成单人Run");
                    VerifySourceBoard(members[index], "最后成员ready前，每个接收连接的实际1525仍保持source");
                }
                foreach (var member in members) sourceBoardWindows.Remove(member);
                var lastOffer = batches[^1].Single(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode });
                AntonTcpProbe.ProcessFiendwarKeyNotice(members[^1], lastOffer);
                AntonTcpProbe.CompleteFiendwarEntry(members.ToArray(), batches,
                    member => ReadWithKeys(member, "native36 grant and ready"));
                var firstMap = rows.Single(row => row is { Kind: 0, Opcode: 29 }).Body;
                foreach (var frames in batches)
                {
                    That(frames.Count(row => row is { Kind: 0, Opcode: 27 }) == 1 && frames.Count(row => row is { Kind: 0, Opcode: 28 }) == 1,
                        "全部成员恰好一次正式27/28/29入场");
                    Bytes(frames.Single(row => row is { Kind: 0, Opcode: 29 }).Body, firstMap,
                        "同区四人共同入场共享真实地图、种子与怪物键");
                    var offers = frames.Where(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } &&
                        row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer).ToArray();
                    int mai = frames.FindIndex(row => row is { Kind: 0, Opcode: 32752 });
                    int scene = offers.Length == 2 ? frames.IndexOf(offers[1]) : -1;
                    That(offers.Length == 2 && U32(offers[0].Body, 64) == 0 && mai >= 0 && scene > mai &&
                        scene < frames.FindIndex(row => row is { Kind: 0, Opcode: 29 }) &&
                        U32(offers[1].Body, 64) == U32(frames[mai].Body, 4) && U32(offers[1].Body, 64) > 0,
                        "准备offer一次；MAI之后29之前另发一次绑定真实非零serial的scene offer，不误当重复准备");
                }
            }
            if (!expectEncounter)
            {
                // 后完成成员的同屏23可能排在先完成成员1278之后，固定全员命令完成后再收尽尾界。
                foreach (var member in members) ReadWithKeys(member, "native36 all movement completed");
                That(batches.All(frames => !frames.Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 or FiendwarKeyLeaseRequests.Opcode })),
                    "未开战和空区域36保持城镇，不生成无怪的正式场景");
            }
            current = destination;
            return rows;
        }
        void VerifyReadyReconnect(int destination, Location arrival)
        {
            members[0].Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, checked((ushort)current)));
            var unready = members.Select(ReadWithoutKeys).ToArray();
            var oldSessions = ProbeSessions();
            var oldPending = oldSessions[0].CurrentFiendwarPending()!;
            var oldKeys = oldSessions[0].CurrentFiendwarKeyPreparation()!;
            That(oldPending is { IsCurrent: true } && oldKeys is { Active: true } &&
                oldSessions.All(session => session.Phase == SessionPhase.MapSelect && session.CurrentFiendwarKeyPreparation() == oldKeys) &&
                unready.All(rows => rows.Any(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } &&
                    row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer) && !rows.Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 })),
                "真实36全员收到offer且无人ready，断线窗口没有建立正式Run");
            var oldRow = oldPending.Members.Single(row => ReferenceEquals(row.Actor.Session, oldSessions[^1]));
            var lateRestore = oldPending.Receipt(oldRow, restoring: true);
            ushort id = members[^1].Id;
            foreach (var member in members) sourceBoardWindows.Remove(member);
            boardUsers.Remove(members[^1]);
            members[^1].Dispose();
            That(SpinWait.SpinUntil(() => fixture.LukeRejoinCandidate(id) is { OldOwnerReleased: true }, TimeSpan.FromSeconds(10)),
                "ready前真实断线释放旧owner并产生原Battle重返候选");
            var candidate = fixture.LukeRejoinCandidate(id)!;
            foreach (var member in members.Take(members.Count - 1)) ReadWithoutKeys(member);
            That(oldPending.Cancelled && oldSessions.Take(oldSessions.Length - 1).All(session =>
                    session.Phase == SessionPhase.Town && session.CurrentFiendwarPending() is null && session.CurrentFiendwarKeyPreparation() is null),
                "ready前断线整队取消原准备，存活成员退回source且没有悬挂pending");
            var fresh = Open(fixture, "fwareaentry" + (members.Count - 1),
                gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
            members[^1] = fresh;
            var selected = Observe(fresh, fresh.Select().ToList()).Concat(ReadWithoutKeys(fresh)).ToArray();
            That(selected.Any(row => row is { Kind: 0, Opcode: 835 } && U32(row.Body) == candidate.Key),
                "ready前断线的新连接收到准确原团835重返键");
            fresh.Send(668, BitConverter.GetBytes(candidate.Key));
            var rejoined = ReadWithoutKeys(fresh);
            That(rejoined.Any(row => row is { Kind: 1, Opcode: 668, Body: [1] }) &&
                rejoined.Any(row => row is { Kind: 0, Opcode: 23 } && U16(row.Body) == id && row.Body[2] == 57 && row.Body[3] == current) &&
                fresh.SavedTownPosition().Area == current && !rejoined.Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 }),
                "真实668只恢复已提交source，不把取消前目标或旧场景带进新owner");
            foreach (var member in members.Take(members.Count - 1)) ReadWithoutKeys(member);

            BeginSourceBoardWindow();
            members[0].Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, checked((ushort)current)));
            var freshOffers = members.Select(ReadWithoutKeys).ToArray();
            var sessions = ProbeSessions();
            var next = sessions[0].CurrentFiendwarPending()!;
            var nextKeys = sessions[0].CurrentFiendwarKeyPreparation()!;
            That(next is { IsCurrent: true } && next != oldPending && nextKeys is { Active: true } && nextKeys != oldKeys &&
                sessions.All(session => session.CurrentFiendwarPending() == next && session.CurrentFiendwarKeyPreparation() == nextKeys &&
                    session.Phase == SessionPhase.MapSelect) &&
                next.Members.Single(row => row.Actor.Character == id).Generation != oldRow.Generation,
                "重返后原source再次36以新owner generation建立全员新pending及独立准备");
            foreach (var member in members)
                VerifySourceBoard(member, "重返后新pending的本连接实际1525全员actor仍在source");
            string sql = fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
            var characters = sessions.Select(session => session.Selected).ToArray();
            That(!oldRow.Actor.Owner.IsCurrent && !oldSessions[^1].CanPublishFiendwarTransition(lateRestore) &&
                !sessions[^1].CanPublishFiendwarTransition(lateRestore), "旧owner source恢复回执对旧会话及新会话均无发布资格");
            // 重放真实旧准备的Dispose/本人清理及发送完成回调；都只能命中旧令牌。
            oldKeys.Dispose();
            oldSessions[^1].CancelFiendwarPendingPreparation(oldKeys);
            oldSessions[^1].FinishFiendwarSourceRestore(lateRestore);
            next.Members.Single(row => row.Actor.Character == id).Actor.Owner.Execute(() =>
            { sessions[^1].FinishFiendwarSourceRestore(lateRestore); return true; });
            oldPending.Cancel();
            var late = members.Select(ReadWithoutKeys).ToArray();
            That(next.IsCurrent && !next.Completed && nextKeys.Active && sessions.All(session =>
                    session.CurrentFiendwarPending() == next && session.CurrentFiendwarKeyPreparation() == nextKeys && session.Phase == SessionPhase.MapSelect) &&
                sessions.Select((session, index) => ReferenceEquals(session.Selected, characters[index])).All(value => value) &&
                late.All(rows => !rows.Any(row => row is { Kind: 0, Opcode: 23 or 27 or 28 or 29 } ||
                    row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } && row.Body[4] == (byte)FiendwarKeyLeaseKind.Cancel)) &&
                sql == fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id"),
                "旧owner迟到清理及source完成回调不拆新pending、不写新owner位置、不发布旧source或Cancel");
            var cancel = (byte[])freshOffers[0].Single(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode }).Body.Clone();
            cancel[4] = (byte)FiendwarKeyLeaseKind.Cancel; cancel[5] = 1;
            members[0].Send(FiendwarKeyLeaseRequests.Opcode, cancel);
            foreach (var member in members) ReadWithoutKeys(member);
            That(sessions.All(session => session.Phase == SessionPhase.Town && session.CurrentFiendwarPending() is null &&
                session.CurrentFiendwarKeyPreparation() is null), "新owner准备以自己的精确FWL取消正常回source，测试不残留准备");
            members[0].Send(36, Area(57, checked((byte)destination), arrival.X, arrival.Y, 57, checked((ushort)current)));
            foreach (var member in members) ReadWithoutKeys(member);
            foreach (var member in members) sourceBoardWindows.Remove(member);
            VerifyQueuedTakeoverFailure(ProbeSessions()[0].CurrentFiendwarPending()!, members, fixture, returnToRoster: true)
                .GetAwaiter().GetResult();
            foreach (var member in members.Skip(1)) ReadWithoutKeys(member);
        }
        GameSession[] ProbeSessions()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var host = typeof(TcpTestFixture).GetField("runtimeHost", flags)!.GetValue(fixture)!;
            var protocol = host.GetType().GetFields(flags).Select(field => field.GetValue(host)).OfType<GameProtocolHandler>().Single();
            var directory = typeof(GameProtocolHandler).GetFields(flags).Select(field => field.GetValue(protocol)).OfType<OnlineSessionDirectory>().Single();
            return members.Select((_, index) => directory.Find("fwareaentry" + index)!).ToArray();
        }
        List<WirePacket> Read(string action) => ReadWithKeys(members[0], "fiendwar native36 " + action);
        List<WirePacket> ReadWithKeys(TcpPeer member, string action)
        {
            int afterEvent = fixture.Events().Length;
            var rows = Observe(member, AntonTcpProbe.Barrier(member, action));
            WaitCompleted(member, unchecked((ushort)(member.NextClientSequence - 1)), afterEvent);
            return rows;
        }
        void WaitCompleted(TcpPeer member, ushort sequence, int afterEvent)
        {
            // 只查本次发送前之后的完成事件，重连后的相同character/sequence不能复用旧连接尾界。
            That(SpinWait.SpinUntil(() => fixture.Events().Skip(afterEvent).Any(row => row.GetProperty("Kind").GetString() == "command_completed" &&
                row.GetProperty("Detail").GetProperty("Character").GetUInt16() == member.Id &&
                row.GetProperty("Detail").GetProperty("Sequence").GetUInt16() == sequence), TimeSpan.FromSeconds(10)),
                "全部1278实际完成自动刷新并释放命令门禁，随后才尝试多人36");
        }
        void BeginSourceBoardWindow()
        {
            var expected = members.ToDictionary(row => row.Id, _ => current);
            foreach (var member in members)
            {
                That(boardUsers.ContainsKey(member), "36前每个真实连接已有实际收到的1525基线，新连接不能继承旧连接水位");
                sourceBoardWindows[member] = (boardUsers[member].Watermark, expected);
                VerifySourceBoard(member, "36前实际1525基线已完整显示全员source");
            }
        }
        void VerifySourceBoard(TcpPeer member, string message)
        {
            That(boardUsers.TryGetValue(member, out var observed) &&
                sourceBoardWindows.TryGetValue(member, out var window) && observed.Watermark >= window.Baseline,
                message + "：本连接实际非空基线及当前水位");
            VerifyBoardUsers([observed.Packet], sourceBoardWindows[member].Expected, message);
        }
        List<WirePacket> Observe(TcpPeer peer, List<WirePacket> rows)
        {
            foreach (var packet in rows.Where(row => row is { Kind: 0, Opcode: 1525 }))
            {
                // 专用36只展示目标23，不要求重发战况；窗口中新到的每一帧仍须逐帧守住source。
                int watermark = boardUsers.TryGetValue(peer, out var previous) ? previous.Watermark + 1 : 1;
                boardUsers[peer] = (packet, watermark);
                if (sourceBoardWindows.ContainsKey(peer)) VerifySourceBoard(peer, "准备窗口每个实际1525均保持全员source");
            }
            foreach (var packet in rows.Where(row => row is { Kind: 0, Opcode: 1526 or 1527 }))
            {
                int width = packet.Opcode == 1526 ? 10 : 14;
                That(packet.Body.Length == 1 + packet.Body[0] * width, "真实兵线通知保留完整10/14字节行");
                var areas = packet.Opcode == 1526 ? monsterAreas : enemyAreas;
                for (int i = 0; i < packet.Body[0]; i++)
                {
                    int at = 1 + i * width;
                    if (U32(packet.Body, at + 6) == 1) areas.Add(packet.Body[at]);
                    else if (U32(packet.Body, at + 6) == 2) areas.Remove(packet.Body[at]);
                    else That(false, "真实兵线仅接受原生增删操作");
                }
            }
            return rows;
        }
        List<WirePacket> ReadWithoutKeys(TcpPeer peer)
        {
            int afterEvent = fixture.Events().Length;
            ushort sequence = peer.NextClientSequence;
            peer.Send(1278);
            var rows = new List<WirePacket>();
            for (int budget = 0; budget < 256; budget++)
            {
                var packet = peer.Read();
                if (packet is { Kind: 1, Opcode: 1278 })
                {
                    Bytes(packet.Body, [1], "原生36准备屏障保持真实成功");
                    WaitCompleted(peer, sequence, afterEvent);
                    return Observe(peer, rows);
                }
                rows.Add(packet);
            }
            throw new InvalidOperationException("Native36 preparation barrier exceeded budget");
        }
    }

    static void VerifyBoardUsers(IEnumerable<WirePacket> packets, IReadOnlyDictionary<ushort, int> expected, string message)
    {
        var snapshots = packets.Where(row => row is { Kind: 0, Opcode: 1525 }).ToArray();
        That(snapshots.Length > 0, message + "：收到实际1525");
        var body = snapshots[^1].Body;
        That(body.Length >= 1 && body.Length == 1 + body[0] * 13, message + "：完整13字节actor行");
        var present = new Dictionary<ushort, int>();
        for (int index = 0; index < body[0]; index++)
        {
            int at = 1 + index * 13;
            uint operation = U32(body, at), character = U32(body, at + 5);
            That(operation is 1 or 2 && character <= ushort.MaxValue, message + "：原生操作与角色宽度");
            if (operation == 1) That(present.TryAdd((ushort)character, body[at + 4]), message + "：每名actor仅一条新增行");
        }
        That(present.Count == expected.Count && expected.All(row => present.GetValueOrDefault(row.Key, -1) == row.Value), message);
    }
}
