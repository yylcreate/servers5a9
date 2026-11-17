using System.Collections;
using System.Reflection;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Party;
using DfoServer.Game.Characters;
using DfoServer.Network;
using DfoServer.Network.Protocol;
using DfoServer.Network.Parsers;
using DfoServer.Network.Builders;
using DfoServer.Infrastructure;
using DfoServer.Network.Projection;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FiendwarAreaEntryTcpTests
{
    // 只控制既有四人夹具的战场输入；实际36、退休、Cancel及新握手始终走生产入口。
    static void InstallFourMemberNeutralSource(GameSession session, int area)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var actor = session.ReadLukeDisconnectActorHint()!;
        var battle = session.CurrentRaidBattle(actor)!;
        lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!)
        {
            var field = battle.View.Fiendwar!;
            field = field with { Revision = field.Revision + 1,
                Areas = field.Areas.SetItem(area, new(Monster: new(9002, 1))) };
            var projected = typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!.Invoke(battle, [battle.View, field]);
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, projected);
        }
        battle.Publish(battle.View);
    }

    static async Task VerifyFourMemberTakeover(GameSession[] sessions, List<TcpPeer> peers, TcpTestFixture fixture,
        LukeRaidClockTests.Clock clock, Func<TcpPeer, List<WirePacket>> read, Func<TcpPeer, List<WirePacket>> readWithoutKeys,
        bool rejectReady = false)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var source = sessions[0].CurrentFiendwarPending()!;
        var battle = source.Battle;
        var oldInstance = sessions[0].PartyDungeon!;
        var oldRuns = sessions.Select(session =>
        {
            var formal = typeof(GameSession).GetProperty("formalDungeon", flags)!.GetValue(session)!;
            return (SinglePlayerDungeonRun)formal.GetType().GetProperty("Run")!.GetValue(formal)!;
        }).ToArray();
        var original = sessions.Select(session => session.Selected!).ToArray();
        var attempts = sessions.Select(session => Convert.ToInt64(fixture.Query(
            "SELECT last_attempt FROM character_dungeon_state WHERE character_id=$p0", session.Selected!.Id).Single()[0])).ToArray();
        var contexts = sessions.Select(session => session.FiendwarTakeoverFailureArrived!).Select(callback =>
            callback.Target!.GetType().GetFields(flags | BindingFlags.Public).Select(field => field.GetValue(callback.Target))
                .OfType<GameConnectionContext>().Single()).ToArray();
        string beforeSql = fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area FROM characters ORDER BY id");
        var previousCancel = sessions.Select(session => session.FiendwarTakeoverCancelArrived!).ToArray();
        var cancelled = sessions.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AntonRaidBattle.FiendwarTakeover transfer;
        try
        {
            for (int index = 0; index < sessions.Length; index++)
            {
                int member = index;
                sessions[index].FiendwarTakeoverCancelArrived = async value =>
                {
                    bool written = await previousCancel[member](value);
                    That(written, "四人原通道准确旧Cancel实际Written成功");
                    cancelled[member].TrySetResult();
                    await resume.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    return written;
                };
            }
            lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!)
            {
                var field = battle.View.Fiendwar!;
                field = field with { Revision = field.Revision + 1,
                    Areas = field.Areas.SetItem(source.Target.Area, field.Areas[source.Target.Area] with { Enemy = new(9001, 4) }) };
                var projected = typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!.Invoke(battle, [battle.View, field]);
                typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, projected);
                transfer = (AntonRaidBattle.FiendwarTakeover)typeof(AntonRaidBattle)
                    .GetMethod("BeginFiendwarTakeoverLocked", flags)!.Invoke(battle, [source, field, false])!;
            }
            That(transfer.Deadline > clock.GetUtcNow(), "可控真实Battle输入经原Begin产生仍在原绝对deadline内的四人Intent");
            battle.Publish(battle.View);
            await Task.WhenAll(cancelled.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(10));
            That(transfer.Stage == AntonRaidBattle.FiendwarTakeoverStage.Retired && sessions.Select((session, index) =>
                oldRuns[index].Phase == SinglePlayerDungeonPhase.Returned && session.PartyDungeon == oldInstance &&
                session.GetState() == UserState.DungeonSelect && !session.CheckState(UserStateRequirement.DungeonContext) &&
                ReferenceEquals(session.Selected, original[index])).All(value => value),
                "四名Loading源全部退休为Returned后仍能读取准确准备状态，无人获得战斗资格或提前换Run");
        }
        finally
        {
            resume.TrySetResult();
            for (int index = 0; index < sessions.Length; index++) sessions[index].FiendwarTakeoverCancelArrived = previousCancel[index];
        }
        var frames = peers.Select(_ => new List<WirePacket>()).ToArray();
        for (int round = 0; round < 4 && frames.Any(rows => !rows.Any(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } &&
            row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer)); round++)
            for (int member = 0; member < peers.Count; member++) frames[member].AddRange(readWithoutKeys(peers[member]));
        var offers = frames.Select(rows => rows.Single(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } &&
            row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer)).ToArray();
        for (int member = 0; member + 1 < peers.Count; member++)
        {
            AntonTcpProbe.ProcessFiendwarKeyNotice(peers[member], offers[member]);
            frames[member].AddRange(read(peers[member]));
        }
        That(transfer.Stage == AntonRaidBattle.FiendwarTakeoverStage.Preparing && sessions.Select((session, index) =>
            session.PartyDungeon == oldInstance && oldRuns[index].Phase == SinglePlayerDungeonPhase.Returned &&
            session.GetState() == UserState.DungeonSelect && ReferenceEquals(session.Selected, original[index])).All(value => value) &&
            frames.All(rows => !rows.Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 })) && beforeSql == fixture.Snapshot(
                "SELECT id,revision,town,area,x,y,return_town,return_area FROM characters ORDER BY id") &&
            sessions.Select((session, member) => fixture.Query("SELECT last_attempt FROM character_dungeon_state WHERE character_id=$p0",
                session.Selected!.Id) is [[long attempt]] && attempt == attempts[member]).All(value => value),
            "前三名实际Response/Ready经registry处理，末成员未ready前四人仍保持旧源且无半安装或SQL提交");
        if (rejectReady)
        {
            await VerifyRejectedTakeover(transfer, sessions, peers, fixture, oldRuns, original, offers, readWithoutKeys);
            return;
        }
        var readyFrameCounts = frames.Select(rows => rows.Count).ToArray();
        AntonTcpProbe.ProcessFiendwarKeyNotice(peers[^1], offers[^1]);
        for (int round = 0; round < 4 && frames.Any(rows => !rows.Any(row => row is { Kind: 0, Opcode: 29 })); round++)
            for (int member = 0; member < peers.Count; member++) frames[member].AddRange(read(peers[member]));
        var installed = sessions[0].PartyDungeon;
        That(transfer.Stage == AntonRaidBattle.FiendwarTakeoverStage.Installed && installed is not null && installed != oldInstance &&
            sessions.All(session => session.PartyDungeon == installed && session.Phase == SessionPhase.Loading &&
                session.GetState() == UserState.Dungeon && session.CheckState(UserStateRequirement.DungeonContext)) &&
            frames.All(rows => rows.Count(row => row is { Kind: 0, Opcode: 27 }) == 1 && rows.Count(row => row is { Kind: 0, Opcode: 28 }) == 1 &&
                rows.Count(row => row is { Kind: 0, Opcode: 29 }) == 1),
            "末人真实ready才全员安装同一新Guid并完整27/28/29，恢复真实Dungeon资格，接续原战败/668回归");
        var committed = sessions.Select(session => session.Selected!).ToArray();
        var repository = new CharacterRepository(fixture.Database);
        for (int member = 0; member < sessions.Length; member++)
        {
            var session = sessions[member];
            var scene = session.CurrentFormalDungeonScene()!;
            var stored = repository.LoadCharacter(transfer.Pending.Members.Single(row => ReferenceEquals(row.Actor.Session, session)).Actor.Owner,
                committed[member].Slot);
            That(ReferenceEquals(scene.Character, committed[member]) && committed[member].Revision == original[member].Revision + 1 &&
                System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.JsonSerializer.SerializeToNode(committed[member]),
                    System.Text.Json.JsonSerializer.SerializeToNode(stored)) &&
                committed[member].DungeonState!.LastAttempt == attempts[member] + 1 &&
                fixture.Query("SELECT revision FROM characters WHERE id=$p0", committed[member].Id) is [[long revision]] &&
                revision == committed[member].Revision && fixture.Query(
                    "SELECT last_attempt,next_object_key FROM character_dungeon_state WHERE character_id=$p0", committed[member].Id)
                    is [[long attempt, long nextKey]] && attempt == attempts[member] + 1 && nextKey == committed[member].DungeonState!.NextObjectKey &&
                scene.Snapshot.Identity.InstanceId == installed!.Id && scene.Snapshot.Identity.CharacterId == committed[member].Id &&
                scene.Snapshot.Phase == SinglePlayerDungeonPhase.Loading && scene.Entry.RaidEntry!.FiendwarTarget == transfer.Target &&
                oldRuns[member].Phase == SinglePlayerDungeonPhase.Returned &&
                new[] { "fiendwarTakeoverSource", "partyPreparation", "preparedPartyDungeon", "fiendwarKeyEntry", "fiendwarKeySelections", "pendingCinematicClear" }
                    .All(name => typeof(GameSession).GetField(name, flags)!.GetValue(session) is null) &&
                !contexts[member].Stop.IsCancellationRequested && !frames[member].Skip(readyFrameCounts[member]).Any(row =>
                    row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } && row.Body[4] == (byte)FiendwarKeyLeaseKind.Cancel),
                "末Ready后逐成员核完整committed角色与独立读库、SQL attempt恰增一次、新Run/target/Loading及旧源清理，无Cancel或断线");
        }
        That(!UserStatePolicy.CanTransition(SessionPhase.Loading, SessionPhase.Loading),
            "精确退休Loading接管成功不开放普通Loading自环");
        string installedSql = fixture.Snapshot("SELECT * FROM characters ORDER BY id") +
            fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id");
        var lateReady = offers[^1].Body.AsSpan(0, 80).ToArray();
        lateReady[4] = (byte)FiendwarKeyLeaseKind.Ready; lateReady[5] = 0; lateReady[6] = 0; lateReady[7] = 0;
        peers[^1].Send(FiendwarKeyLeaseRequests.Opcode, lateReady);
        var replay = peers.Select(read).ToArray();
        That(replay.All(rows => !rows.Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 } ||
                row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } && row.Body[4] == (byte)FiendwarKeyLeaseKind.Cancel)) &&
            sessions.Select((session, member) => ReferenceEquals(session.Selected, committed[member]) &&
                session.PartyDungeon == installed && session.Phase == SessionPhase.Loading && !contexts[member].Stop.IsCancellationRequested).All(value => value) &&
            installedSql == fixture.Snapshot("SELECT * FROM characters ORDER BY id") +
                fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id"),
            "成功后准确旧Ready经真实Registry不重装场景、不重写SQL、不取消或断开新Run");
    }

    // 原四人夹具内拒绝一次新Run；暂停真实status2入队后，Failure尚不能取得全员门禁，写出由实际读回证明。
    static async Task VerifyRejectedTakeover(AntonRaidBattle.FiendwarTakeover transfer, GameSession[] sessions,
        List<TcpPeer> peers, TcpTestFixture fixture, SinglePlayerDungeonRun[] oldRuns, Character[] original,
        WirePacket[] offers, Func<TcpPeer, List<WirePacket>> read)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pending = sessions[0].CurrentFiendwarKeyPreparation()!;
        var callbacks = sessions.Select(session => session.FiendwarKeyLeaseArrived!).ToArray();
        var failures = sessions.Select(session => session.FiendwarTakeoverFailureArrived!).ToArray();
        var contexts = failures.Select(callback => callback.Target!.GetType().GetFields(flags | BindingFlags.Public)
            .Select(field => field.GetValue(callback.Target)).OfType<GameConnectionContext>().Single()).ToArray();
        var notices = sessions.Select(session => session.PartyDungeonNoticeArrived!).ToArray();
        var deliveries = new int[sessions.Length];
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = oldRuns.Select(run => run.Snapshot).ToArray();
        var grounds = sessions.Select(session =>
        {
            var formal = typeof(GameSession).GetProperty("formalDungeon", flags)!.GetValue(session)!;
            return (DungeonGroundState)formal.GetType().GetProperty("Ground")!.GetValue(formal)!;
        }).ToArray();
        var groundSnapshots = grounds.Select(ground => ground.Snapshot).ToArray();
        var occupied = grounds.Select(ground => ground.OccupiedKeysSnapshot().Order().ToArray()).ToArray();
        string before = Assets();
        try
        {
            for (int index = 0; index < sessions.Length; index++)
            {
                int member = index;
                sessions[index].PartyDungeonNoticeArrived = async notice =>
                {
                    if (notice.Kind == PartyDungeonNoticeKind.ResultReturn) Interlocked.Increment(ref deliveries[member]);
                    await notices[member](notice);
                };
            }
            sessions[0].FiendwarKeyLeaseArrived = async message =>
            {
                await callbacks[0](message);
                if (message.Kind == FiendwarKeyLeaseKind.Cancel && message.Status == 2 && message.Scene.Run == pending.Instance.Id)
                {
                    paused.TrySetResult();
                    await resume.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
            };
            // 仅破坏本次私有准备计划，真实ReserveDungeon按原CoinLimit合同拒绝；不改资源或直接调用Cancel/Fail。
            transfer.Pending.Members.Single(row => ReferenceEquals(row.Actor.Session, sessions[0])).Actor.Owner.Execute(() =>
            {
                var plan = typeof(GameSession).GetField("preparedPartyDungeon", flags)!.GetValue(sessions[0])!;
                var dungeon = plan.GetType().GetProperty("Dungeon")!.GetValue(plan)!;
                var entry = (DungeonEntryPlan)dungeon.GetType().GetProperty("Entry")!.GetValue(dungeon)!;
                That(entry.CoinLimit is > 0 and <= byte.MaxValue, "受控拒绝前原接管计划已沿真实DGN冻结合法CoinLimit");
                typeof(DungeonEntryPlan).GetProperty(nameof(DungeonEntryPlan.CoinLimit))!.SetValue(entry, null);
                return true;
            });
            AntonTcpProbe.ProcessFiendwarKeyNotice(peers[^1], offers[^1]);
            byte[] oldReady = [];
            int granted = 0;
            for (int budget = 0; granted < 16 && budget < 1024; budget++)
            {
                var grant = read(peers[^1]).Single(row => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } &&
                    row.Body[4] == (byte)FiendwarKeyLeaseKind.Grant);
                granted += U16(grant.Body, 6);
                oldReady = grant.Body.AsSpan(0, 80).ToArray();
                AntonTcpProbe.ProcessFiendwarKeyNotice(peers[^1], grant);
            }
            That(granted == 16, "末成员有限候选逐批获得真实16键，随后由原探针发送Ready");
            oldReady[4] = (byte)FiendwarKeyLeaseKind.Ready; oldReady[6] = 0; oldReady[7] = 0;
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
            That(!pending.Active && transfer.Pending.Cancelled && !transfer.Current &&
                contexts[0].LukePhaseExit!.Completion.IsCompleted == false && deliveries.All(count => count == 0) &&
                sessions.Select((session, index) => session.GetState() == UserState.DungeonSelect &&
                    session.CheckState(UserStateRequirement.WorldReady) && !session.CheckState(UserStateRequirement.DungeonContext) &&
                    ReferenceEquals(session.Selected, original[index]) && oldRuns[index].Snapshot.Identity == snapshots[index].Identity &&
                    oldRuns[index].Phase == SinglePlayerDungeonPhase.Returned && oldRuns[index].Snapshot.CurrentMap == snapshots[index].CurrentMap &&
                    oldRuns[index].Snapshot.LivingMonsters.SequenceEqual(snapshots[index].LivingMonsters) &&
                    grounds[index].Snapshot.Identity == groundSnapshots[index].Identity &&
                    grounds[index].Snapshot.Map == groundSnapshots[index].Map &&
                    grounds[index].Snapshot.Items.SequenceEqual(groundSnapshots[index].Items) &&
                    grounds[index].OccupiedKeysSnapshot().Order().SequenceEqual(occupied[index])).All(value => value) && before == Assets(),
                "真实末人Ready被原预留拒绝并取消后，Failure等待全员门禁期间四人精确退休源仍可读非战斗状态，Run/Ground/资产/SQL不变");
            var actor = transfer.Pending.Members.Single(row => ReferenceEquals(row.Actor.Session, sessions[0])).Actor;
            actor.Owner.Execute(() =>
            {
                var admission = (RaidDungeonAdmission)typeof(GameSession).GetField("raidDungeonAdmission", flags)!.GetValue(sessions[0])!;
                var isCurrent = admission.IsCurrent;
                try
                {
                    // 只撤同一已冻结准入的动态谓词，独立验证恢复责任；不冒称整团真实超时验收。
                    typeof(RaidDungeonAdmission).GetProperty(nameof(RaidDungeonAdmission.IsCurrent))!.SetValue(admission, (Func<bool>)(() => false));
                    That(!admission.Current && sessions[0].GetState() == UserState.DungeonSelect &&
                        !sessions[0].CheckState(UserStateRequirement.DungeonContext), "原新准入动态撤销不撤退休源恢复责任，也不授予战斗资格");
                    var sourceField = typeof(GameSession).GetField("fiendwarTakeoverSource", flags)!;
                    var source = sourceField.GetValue(sessions[0]);
                    bool rejected = false;
                    try { sourceField.SetValue(sessions[0], null); sessions[0].GetState(); }
                    catch (InvalidOperationException) { rejected = true; }
                    finally { sourceField.SetValue(sessions[0], source); }
                    That(rejected, "取消窗口也只有原退休凭证可读，普通Returned不能借动态撤销取得例外");
                }
                finally { typeof(RaidDungeonAdmission).GetProperty(nameof(RaidDungeonAdmission.IsCurrent))!.SetValue(admission, isCurrent); }
                return true;
            });
            resume.TrySetResult();
            await contexts[0].LukePhaseExit!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            var returnedFrames = peers.Select(read).ToArray();
            That(returnedFrames.Select((rows, index) => rows.Count(row => RejectedCancel(row, index)) == 1).All(value => value),
                "真实1278屏障前四人各收到恰好一次绑定本次完整Scene/Lease/Handshake的status2 Cancel，不把发布入队当Written");
            That(transfer.Stage == AntonRaidBattle.FiendwarTakeoverStage.Failed && sessions.Select((session, index) =>
                deliveries[index] == 1 && session.Phase == SessionPhase.Town && session.GetState() == UserState.Town &&
                session.CurrentFormalDungeonScene() is null && session.CurrentFiendwarKeyPreparation() is null &&
                typeof(GameSession).GetField("fiendwarKeyEntry", flags)!.GetValue(session) is null &&
                typeof(GameSession).GetField("fiendwarKeySelections", flags)!.GetValue(session) is null &&
                typeof(GameSession).GetField("partyPreparation", flags)!.GetValue(session) is null &&
                typeof(GameSession).GetField("preparedPartyDungeon", flags)!.GetValue(session) is null &&
                typeof(GameSession).GetField("fiendwarTakeoverSource", flags)!.GetValue(session) is null &&
                ReferenceEquals(session.Selected, original[index]) && !contexts[index].Stop.IsCancellationRequested).All(value => value) && before == Assets(),
                "释放status2暂停后真实Drain全员恰好一次回Town并清原source，实际1278保持连接且不重写资产SQL");
            peers[^1].Send(FiendwarKeyLeaseRequests.Opcode, oldReady);
            var late = new List<WirePacket>[peers.Count];
            late[^1] = read(peers[^1]);
            for (int index = 0; index + 1 < peers.Count; index++) late[index] = read(peers[index]);
            That(late.All(rows => !rows.Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 })) &&
                late.Select((rows, index) => !rows.Any(row => RejectedCancel(row, index))).All(value => value) &&
                sessions.Select((session, index) => session.Phase == SessionPhase.Town && deliveries[index] == 1 &&
                    !contexts[index].Stop.IsCancellationRequested).All(value => value) && before == Assets(),
                "旧Ready迟到经真实Registry无新场景、重复Cancel/退场或SQL，四人后续合法屏障继续成功");
        }
        finally
        {
            resume.TrySetResult();
            sessions[0].FiendwarKeyLeaseArrived = callbacks[0];
            for (int index = 0; index < sessions.Length; index++) sessions[index].PartyDungeonNoticeArrived = notices[index];
        }

        string Assets() => fixture.Snapshot("SELECT * FROM characters ORDER BY id") +
            fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id") +
            fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM inventory_audit_log ORDER BY rowid");

        bool RejectedCancel(WirePacket row, int member) =>
            row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode, Body.Length: 80 } &&
            row.Body[4] == (byte)FiendwarKeyLeaseKind.Cancel && row.Body[5] == 2 &&
            row.Body.AsSpan(8, 72).SequenceEqual(offers[member].Body.AsSpan(8, 72));
    }

    static async Task VerifyDefeatReturn(GameSession[] sessions, List<TcpPeer> peers, TcpTestFixture fixture,
        LukeRaidClockTests.Clock clock, TcpTestResources resources, Func<GameSession[]> currentSessions,
        Func<TcpPeer, List<WirePacket>> read)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pending = sessions[0].CurrentFiendwarPending()!;
        var battle = pending.Battle;
        var instance = sessions[0].PartyDungeon!;
        var actors = pending.Members.Select(row => row.Actor).ToArray();
        await VerifyTakeoverFailureHandoff(pending, fixture, resources);
        var original = sessions.Select(session => session.Selected!).ToArray();
        string originalSql = Positions();
        var runs = (IDictionary)typeof(AntonRaidBattle).GetField("dungeonRuns", flags)!.GetValue(battle)!;
        var failedAt = clock.GetUtcNow();
        lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!)
            typeof(AntonRaidBattle).GetMethod("FailFiendwarRunLocked", flags)!.Invoke(battle, [runs[instance.Id], failedAt]);
        That(battle.View.FiendwarExpiredRuns.Contains(instance.Id) && actors.All(actor => battle.CanReturnFiendwarDefeat(actor, instance.Id)),
            "实际TCP已安装Run冻结真实失败事实，不以准备失败伪造战败");
        var failedField = battle.View.Fiendwar!;
        var partyProperty = typeof(GameSession).GetProperty("PartyDungeon")!;
        partyProperty.SetValue(sessions[^1], null);
        try
        {
            That(Return().Length == 0 && Positions() == originalSql && sessions.Select((session, index) =>
                ReferenceEquals(session.Selected, original[index])).All(value => value),
                "生产ReturnFiendwarDefeat外层拒绝缺一人的原名册，不缩成三人提交基地事务");
        }
        finally { partyProperty.SetValue(sessions[^1], instance); }
        fixture.Sql($"CREATE TRIGGER fail_fiendwar_base_member BEFORE UPDATE OF area ON characters " +
            $"WHEN NEW.id={peers[1].Id} AND NEW.area={battle.FiendwarBaseArea} " +
            $"AND (SELECT area FROM characters WHERE id={peers[0].Id})={battle.FiendwarBaseArea} " +
            "BEGIN SELECT RAISE(ABORT,'base member rollback'); END");
        bool rejected = false;
        try { Return(); }
        catch (SqliteException) { rejected = true; }
        That(rejected && Positions() == originalSql && sessions.Select((session, index) => ReferenceEquals(session.Selected, original[index])).All(value => value) &&
            sessions.All(session => session.PartyDungeon == instance && session.CurrentFormalDungeonScene()!.Snapshot.Identity.InstanceId == instance.Id) &&
            actors.All(actor => battle.View.FiendwarFailureCounts.GetValueOrDefault(actor.Character) == 0 &&
                battle.View.FiendwarRecoveryEnds.GetValueOrDefault(actor.Character) == 0) && battle.View.Fiendwar == failedField,
            "第二成员基地SQL中断整批回滚，原Run/Selected/Return/个人次数及截止均未半安装，军团失败事实保持");
        fixture.Sql("DROP TRIGGER fail_fiendwar_base_member");
        clock.AdvanceMillisecondsWithoutCallbacks(5000);
        var returned = Return();
        uint deadline = checked((uint)failedAt.AddSeconds(battle.FiendwarDefinition!.DieImprisonSeconds[0]).ToUnixTimeSeconds());
        That(returned.Length == peers.Count && sessions.All(session => session.Phase == SessionPhase.Town && session.PartyDungeon is null &&
            session.Selected!.Position.Area == battle.FiendwarBaseArea && session.Selected.Return == session.Selected.Position) &&
            peers.All(peer => peer.SavedTownPosition().Area == battle.FiendwarBaseArea) &&
            actors.All(actor => battle.View.FiendwarFailureCounts[actor.Character] == 1 && battle.View.FiendwarRecoveryEnds[actor.Character] == deadline),
            "同身份重试一次提交全员真实基地及Return，次数各加一次、截止沿第一次失败时刻不因五秒重试延期");
        string committedSql = Positions();
        foreach (var actor in actors) battle.ReleaseDungeon(actor, instance.Id);
        That(Positions() == committedSql && actors.All(actor => battle.View.FiendwarFailureCounts[actor.Character] == 1 &&
            battle.View.FiendwarRecoveryEnds[actor.Character] == deadline) && battle.View.Fiendwar!.Areas.All(row =>
                row.Value.Enemy == failedField.Areas[row.Key].Enemy && row.Value.Monster == failedField.Areas[row.Key].Monster),
            "旧Run迟到释放不重复位置SQL、个人惩罚或军团Grade");
        int exit = battle.FiendwarDefinition.Areas[battle.FiendwarBaseArea].Neighbours[0];
        foreach (var actor in actors)
            That(battle.ReserveFiendwarMovement(actor, exit) is null && !battle.CanEnterFiendwarEncounter(actor) &&
                !battle.AllowsFiendwarMerchant(actor, battle.View.Fiendwar!.Merchant?.Area ?? exit),
                "个人禁闭截止前移动、显式进图及商人入口均拒绝");
        await PartyDungeonProjection.PublishAsync(returned);
        foreach (var peer in peers)
        {
            var rows = read(peer);
            var users = rows.LastOrDefault(row => row is { Kind: 0, Opcode: 1525 });
            int[] active = users is null ? [] : Enumerable.Range(0, users.Body[0]).Where(index => U32(users.Body, 1 + index * 13) == 1).ToArray();
            That(users is not null && active.Length == actors.Length &&
                active.Select(index => checked((ushort)U32(users.Body, 1 + index * 13 + 5))).ToHashSet().SetEquals(actors.Select(actor => actor.Character)) &&
                active.All(index => users.Body[1 + index * 13 + 4] == battle.FiendwarBaseArea && U32(users.Body, 1 + index * 13 + 9) == deadline),
                "真实1525名册发布个人绝对Unix秒恢复截止，不在快照时重新加duration");
        }
        var stale = actors[0] with { Epoch = actors[0].Epoch - 1 };
        var latest = battle.View;
        That(!battle.CanReturnFiendwarDefeat(stale, instance.Id) && battle.ReleaseDungeon(stale, instance.Id) is null &&
            ReferenceEquals(battle.View, latest), "旧选角epoch的失败回调不能安装新会话状态");
        ushort oldId = peers[^1].Id;
        string otherSql = fixture.Snapshot("SELECT * FROM characters WHERE id<>$p0 ORDER BY id", oldId);
        var otherSelected = sessions.Where(session => session.Selected?.Id != oldId)
            .Select(session => (Session: session, Character: session.Selected)).ToArray();
        var oldActor = actors.Single(actor => actor.Character == oldId);
        peers[^1].Dispose();
        That(SpinWait.SpinUntil(() => fixture.LukeRejoinCandidate(oldId) is { OldOwnerReleased: true }, TimeSpan.FromSeconds(10)),
            "禁闭中真实连接断开完成原owner释放，并产生同Battle的重返候选");
        var candidate = fixture.LukeRejoinCandidate(oldId)!;
        var fresh = Open(fixture, "fwareaentry" + (peers.Count - 1),
            gamePort: ChannelTcpTests.Endpoints(fixture)[39], channelNumber: 39);
        peers[^1] = fresh;
        var selected = fresh.Select().Concat(read(fresh)).ToArray();
        That(selected.Any(row => row is { Kind: 0, Opcode: 835 } && U32(row.Body) == candidate.Key),
            "禁闭角色的新连接收到原实例835重返键");
        var rejoinCharacter = currentSessions().Single(session => session.Selected?.Id == oldId).Selected!;
        var completed = rejoinCharacter.CompletedQuests.Concat(rejoinCharacter.AccountCompletedQuests).ToHashSet();
        var target = new DfoServer.GameWorld.Towns.Location(checked((byte)battle.LukeWaitingRoom!.Town),
            checked((byte)battle.FiendwarBaseArea), 0, 0);
        var expected = resources.Towns.Entrance(rejoinCharacter.Position, target, completed) ??
            resources.Towns.Areas[(target.Town, target.Area)].Map(completed).Links.Where(link => link.Gate.Door)
                .OrderBy(link => link.Town).ThenBy(link => link.Area)
                .Select(link => resources.Towns.Entrance(new(link.Town, link.Area, 0, 0), target, completed))
                .FirstOrDefault(point => point is not null) ?? resources.Towns.Spawn(target, completed);
        That(expected is not null, "禁闭重返的完整预期落点来自真实城镇入口或出生资源，不沿用断线前像素坐标");
        fresh.Send(668, BitConverter.GetBytes(candidate.Key));
        var rejoined = read(fresh);
        var transition = rejoined.Single(row => row is { Kind: 0, Opcode: 24 }).Body;
        That(transition.Length == 13 && transition[0] == expected!.Town && transition[1] == expected.Area &&
            U16(transition, 2) == 1 && U16(transition, 4) == oldId && U16(transition, 6) == expected.X &&
            U16(transition, 8) == expected.Y && transition[10] == expected.Direction &&
            transition[11] == (byte)(1 | (rejoinCharacter.VisibilityFlags & 2)) && transition[12] == 1 &&
            rejoined.FindIndex(row => row is { Kind: 0, Opcode: 24 }) <
                rejoined.FindIndex(row => row is { Kind: 1, Opcode: 668, Body: [1] }),
            "真实668先发送与资源预期完整同位的本人24返城，再返回成功");
        var restored = currentSessions().Single(session => session.Selected?.Id == oldId);
        var replacement = restored.ReadLukeDisconnectActorHint()!;
        That(rejoined.Any(row => row is { Kind: 1, Opcode: 668, Body: [1] }) &&
            replacement is not null && !ReferenceEquals(replacement.Owner, oldActor.Owner) && !oldActor.IsCurrent &&
            ReferenceEquals(restored.CurrentRaidBattle(replacement), battle) &&
            restored.Selected is { } rebound && rebound.Revision == rejoinCharacter.Revision + 1 &&
            rebound.Position == expected && rebound.Return == expected &&
            fresh.SavedTownPosition() == expected &&
            fixture.Query("SELECT revision FROM characters WHERE id=$p0", oldId) is [[long savedRevision]] && savedRevision == rebound.Revision &&
            fixture.Query("SELECT town,area,x,y,direction,return_town,return_area,return_x,return_y,return_direction FROM characters WHERE id=$p0", oldId)
                .Single().Select(value => Convert.ToInt32(value)).SequenceEqual([expected!.Town, expected.Area, expected.X, expected.Y, expected.Direction,
                    expected.Town, expected.Area, expected.X, expected.Y, expected.Direction]) &&
            fixture.Snapshot("SELECT * FROM characters WHERE id<>$p0 ORDER BY id", oldId) == otherSql &&
            otherSelected.All(row => ReferenceEquals(row.Session.Selected, row.Character)) &&
            battle.View.FiendwarFailureCounts[oldId] == 1 && battle.View.FiendwarRecoveryEnds[oldId] == deadline &&
            battle.ReserveFiendwarMovement(replacement, exit) is null && !battle.CanEnterFiendwarEncounter(replacement),
            "真实668新owner恢复同Battle的基地/Return及原个人次数与绝对截止，禁闭不因重返续期或失效");
        var afterRejoin = battle.View;
        That(battle.ReleaseDungeon(oldActor, instance.Id) is null && ReferenceEquals(battle.View, afterRejoin) &&
            restored.Selected!.Return == restored.Selected.Position,
            "晚到旧owner释放不能改变真实新owner的Battle、基地或Return");
        clock.AdvanceMillisecondsWithoutCallbacks(checked((int)((deadline - clock.GetUtcNow().ToUnixTimeSeconds() + 1) * 1000)));
        using var allowed = battle.ReserveFiendwarMovement(actors[0], exit);
        That(allowed is not null, "原绝对截止到期后自动恢复基地出口，无需复活未知协议");

        PartyDungeonNotice[] Return()
        {
            var repository = new CharacterRepository(fixture.Database);
            return new PartyDungeonService(new PartyService(repository), repository).ReturnFiendwarDefeat(sessions[0], instance);
        }
        string Positions() => fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
    }

    // 复用原ready前MapSelect及真实连接执行器，正常异常与命令7都让生产Drain实际完成收尾。
    static async Task VerifyQueuedTakeoverFailure(AntonRaidBattle.FiendwarPending source,
        List<TcpPeer> peers, TcpTestFixture fixture, bool returnToRoster)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var rows = source.Members.OrderBy(row => row.Actor.Character).ToArray();
        var sessions = rows.Select(row => row.Actor.Session).ToArray();
        var previous = sessions.Select(session => session.FiendwarTakeoverFailureArrived!).ToArray();
        var contexts = previous.Select(callback => callback.Target!.GetType().GetFields(flags | BindingFlags.Public)
            .Select(field => field.GetValue(callback.Target)).OfType<GameConnectionContext>().Single()).ToArray();
        var projections = contexts.Select(context => context.LukePhaseExit!).ToArray();
        var notices = sessions.Select(session => session.PartyDungeonNoticeArrived!).ToArray();
        var accepted = rows.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var acceptedWhileCurrent = new bool[rows.Length];
        var deliveries = new int[rows.Length];
        var original = sessions.Select(session => session.Selected!).ToArray();
        string before = fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
        var target = source.Target with { TakeoverId = Guid.NewGuid() };
        // 已过期Intent是受控生产失败输入；源选择、actor、Pending目录及执行器均来自真实36。
        var transfer = new AntonRaidBattle.FiendwarTakeover(source, target, DateTimeOffset.MinValue,
            DateTimeOffset.MinValue, restart: true);
        transfer.Pending = new(source.Battle, target, rows) { Takeover = transfer };
        var directory = (IDictionary)typeof(AntonRaidBattle).GetField("fiendwarPending", flags)!.GetValue(source.Battle)!;
        try
        {
            for (int index = 0; index < sessions.Length; index++)
            {
                int member = index;
                sessions[index].FiendwarTakeoverFailureArrived = value =>
                {
                    bool result = previous[member](value);
                    if (result)
                    {
                        acceptedWhileCurrent[member] = rows[member].Actor.IsCurrent;
                        accepted[member].TrySetResult();
                    }
                    return result;
                };
                sessions[index].PartyDungeonNoticeArrived = async notice =>
                {
                    if (notice.Kind == PartyDungeonNoticeKind.ResultReturn) Interlocked.Increment(ref deliveries[member]);
                    await notices[member](notice);
                };
            }
            lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(source.Battle)!)
            {
                source.Superseded = true;
                foreach (var row in rows) directory[row.Actor.Character] = transfer.Pending;
            }
            int executor;
            if (returnToRoster)
            {
                var leaving = peers.Single(peer => peer.Id == rows[0].Actor.Character);
                var departedParty = sessions[0].CurrentParty!.Invoke()!;
                That(departedParty is not null, "命令7前冻结原真实Party，不能空跳过9号移除名册");
                var captured = new TaskCompletionSource<ushort[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var captureStopped = contexts[0].Stop.Register(() => captured.TrySetCanceled(contexts[0].Stop));
                // 只在known唯一写入者的发送泵内读取；返回null不产生网络帧，不在测试线程并发枚举私有字典。
                contexts[0].Sender.PostPrepared(0, 6, 0, () =>
                {
                    captured.TrySetResult(((IDictionary)typeof(GameConnectionSender).GetField("known", flags)!
                        .GetValue(contexts[0].Sender)!).Keys.Cast<ushort>().ToArray());
                    return null;
                }, "test_return_selection_known", () => rows[0].Actor.IsCurrent);
                That(!contexts[0].Stop.IsCancellationRequested, "取证标记被发送队列拒绝时立即失败，不等待空快照");
                var known = (await captured.Task.WaitAsync(TimeSpan.FromSeconds(10))).ToHashSet();
                That(known.Count > 0 && known.IsSubsetOf(rows.Skip(1).Select(row => row.Actor.Character).ToHashSet()),
                    "命令7的清场集合绑定本连接实际已安装的原远端Actor");
                leaving.Send(7);
                var removed = Enumerable.Range(0, known.Count).Select(_ => leaving.Expect(0, 6).Body).ToArray();
                That(removed.All(body => body.Length == 2) && removed.Select(body => U16(body)).ToHashSet().SetEquals(known) &&
                    removed.Select(body => U16(body)).Distinct().Count() == known.Count,
                    "命令7在ACK前恰好清除本连接实际known集合，不吞未知Actor、重复离场或其它业务包");
                leaving.Expect(0, 9, PartyPackets.Information(departedParty!.Id, contexts[0].Channel.ServerIndex,
                    checked((byte)contexts[0].Channel.Number), [], departedParty.Leader, true));
                leaving.Expect(1, 7, [1]);
                leaving.Expect(0, 2);
                await accepted[0].Task.WaitAsync(TimeSpan.FromSeconds(10));
                await projections[0].Completion.WaitAsync(TimeSpan.FromSeconds(10));
                await accepted[1].Task.WaitAsync(TimeSpan.FromSeconds(10));
                executor = 1;
                That(acceptedWhileCurrent[0] && !rows[0].Actor.IsCurrent && !contexts[0].Stop.IsCancellationRequested &&
                    sessions[0].Phase == SessionPhase.Unselected && !projections[0].TryQueueFiendwarTakeoverFailure(transfer),
                    "restart MapSelect的真实7在原actor有效时先接纳，命令门禁后epoch失效则撤本transfer资格并交幸存者，不关闭连接");
            }
            else
            {
                bool queued = (bool)typeof(LukePhaseExitProjection).GetMethod("QueueFiendwarTakeover", flags)!
                    .Invoke(projections[0], [source.Battle.View, rows[0].Actor, transfer, false])!;
                That(queued, "真实执行器接纳正常接管待办，不直接调用Restore代替生产catch");
                executor = 0;
            }
            await projections[executor].Completion.WaitAsync(TimeSpan.FromSeconds(10));
            var remaining = Enumerable.Range(returnToRoster ? 1 : 0, sessions.Length - (returnToRoster ? 1 : 0)).ToArray();
            That(transfer.Stage == AntonRaidBattle.FiendwarTakeoverStage.Failed && transfer.Pending.Cancelled &&
                remaining.All(index => sessions[index].Phase == SessionPhase.Town && sessions[index].CurrentFormalDungeonScene() is null &&
                    sessions[index].CurrentFiendwarPending() is null && sessions[index].CurrentFiendwarKeyPreparation() is null &&
                    ReferenceEquals(sessions[index].Selected, original[index]) && deliveries[index] == 1 &&
                    typeof(GameSession).GetField("fiendwarTakeoverSource", flags)!.GetValue(sessions[index]) is null) &&
                contexts.All(context => !context.Stop.IsCancellationRequested) && before == fixture.Snapshot(
                    "SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id"),
                "实际Drain完成原source内存退场恰好一次，所有幸存者Town且连接保持，位置/Return/Revision无SQL重写");
            if (!returnToRoster)
                That(accepted.All(signal => !signal.Task.IsCompleted), "正常catch本地Cancel不递归广播第二份Failure");
            That(projections[executor].TryQueueFiendwarTakeoverFailure(transfer), "延迟到达同一Failed任务仍经真实队列检验终态幂等");
            await projections[executor].Completion.WaitAsync(TimeSpan.FromSeconds(10));
            That(remaining.All(index => deliveries[index] == 1 && sessions[index].Phase == SessionPhase.Town) &&
                contexts.All(context => !context.Stop.IsCancellationRequested),
                "Failed重复任务不再Abort或清source，不误断仍存活的连接");
        }
        finally
        {
            for (int index = 0; index < sessions.Length; index++)
            {
                sessions[index].FiendwarTakeoverFailureArrived = previous[index];
                sessions[index].PartyDungeonNoticeArrived = notices[index];
            }
        }
    }

    // 使用同一TCP夹具的真实actor；仅隔离发送器与stop，不另开服务或模拟owner失效。
    static async Task VerifyTakeoverFailureHandoff(AntonRaidBattle.FiendwarPending source,
        TcpTestFixture fixture, TcpTestResources resources)
    {
        var rows = source.Members.OrderBy(row => row.Actor.Character).Take(3).ToArray();
        var previous = rows.Select(row => row.Actor.Session.FiendwarTakeoverFailureArrived).ToArray();
        var stops = rows.Select(_ => new CancellationTokenSource()).ToArray();
        var streams = rows.Select(_ => new MemoryStream()).ToArray();
        var repository = new CharacterRepository(fixture.Database);
        var service = new PartyDungeonService(new PartyService(repository), repository);
        var town = new TownProjection(resources.Towns, new CharacterStatComputer(resources.Characters), null, resources.ItemResources.EpicPieces);
        using var log = new ServerLog(Path.Combine(Path.GetDirectoryName(fixture.Database)!, "handoff"));
        var senders = rows.Select((row, index) => new GameConnectionSender(row.Actor.Owner, streams[index], stops[index], 0, (_, _, _, _, _) => { })).ToArray();
        var projections = rows.Select((row, index) => new LukePhaseExitProjection(
            new GameConnectionContext(new(9000 + index, System.Net.IPAddress.Loopback, streams[index], stops[index]),
                row.Actor.Owner, row.Actor.Session, senders[index]), service, town, log, repository)).ToArray();
        var held = new List<SemaphoreSlim>();
        var target = source.Target with { TakeoverId = Guid.NewGuid() };
        var transfer = new AntonRaidBattle.FiendwarTakeover(source, target, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(10), false);
        transfer.Pending = new(source.Battle, target, rows);
        try
        {
            foreach (var row in rows)
            {
                await row.Actor.Session.CommandGate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                held.Add(row.Actor.Session.CommandGate);
            }
            for (int index = 0; index < rows.Length; index++)
                rows[index].Actor.Session.FiendwarTakeoverFailureArrived = projections[index].TryQueueFiendwarTakeoverFailure;
            stops[0].Cancel();
            That(rows[0].Actor.IsCurrent && rows[0].Actor.Session.Ready &&
                !projections[0].TryQueueFiendwarTakeoverFailure(transfer) && AntonRaidBattle.DispatchFiendwarTakeoverFailure(transfer) &&
                !projections[1].Completion.IsCompleted,
                "Stop先于Dispose时原actor仍Current/Ready，失败接收必须拒绝并交给下一个真实活执行器");
            await projections[1].DisposeAsync();
            var queued = projections[2].Completion;
            That(rows[1].Actor.IsCurrent && rows[1].Actor.Session.Ready &&
                !projections[1].TryQueueFiendwarTakeoverFailure(transfer) && !queued.IsCompleted &&
                projections[2].TryQueueFiendwarTakeoverFailure(transfer) && ReferenceEquals(queued, projections[2].Completion),
                "Dispose先撤接收资格再广播，原owner尚未End时幸存者仍能接手；同identity复用真实待办而不重开任务");
            stops[2].Cancel();
            await projections[2].DisposeAsync();
            That(!AntonRaidBattle.DispatchFiendwarTakeoverFailure(transfer),
                "全部执行器已停时历史scheduled不能冒称已接收失败移交");
        }
        finally
        {
            foreach (var stop in stops) stop.Cancel();
            foreach (var projection in projections) await projection.DisposeAsync();
            for (int index = 0; index < rows.Length; index++) rows[index].Actor.Session.FiendwarTakeoverFailureArrived = previous[index];
            for (int index = held.Count - 1; index >= 0; index--) held[index].Release();
            foreach (var sender in senders) await sender.DisposeAsync();
            foreach (var stream in streams) stream.Dispose();
            foreach (var stop in stops) stop.Dispose();
        }
    }
}
