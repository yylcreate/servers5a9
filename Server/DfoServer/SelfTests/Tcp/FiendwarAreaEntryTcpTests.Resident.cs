using System.Collections.Immutable;
using System.Reflection;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FiendwarAreaEntryTcpTests
{
    // 复用原native-area-entry夹具；只控制战场输入，移动、生产one-shot、握手及安装均走原入口。
    static async Task VerifyResidentArrivalAsync(GameSession[] sessions, List<TcpPeer> peers, TcpTestFixture fixture,
        LukeRaidClockTests.Clock clock, TcpTestResources resources, RaidResources mode, Func<int, List<WirePacket>> move,
        Func<TcpPeer, string, List<WirePacket>> read, Func<TcpPeer, List<WirePacket>> readWithoutKeys)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const int area = 13;
        var actors = sessions.Select(session => session.ReadLukeDisconnectActorHint()!).ToArray();
        var battle = sessions[0].CurrentRaidBattle(actors[0])!;
        var script = battle.FiendwarDefinition!;
        var contexts = sessions.Select(session => session.RaidBattleNoticeArrived!.Target!.GetType().GetFields(flags)
            .Select(field => field.GetValue(session.RaidBattleNoticeArrived.Target)).OfType<GameConnectionContext>().Single()).ToArray();
        var service = typeof(FiendwarResidentEntryProjection).GetFields(flags)
            .Select(field => field.GetValue(contexts[0].FiendwarResidentEntry!)).OfType<FiendwarDungeonService>().Single();
        var stateField = typeof(AntonRaidBattle).GetField("current", flags)!;
        var battleGate = typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!;
        var route = script.Rules.SelectMany(rule => rule.Actions).First(action => action.Op == FiendwarOp.MoveEnemy && action.B == area);
        var original = battle.View.Fiendwar!;
        Install(original with { Areas = original.Areas.ToImmutableDictionary(row => row.Key,
                row => row.Value with { Enemy = null, Monster = null, Warning = false }),
            Timers = original.Timers.Clear(), PendingMoves = original.PendingMoves.Clear(),
            PendingProduction = original.PendingProduction.Clear(), Merchant = null });
        battle.Publish(battle.View);
        foreach (var peer in peers) read(peer, "resident empty battlefield");

        // 全员用真实36走到空13；进入后再启动敌军推进，不能靠额外36/15/16/42打开战斗。
        int start = sessions[0].Selected!.Position.Area;
        var previous = new Dictionary<int, int> { [start] = -1 };
        var queue = new Queue<int>(); queue.Enqueue(start);
        while (queue.TryDequeue(out int at) && !previous.ContainsKey(area))
            foreach (int next in script.Areas[at].Neighbours.Where(next => next is not (30 or 31) &&
                script.Areas[next].Roles.All(role => role == "[ally area]")))
                if (previous.TryAdd(next, at)) queue.Enqueue(next);
        That(previous.ContainsKey(area), "真实区域图从基地可经空格抵达13");
        var path = new List<int>();
        for (int at = area; at != start; at = previous[at]) path.Add(at);
        path.Reverse();
        foreach (int destination in path) move(destination);
        That(sessions.All(session => session.Phase == SessionPhase.Town && session.Selected!.Position.Area == area &&
            battle.FiendwarPosition(session.Selected.Id) == area), "一人及四人均真实驻留空13，SQL和Battle安全位置一致");
        string sql = Positions();
        string locations = Locations();
        var selected = sessions.Select(session => session.Selected!).ToArray();

        var warning = battle.View.Fiendwar!;
        Install(warning with { Areas = warning.Areas.SetItem(area, warning.Areas[area] with { Warning = true }),
            EventSequence = warning.EventSequence + 1, WarningEvents = warning.WarningEvents.SetItem(area, warning.EventSequence + 1) });
        battle.Publish(battle.View);
        foreach (var peer in peers)
            That(!readWithoutKeys(peer).Any(SceneOrPreparation), "只有真实1524预警而无Enemy时不自动入图");

        // 四人原临时队长故意不是最低攻坚槽；首个被通知连接不能自行改成队长或建单人Run。
        if (peers.Count == 4)
        {
            var host = typeof(TcpTestFixture).GetField("runtimeHost", flags)!.GetValue(fixture)!;
            var protocol = host.GetType().GetFields(flags).Select(field => field.GetValue(host)).OfType<GameProtocolHandler>().Single();
            var parties = typeof(GameProtocolHandler).GetFields(flags).Select(field => field.GetValue(protocol)).OfType<PartyService>().Single();
            var grouped = AccountOwners.Lease.ExecuteGroup(actors.Select(actor => (actor.Owner, actor.Character)).ToArray(),
                () => parties.GroupFiendwar(battle.Instance, actors));
            That(grouped is not null, "原PartyService按固定四人建立临时小队");
            parties.Publish(grouped!.Value.Notices);
            var transferred = parties.TransferLeader(sessions[0], checked((byte)(peers.Count - 1)));
            That(transferred.Error == 0, "真实PartyService移交至非零临时队长槽");
            parties.Publish(transferred.Notices);
            foreach (var peer in peers) read(peer, "resident existing leader");
        }
        int coordinator = peers.Count == 4 ? peers.Count - 1 : 0;
        SemaphoreSlim? busy = peers.Count == 4 ? sessions[0].CommandGate : null;
        TaskCompletionSource? publishing = null, releasePublication = null;
        Func<FiendwarKeyLeaseMessage, Task>? originalPublish = null;
        if (busy is not null) That(busy.Wait(0), "真实成员门禁在敌军到达前受控占用");
        try
        {
            StartEnemy(91001);
            clock.Advance(1);
            That(SpinWait.SpinUntil(() => battle.View.Fiendwar!.Areas[area].Enemy?.Serial == 91001,
                TimeSpan.FromSeconds(10)), "原TimeProvider与Runtime one-shot实际推进军团进入已占据的空13");
            if (busy is not null)
            {
                var asyncHead = typeof(SemaphoreSlim).GetField("m_asyncHead", flags) ?? typeof(SemaphoreSlim).GetField("_asyncHead", flags)!;
                That(SpinWait.SpinUntil(() => asyncHead.GetValue(busy) is not null, TimeSpan.FromSeconds(10)),
                    "自动执行器实际等待本次忙成员，不提前消耗成功去重水位");
                That(sessions.All(session => session.Phase == SessionPhase.Town && session.CurrentFiendwarKeyPreparation() is null),
                    "忙成员未释放时全员无选图、无Run、无FWL准备");
                foreach (var session in sessions.Skip(1))
                {
                    That(session.CommandGate.Wait(0), "等待忙成员时没有持其它成员或本人命令门禁");
                    session.CommandGate.Release();
                }
                var party = sessions[coordinator].CurrentParty!.Invoke()!;
                That(party.Commands.Wait(0), "等待忙成员时没有持共享队伍门禁"); party.Commands.Release();
                foreach (var peer in peers.Skip(1))
                    That(!readWithoutKeys(peer).Any(SceneOrPreparation), "等待忙成员期间健康连接可完成真实1278且无提前入图");
                var frozen = service.CaptureResidentEncounter(sessions[coordinator], battle.View)
                    ?? throw new InvalidOperationException("驻留凭据捕获失败");
                That(frozen.Coordinator == actors[coordinator] && service.CanResumeResidentEncounter(frozen),
                    "完整原target与固定名册可复验，协调者沿真实临时队长");
                foreach (var changed in new[] {
                    frozen! with { Target = frozen.Target with { EnemySerial = frozen.Target.EnemySerial + 1 } },
                    frozen with { Target = frozen.Target with { MonsterSerial = frozen.Target.MonsterSerial + 1 } },
                    frozen with { Target = frozen.Target with { Generation = frozen.Target.Generation + 1 } },
                    frozen with { Target = frozen.Target with { Grade = frozen.Target.Grade + 1 } },
                    frozen with { Target = frozen.Target with { MazeOrdinal = frozen.Target.MazeOrdinal + 1 } },
                    frozen with { Target = frozen.Target with { FacilitySerial = 1 } },
                    frozen with { Target = frozen.Target with { Side = FiendwarTargetSide.Monster } },
                    frozen with { Target = frozen.Target with { TakeoverId = Guid.NewGuid() } },
                    frozen with { Coordinator = frozen.Coordinator with { Epoch = frozen.Coordinator.Epoch + 1 } },
                    frozen with { Members = frozen.Members with { Members = frozen.Members.Members.RemoveAt(0) } } })
                    That(!service.CanResumeResidentEncounter(changed), "等待后原serial、grade、maze、generation、epoch及固定名单不得换成当前值");
                That(service.Select(sessions[coordinator], frozen.Target.Dungeon, party, out _,
                        expectedTarget: frozen.Target with { EnemySerial = frozen.Target.EnemySerial + 1 }).Length == 0 &&
                    sessions.All(session => session.Phase == SessionPhase.Town),
                    "真正Select冻结入口也拒绝等待前旧target，不先安装任何成员选择");
                That(service.Group(sessions[coordinator], frozen.Target.Dungeon, out _,
                        frozen.Members with { Members = frozen.Members.Members.RemoveAt(0) }) is null,
                    "真正Group入口拒绝等待后固定名册减少，不缩成小队进图");
                var view = battle.View;
                try
                {
                    lock (battleGate) stateField.SetValue(battle, view with {
                        FiendwarRecoveryEnds = view.FiendwarRecoveryEnds.SetItem(actors[coordinator].Character,
                            checked((uint)clock.GetUtcNow().AddSeconds(20).ToUnixTimeSeconds())) });
                    That(service.CaptureResidentEncounter(sessions[coordinator], battle.View) is null,
                        "原Battle真实禁闭资格阻止驻留自动进图");
                }
                finally { lock (battleGate) stateField.SetValue(battle, view); }
                using (var movement = battle.ReserveFiendwarMovement(actors[coordinator], path.Count > 1 ? path[^2] : start))
                {
                    That(movement is not null && service.CaptureResidentEncounter(sessions[coordinator], battle.View) is null,
                        "原成员持真实移动预留时拒绝驻留自动准备");
                }
                That(battle.ReserveFiendwarAreaMovement(actors, area, area) is null,
                    "驻留路径不删除原整队移动source等于destination的拒绝合同");
                int cancelledDispatches = 0;
                var cancelled = new FiendwarResidentEntryProjection(contexts[coordinator], service,
                    _ => { cancelledDispatches++; return Task.FromResult<FiendwarEntryPreparation?>(null); }, _ => Task.CompletedTask);
                cancelled.Notice(battle.View, actors[coordinator]);
                That(SpinWait.SpinUntil(() => typeof(FiendwarResidentEntryProjection).GetField("executing", flags)!.GetValue(cancelled) is not null,
                    TimeSpan.FromSeconds(10)), "受控额外执行器已开始原忙成员任务");
                await cancelled.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                That(cancelled.Completion.IsCompleted && cancelledDispatches == 0 && busy.CurrentCount == 0,
                    "Stop取消并回收待门禁执行器，不必释放外部占用且不误调用准备");
                var oldView = battle.View;
                lock (battleGate) stateField.SetValue(battle, oldView with {
                    Revision = oldView.Revision + 1,
                    DungeonGenerations = oldView.DungeonGenerations.SetItem(frozen.Target.Dungeon, frozen.Target.Generation + 1) });
                contexts[coordinator].FiendwarResidentEntry!.Notice(oldView, actors[coordinator]);
                await contexts[coordinator].FiendwarResidentEntry!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
                That(sessions.All(session => session.Phase == SessionPhase.Town && session.CurrentFiendwarKeyPreparation() is null),
                    "真实等待中的旧代target取消后仍无准备，旧通知不能拿新代替换原凭据");
                contexts[coordinator].FiendwarResidentEntry!.Notice(oldView, actors[coordinator]);
                battle.Publish(battle.View);
                That(SpinWait.SpinUntil(() => asyncHead.GetValue(busy) is not null, TimeSpan.FromSeconds(10)),
                    "只有当前已提交新代快照可建立新待办，重新等待原忙门禁");
                publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
                releasePublication = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var entered = publishing;
                var released = releasePublication;
                originalPublish = sessions[coordinator].FiendwarKeyLeaseArrived!;
                var forward = originalPublish;
                sessions[coordinator].FiendwarKeyLeaseArrived = async message =>
                {
                    if (message.Kind == FiendwarKeyLeaseKind.Offer && message.Scene.Serial == 0)
                    {
                        entered.TrySetResult();
                        await released.Task.WaitAsync(contexts[coordinator].Stop);
                    }
                    await forward(message);
                };
            }
        }
        finally { busy?.Release(); }
        var early = peers.Select(_ => new List<WirePacket>()).ToArray();
        if (publishing is not null)
        {
            try
            {
                await publishing.Task.WaitAsync(TimeSpan.FromSeconds(10));
                for (int index = 0; index < peers.Count; index++)
                {
                    early[index].AddRange(readWithoutKeys(peers[index]));
                    That(sessions[index].CommandGate.Wait(0), "offer发布受控等待时本人和其他真实连接命令门禁均可取得");
                    sessions[index].CommandGate.Release();
                    That(!early[index].Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 }),
                        "末队长offer尚未写出时没有任何成员提前建图");
                }
                var party = sessions[coordinator].CurrentParty!.Invoke()!;
                That(party.Commands.Wait(0), "offer发布受控等待时原共享队伍门禁已释放"); party.Commands.Release();
                That(Monitor.TryEnter(battleGate), "offer发布受控等待时未持Battle锁"); Monitor.Exit(battleGate);
                battle.Publish(battle.View);
            }
            finally
            {
                releasePublication!.TrySetResult();
                sessions[coordinator].FiendwarKeyLeaseArrived = originalPublish;
            }
        }
        // 此后不推进时钟；门禁恢复本身必须完成自动准备。
        await WaitPrepared();
        var batches = peers.Select(readWithoutKeys).ToArray();
        for (int index = 0; index < batches.Length; index++) batches[index].InsertRange(0, early[index]);
        AssertPrepared(batches);

        if (peers.Count == 1)
        {
            var beforeFailure = battle.View;
            var offer = batches[0].Single(Preparation);
            var cancel = (byte[])offer.Body.Clone(); cancel[4] = (byte)FiendwarKeyLeaseKind.Cancel; cancel[5] = 1;
            peers[0].Send(FiendwarKeyLeaseRequests.Opcode, cancel);
            readWithoutKeys(peers[0]);
            That(sessions[0].Phase == SessionPhase.Town && sessions[0].CurrentFiendwarKeyPreparation() is null &&
                battle.View.FiendwarFailureCounts == beforeFailure.FiendwarFailureCounts &&
                battle.View.FiendwarRecoveryEnds == beforeFailure.FiendwarRecoveryEnds &&
                battle.View.Fiendwar!.Areas[area].Enemy == beforeFailure.Fiendwar!.Areas[area].Enemy,
                "驻留FWL取消沿原路径恢复Town，不加战败、Grade或禁闭");
            battle.Publish(battle.View); battle.Publish(battle.View);
            await contexts[0].FiendwarResidentEntry!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            That(!readWithoutKeys(peers[0]).Any(SceneOrPreparation), "同连接同一完整目标FWL失败后不被重复快照无限重准备");
            StartEnemy(91002);
            clock.Advance(1);
            await WaitPrepared();
            batches = peers.Select(readWithoutKeys).ToArray(); AssertPrepared(batches);
        }

        var target = sessions[coordinator].CurrentDungeonSelection!.Raid!.FiendwarTarget!;
        That(target.Area == area && target.EnemySerial is 91001 or 91002 && target.Side == FiendwarTargetSide.Enemy &&
            target.MonsterSerial == 0 && target.MazeOrdinal == 0 && target.Grade == 1,
            "自动选择沿原真实Enemy Kind与目录冻结完整target和maze");
        for (int index = 0; index + 1 < peers.Count; index++) AntonTcpProbe.ProcessFiendwarKeyNotice(peers[index], batches[index].Single(Preparation));
        for (int index = 0; index < peers.Count; index++)
        {
            batches[index].AddRange(index + 1 < peers.Count ? read(peers[index], "resident waiting last ready") : readWithoutKeys(peers[index]));
            That(!batches[index].Any(row => row is { Kind: 0, Opcode: 27 or 28 or 29 }) && sessions[index].PartyDungeon is null,
                "驻留自动入战末人ready前仍无正式Run和27/28/29");
        }
        AntonTcpProbe.ProcessFiendwarKeyNotice(peers[^1], batches[^1].Single(Preparation));
        AntonTcpProbe.CompleteFiendwarEntry(peers.ToArray(), batches, peer => read(peer, "resident grant ready"));
        Guid run = sessions[0].PartyDungeon!.Id;
        for (int index = 0; index < peers.Count; index++)
        {
            var frames = batches[index];
            That(sessions[index].PartyDungeon?.Id == run && sessions[index].CurrentFiendwarPending() is null &&
                frames.Count(row => row is { Kind: 0, Opcode: 27 }) == 1 && frames.Count(row => row is { Kind: 0, Opcode: 28 }) == 1 &&
                frames.Count(row => row is { Kind: 0, Opcode: 29 }) == 1,
                "一人和四人自动入战均安装同一Run，AreaPending合法为空，各恰一次27/28/29");
            int scene = frames.FindIndex(row => row is { Kind: 0, Opcode: 27 });
            int info = frames.FindIndex(row => row is { Kind: 0, Opcode: 28 });
            int mai = frames.FindIndex(row => row is { Kind: 0, Opcode: 32752 });
            int map = frames.FindIndex(row => row is { Kind: 0, Opcode: 29 });
            That(scene < info && info < mai && mai < map && U32(frames[info].Body) == target.Dungeon,
                "真实场景保留27、28、MAI、29顺序和原区域地下城");
            Bytes(frames[map].Body, batches[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body, "驻留成员共享真实地图与怪物对象键");
            var receipt = sessions[index].CurrentFormalDungeonScene()!;
            That(receipt.Entry.RaidEntry!.FiendwarTarget == target && receipt.Monsters.Monsters.Any(monster => monster.MonsterId > 0),
                "正式Run使用冻结target和真实资源怪物");
            var mapBody = frames[map].Body;
            var maze = mode.EntryCatalog!.Find(target.Dungeon)!.Mazes.Single(row => row.SourceOrdinal == target.MazeOrdinal);
            var specification = maze.MapSpecification!.Single(row => row.Position.X == mapBody[0] && row.Position.Y == mapBody[1]);
            var actualMap = specification with { Id = checked((int)U32(mapBody, 14)),
                Path = SelfTestCatalogs.Dungeons(resources.Archive).MapPath(checked((int)U32(mapBody, 14)))! };
            var room = SelfTestCatalogs.Rooms(resources.Archive).Get(actualMap);
            That(Enumerable.Range(0, mapBody[18]).Any(monsterIndex =>
            {
                int at = 19 + monsterIndex * 22, ordinal = checked((int)U32(mapBody, at + 2));
                return mapBody[at + 13] < 5 && mapBody[at + 21] == 0 && ordinal < room.Monsters.Count &&
                    room.Monsters[ordinal] is { MonsterId: > 0, SpecialChild: null } monster && U32(mapBody, at + 8) == monster.MonsterId;
            }), "实际29携带对应真实maze/MAP ordinal的原资源怪物，不用APC或无怪场景充当入图");
        }
        That(locations == Locations() && sessions.Select((session, index) => session.Selected!.Position == selected[index].Position &&
            session.Selected.Return == selected[index].Return).All(value => value), "正式副本安装保持驻留位置与普通Return，未虚构旅行成果");
        battle.Publish(battle.View); battle.Publish(battle.View);
        foreach (var context in contexts) await context.FiendwarResidentEntry!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var peer in peers) That(!read(peer, "resident duplicate snapshot").Any(SceneOrPreparation),
            "Loading期重复tick和快照不产生第二份准备、第二图或第二Run");

        async Task WaitPrepared()
        {
            That(SpinWait.SpinUntil(() => sessions.All(session => session.CurrentFiendwarKeyPreparation() is not null), TimeSpan.FromSeconds(10)),
                "无需新增兵线tick或客户端选图，原完整名册自动进入FWL准备");
            await contexts[coordinator].FiendwarResidentEntry!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        void AssertPrepared(List<WirePacket>[] frames)
        {
            That(frames.All(rows => rows.Count(Preparation) == 1 && !rows.Any(row => row is { Kind: 0, Opcode: 23 or 27 or 28 or 29 })) &&
                sessions.All(session => session.Phase == SessionPhase.MapSelect && session.CurrentFiendwarPending() is null) && sql == Positions(),
                "驻留遇敌不伪造目标23或移动pending，不写SQL，每人仅一份准备offer");
        }
        void StartEnemy(long serial)
        {
            var field = battle.View.Fiendwar!;
            Install(field with { Areas = field.Areas.SetItem(area, field.Areas[area] with { Enemy = null, Warning = false })
                    .SetItem(route.A, field.Areas[route.A] with { Enemy = new(serial, 1), Occupied = false, Monster = null }),
                Timers = field.Timers.Clear().Add(new("move_enemy", route.A), new(clock.GetUtcNow(), clock.GetUtcNow().AddSeconds(1))),
                NextUnit = Math.Max(serial, field.NextUnit) });
            That(battle.View.Fiendwar!.Areas[area].Enemy is null, "仅布置原规则来源敌军，未直接把Enemy写进驻留13");
        }
        void Install(FiendwarFieldState field)
        {
            lock (battleGate)
            {
                var before = battle.View;
                var view = typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!.Invoke(battle,
                    [before with { Revision = before.Revision + 1 }, field with { Revision = field.Revision + 1 }]);
                stateField.SetValue(battle, view);
                typeof(AntonRaidBattle).GetMethod("ScheduleLukeClockLocked", flags)!.Invoke(battle, null);
            }
        }
        string Positions() => fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area FROM characters ORDER BY id");
        string Locations() => fixture.Snapshot("SELECT id,town,area,x,y,return_town,return_area FROM characters ORDER BY id");
        static bool Preparation(WirePacket row) => row is { Kind: 0, Opcode: FiendwarKeyLeaseRequests.Opcode } &&
            row.Body[4] == (byte)FiendwarKeyLeaseKind.Offer && U32(row.Body, 64) == 0;
        static bool SceneOrPreparation(WirePacket row) => row is { Kind: 0, Opcode: 27 or 28 or 29 } || Preparation(row);
    }
}
