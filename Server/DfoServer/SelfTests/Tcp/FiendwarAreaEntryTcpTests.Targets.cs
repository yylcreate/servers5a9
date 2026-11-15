using System.Reflection;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class FiendwarAreaEntryTcpTests
{
    // 复用本组实际TCP已安装的四人Loading，不另起服务。只注入代次更替，验证原生产守卫。
    static void VerifyTargetGuards(GameSession[] sessions, int dungeon, TcpTestResources resources, LukeRaidClockTests.Clock clock)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var admissions = sessions.Select(session => (RaidDungeonAdmission)typeof(GameSession)
            .GetField("raidDungeonAdmission", flags)!.GetValue(session)!).ToArray();
        var actors = admissions.Select(admission => admission.Actor).ToArray();
        var battle = admissions[0].Battle!;
        var areaRows = battle.CaptureFiendwarPending(actors[0])!.Members;
        AccountOwners.Lease.ExecuteGroup(actors.Select(actor => (actor.Owner, actor.Character)).ToArray(), () =>
        {
            var receipts = sessions.Select(session => session.ReplayAntonLoading(dungeon)).ToArray();
            That(receipts.All(receipt => receipt is not null) && receipts.Select(receipt => receipt!.Snapshot.Identity.InstanceId).Distinct().Count() == 1,
                "实际TCP四名Loading保留同一Run，原代可正常重放");
            var receipt = receipts[0]!;
            var oldTarget = receipt.Entry.RaidEntry!.FiendwarTarget!;
            var oldRun = receipt.Snapshot.Identity.InstanceId;
            var selections = sessions.Select((session, index) => new RaidDungeonSelection(admissions[index], dungeon,
                receipts[index]!.Entry.Maze.SourceOrdinal) { FiendwarTarget = receipts[index]!.Entry.RaidEntry!.FiendwarTarget }).ToArray();
            var original = battle.View;
            var replacement = original with { DungeonGenerations = original.DungeonGenerations.SetItem(dungeon, oldTarget.Generation + 1) };
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, replacement);
            That(sessions.All(session => session.ReplayAntonLoading(dungeon) is null), "已发送未加载的旧代Loading不能向新代重放");
            var canInstall = typeof(GameSession).GetMethod("CanInstallRaidDungeon", flags)!;
            That(sessions.Select((session, index) => !(bool)canInstall.Invoke(session, [receipts[index]!.Entry])!).All(value => value),
                "已准备旧代entry不能在新代安装");
            That(battle.ObserveFiendwarRun(oldRun, actors, receipt.Entry.StartMap.Id, loaded: true) is null,
                "原已安装Run迟到Loading事件不能写新代符号");
            var facts = actors.Select((actor, index) => (actor, new DungeonClearFact(receipts[index]!.Snapshot.Identity,
                checked((uint)dungeon), [Guid.NewGuid()]) { ClearMap = receipts[index]!.Entry.BossMap })).ToArray();
            That(battle.CompleteFiendwarDungeon(facts) is null && ReferenceEquals(battle.View, replacement),
                "原Run四人迟到完成事实被拒绝且Battle快照完全不变");

            // 用实际Session预置原选择尚未安装的边界；其它准入条件必须成立，避免空拒绝断言。
            var formalProperty = typeof(GameSession).GetProperty("formalDungeon", flags)!;
            var phaseField = typeof(GameSession).GetField("phase", flags)!;
            var selectionProperty = typeof(GameSession).GetProperty("CurrentDungeonSelection")!;
            var partyProperty = typeof(GameSession).GetProperty("PartyDungeon")!;
            for (int index = 0; index < sessions.Length; index++)
            {
                var session = sessions[index];
                var formal = formalProperty.GetValue(session);
                var party = partyProperty.GetValue(session);
                formalProperty.SetValue(session, null);
                partyProperty.SetValue(session, null);
                phaseField.SetValue(session, SessionPhase.MapSelect);
                try
                {
                    typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, original);
                    session.InstallRaidDungeonSelection(selections[index]);
                    typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, replacement);
                    That(session.CanBeginRaidDungeonSelection(admissions[index]), "旧选择测试的角色owner位置及原Battle准入仍有效");
                    bool rejected = false;
                    try { session.InstallRaidDungeonSelection(selections[index]); }
                    catch (InvalidOperationException) { rejected = true; }
                    That(rejected, "实际Session安装拒绝旧代选择，不能拿新代替换选择target");
                    var prepared = session.PreparePartyDungeon(checked((uint)dungeon), 0, resources.Dungeons,
                        SelfTestCatalogs.Rooms(resources.Archive), null, null, null, null, Guid.NewGuid(), 1);
                    That(prepared is null && session.LastFormalDungeonRejection == "raid-entry-selection-changed",
                        $"实际资源准备入口拒绝旧选择，未分配新Run：{session.LastFormalDungeonRejection}");
                }
                finally
                {
                    formalProperty.SetValue(session, formal); phaseField.SetValue(session, SessionPhase.Loading);
                    partyProperty.SetValue(session, party);
                    selectionProperty.SetValue(session, null);
                    typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, replacement);
                }
            }
            foreach (var actor in actors) battle.ReleaseDungeon(actor, oldRun, fiendwarFailure: false);
            int[] candidates = admissions[0].Catalog.Find(dungeon)!.Mazes.Where(maze => maze.QuestConnectionTokens.Count == 0)
                .Select(maze => maze.SourceOrdinal).ToArray();
            var target = battle.FiendwarTarget(dungeon, candidates)!;
            var identity = receipt.Entry.RaidEntry with { FiendwarTarget = target };
            var nextRun = Guid.NewGuid();
            var runActors = actors.Select((actor, index) => (actor, receipts[index]!.Snapshot.Identity with { InstanceId = nextRun })).ToArray();
            Pending(target);
            using (var uninstalled = battle.ReserveDungeon(identity, checked((uint)dungeon), runActors,
                mazeOrdinal: target.MazeOrdinal, coinLimit: 1))
                That(uninstalled is not null, "旧Run释放后新代能预留，预留撤销沿原实例释放");
            Pending(target);
            using var installed = battle.ReserveDungeon(identity, checked((uint)dungeon), runActors,
                mazeOrdinal: target.MazeOrdinal, coinLimit: 1);
            That(installed is not null, "撤销未安装预留后同一新代能重新预留");
            installed!.CommitFiendwarEntry(nextRun, target, static () => { });
            installed!.Install();
            foreach (var actor in actors) battle.ReleaseDungeon(actor, oldRun);
            That(battle.ObserveFiendwarRun(nextRun, actors, receipt.Entry.StartMap.Id, loaded: false) is not null,
                "迟到旧Run释放不拆新Run，新代正式观察仍可提交");
            var valid = battle.View;
            var expired = valid with { FiendwarExpiredRuns = valid.FiendwarExpiredRuns.Add(nextRun) };
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, expired);
            That(!battle.IsFiendwarRunCurrent(nextRun) && battle.ObserveFiendwarRun(nextRun, actors,
                receipt.Entry.StartMap.Id, loaded: true) is null && ReferenceEquals(battle.View, expired),
                "已标记局部过期的原Run禁止迟到EnterMap写符号，快照完全不变");
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, valid);
            foreach (var actor in actors) battle.ReleaseDungeon(actor, nextRun);

            // 前个Enemy Run的真实Giveup会把军团推进原source；中立重试是独立夹具，
            // 从保存的原兵线开始，不能带着未清source再向更远目标绕过生产移动门禁。
            int sourceArea = areaRows[0].Expected.Position.Area;
            var neutralSource = original.Fiendwar!;
            That(neutralSource.Areas[sourceArea] is { Enemy: null, Monster: null },
                "独立中立重试夹具使用真实入场前已确认无遭遇的source");
            var neutralField = neutralSource with
            {
                Areas = neutralSource.Areas.SetItem(target.Area, new(Monster: new(900001, 1), Occupied: true)),
                Timers = neutralSource.Timers.Clear()
            };
            var neutralView = (AntonRaidBattleView)typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!
                .Invoke(battle, [battle.View, neutralField])!;
            neutralView = neutralView with { FiendwarFailureCounts = original.FiendwarFailureCounts,
                FiendwarRecoveryEnds = original.FiendwarRecoveryEnds };
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, neutralView);
            var neutralTarget = battle.FiendwarTarget(dungeon, candidates)!;
            That(neutralTarget.Side == FiendwarTargetSide.Monster, "重试回归实际选择同一中立serial目标");
            int advanced = 0;
            Guid InstallNeutralRun()
            {
                long recovery = actors.Max(actor => (long)battle.View.FiendwarRecoveryEnds.GetValueOrDefault(actor.Character));
                if (recovery >= clock.GetUtcNow().ToUnixTimeSeconds())
                {
                    int advance = checked((int)((recovery - clock.GetUtcNow().ToUnixTimeSeconds() + 1) * 1000));
                    clock.AdvanceMillisecondsWithoutCallbacks(advance); advanced += advance;
                }
                var id = Guid.NewGuid();
                Pending(neutralTarget);
                using var reservation = battle.ReserveDungeon(identity with { FiendwarTarget = neutralTarget }, checked((uint)dungeon),
                    actors.Select((actor, index) => (actor, receipts[index]!.Snapshot.Identity with { InstanceId = id })).ToArray(),
                    mazeOrdinal: neutralTarget.MazeOrdinal, coinLimit: 1);
                That(reservation is not null, "同一中立serial失败后仍可预留新的正式Run");
                reservation!.CommitFiendwarEntry(id, neutralTarget, static () => { });
                reservation.Install();
                return id;
            }
            var neutralFirst = InstallNeutralRun();
            var firstPending = battle.CaptureFiendwarPending(actors[1]);
            var beforePartial = battle.View.Fiendwar!;
            battle.ReleaseDungeon(actors[0], neutralFirst);
            That(battle.View.FiendwarFailureCounts[actors[0].Character] == 1 &&
                actors.Skip(1).All(actor => battle.View.FiendwarFailureCounts.GetValueOrDefault(actor.Character) == 0 &&
                    ReferenceEquals(battle.CaptureFiendwarPending(actor), firstPending)) &&
                firstPending is { Cancelled: false } && firstPending.Members.Length == actors.Length - 1 &&
                battle.View.Fiendwar == beforePartial && battle.IsFiendwarRunCurrent(neutralFirst),
                "逐人真实退出只消费本人失败，保留其余成员的原Run及pending，不提前全队Giveup");
            foreach (var actor in actors.Skip(1)) battle.ReleaseDungeon(actor, neutralFirst);
            That(battle.View.Fiendwar!.FailedTargets[target.Area].RunId == neutralFirst &&
                battle.View.Fiendwar.Areas[target.Area].Monster?.Serial == neutralTarget.SelectedSerial,
                "首个原Run失败保存RunId，中立仍存活供合法重试");
            var neutralSecond = InstallNeutralRun();
            foreach (var actor in actors) battle.ReleaseDungeon(actor, neutralFirst);
            _ = typeof(AntonRaidBattle).GetMethod("TickFiendwarLocked", flags)!.Invoke(battle, []);
            That(battle.IsFiendwarRunCurrent(neutralSecond) && !battle.View.FiendwarExpiredRuns.Contains(neutralSecond),
                "旧Run迟到Depart与tick不将相同target的新Run判为旧失败");
            foreach (var actor in actors) battle.ReleaseDungeon(actor, neutralSecond);
            That(battle.View.Fiendwar!.FailedTargets[target.Area].RunId == neutralSecond &&
                battle.View.Fiendwar.Areas[target.Area].Monster?.Serial == neutralTarget.SelectedSerial,
                "同target新Run可独立再失败，once身份绑定原RunId");
            for (int count = 3; count <= 6; count++)
            {
                var next = InstallNeutralRun();
                foreach (var actor in actors) battle.ReleaseDungeon(actor, next);
                uint expectedEnd = checked((uint)clock.GetUtcNow().AddSeconds(battle.FiendwarDefinition!.DieImprisonSeconds[
                    Math.Min(count, battle.FiendwarDefinition.DieImprisonSeconds.Length) - 1]).ToUnixTimeSeconds());
                That(actors.All(actor => battle.View.FiendwarFailureCounts[actor.Character] == count &&
                    battle.View.FiendwarRecoveryEnds[actor.Character] == expectedEnd),
                    "个人真实失败按资源档位递增，第六次沿末档封顶，不将中立失败漏罚");
            }
            var beforeRecovery = battle.View;
            var keyFault = InstallNeutralRun();
            foreach (var actor in actors) battle.ReleaseDungeon(actor, keyFault, fiendwarFailure: false);
            That(actors.All(actor => battle.View.FiendwarFailureCounts[actor.Character] == beforeRecovery.FiendwarFailureCounts[actor.Character] &&
                battle.View.FiendwarRecoveryEnds[actor.Character] == beforeRecovery.FiendwarRecoveryEnds[actor.Character]) &&
                battle.View.Fiendwar!.FailedTargets[target.Area].RunId == beforeRecovery.Fiendwar!.FailedTargets[target.Area].RunId,
                "FWL故障释放原已安装Run不消费失败once、不加个人禁闭、不产生Giveup事实");
            var bridgeRun = InstallNeutralRun();
            var beforeBridge = battle.View;
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, beforeBridge with {
                FiendwarExpiredRuns = beforeBridge.FiendwarExpiredRuns.Add(bridgeRun),
                FiendwarBridgeReturns = beforeBridge.FiendwarBridgeReturns.SetItem(bridgeRun, 31) });
            foreach (var actor in actors)
            {
                using var bridge = battle.ReserveFiendwarReturn(actor, bridgeRun);
                That(bridge is { Defeat: false, Destination: 31 }, "已保存成功桥返回事实即使Run尚未Cleared，也不能解释为战败");
                battle.ReleaseDungeon(actor, bridgeRun, fiendwarFailure: bridge!.Defeat);
            }
            That(actors.All(actor => battle.View.FiendwarFailureCounts[actor.Character] == beforeBridge.FiendwarFailureCounts[actor.Character] &&
                battle.View.FiendwarRecoveryEnds[actor.Character] == beforeBridge.FiendwarRecoveryEnds[actor.Character]) &&
                battle.View.Fiendwar!.FailedTargets == beforeBridge.Fiendwar!.FailedTargets,
                "成功Saved桥返回不新增个人次数/禁闭或军团失败事实");
            typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, original);
            clock.AdvanceMillisecondsWithoutCallbacks(-advanced);
            return true;

            void Pending(FiendwarDungeonTarget nextTarget)
            {
                That(battle.ReserveFiendwarPending(areaRows, areaRows[0].Expected.Position.Area, nextTarget) is not null,
                    "新目标代沿原source到目标的pending预留，真实安全位置不提前变化");
            }
        });
    }
}
