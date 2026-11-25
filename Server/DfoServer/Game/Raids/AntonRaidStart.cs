using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Party;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Game.Raids;

internal sealed record RaidStarted(Guid InstanceId, DateTimeOffset StartedAt,
    ImmutableArray<(ushort Character, byte Slot, byte Squad)> Participants, byte Phase = 0);
internal sealed record RaidLifecycleAdmission(string Source, DateTimeOffset At, int? Week = null, int? WeeklyLimit = null,
    int? DailyAccountLimit = null, int? FiendwarGuideRoute = null);
internal sealed record RaidStartReservation(RaidActor Actor, Character Expected, Location Position, InventoryPlan Inventory)
{
    public RaidLifecycleAdmission? Lifecycle { get; init; }
    public SingleDungeonAdmission? SingleBinding { get; init; }
}
internal sealed record RaidStartReceipt(RaidParty Party, ImmutableArray<RaidStartReservation> Reservations,
    ImmutableArray<Character> Characters, PartyNotice[] Squads, RaidCost Cost)
{
    public bool Resync { get; init; }
    public AntonRaidBattleView? Battle { get; init; }
}
internal sealed record RaidStartResult(ushort Error, string Reason, RaidStartReceipt? Receipt = null, bool Replay = false);
internal sealed record RaidCostStatus(ushort Character, byte State, short Count);

// 全团费用与位置沿同一外层事务提交；回执只用于本次发布，不存另一份在线资产。
internal interface IRaidStartStore
{
    int FiendwarGuideRoute(RaidActor actor, DateTimeOffset now);
    ImmutableArray<Character> CommitRaidStart(RaidKind kind, RaidDefinition definition, Guid instance, IReadOnlyList<RaidStartReservation> reservations);
}

// 发起连接已持自己的门禁；其余门禁只尝试获取，忙时立即拒绝，避免与既有组队命令相互等待。
internal sealed class RaidStartCommands : IDisposable
{
    readonly List<SemaphoreSlim> held = [];
    public static RaidStartCommands? TryEnter(RaidParty party, Game.Session.GameSession initiator) =>
        TryEnter(party, initiator, out _);

    internal static RaidStartCommands? TryEnter(RaidParty party, Game.Session.GameSession initiator, out SemaphoreSlim? busy)
    {
        busy = null;
        var scope = new RaidStartCommands();
        foreach (var member in party.Members.OrderBy(m => m.Actor.Owner.Account, StringComparer.Ordinal))
        {
            if (ReferenceEquals(member.Actor.Session, initiator)) continue;
            var gate = member.Actor.Session.CommandGate;
            if (!gate.Wait(0)) { busy = gate; scope.Dispose(); return null; }
            scope.held.Add(gate);
        }
        return scope;
    }
    public void Dispose() { foreach (var gate in held.AsEnumerable().Reverse()) gate.Release(); held.Clear(); }
}

internal sealed class AntonRaidStart(RaidRegistry registry, PartyService parties, IRaidStartStore store,
    TownCatalog towns, EpicPieceCatalog pieces, TimeProvider? clock = null, bool phaseProgress = false,
    AntonResourceRewards? rewards = null, LukeRaidClocks? timers = null, PreyGuideRewards? preyRewards = null,
    FiendwarRewards? fiendwarRewards = null, Random? fiendwarMazeRandom = null, PreyGuideRewards? preyTeamRewards = null,
    DungeonDropControlSettings? dropControl = null, DungeonIncountCatalog? incounts = null,
    FiendwarFacilityCatalog? fiendwarFacilities = null, Action<RaidClearAnnouncement>? announceClear = null)
{
#if DEBUG
    internal bool DebugIgnorePreyEntryLimits { get; init; }
    internal bool DebugIgnorePreyRewardLimits { get; init; }
#endif
    internal bool LeaveExpiredAnton(RaidActor actor, Guid instance)
    {
        // 调用方持原连接门禁；只清理该次已失败实例，不能退出随后重建的团。
        var change = Leave(actor, actor.Character, instance);
        if (change is null) return false;
        // 复用已证强退ACK665关闭本人的团本窗口；名册与目录沿既有发布链更新。
        registry.Publish(change with { Kicked = true });
        return true;
    }

    internal Game.Town.TownTravelReceipt? ReturnPreyWaiting(RaidActor actor, Guid instance, bool completedPhase = false)
    {
        var result = actor.Owner.Execute(() =>
        {
            Game.Town.TownTravelReceipt? receipt;
            if (completedPhase)
            {
                var battle = actor.Session.CurrentRaidBattle(actor);
                receipt = battle is { Kind: RaidKind.Prey, PreyGuide: false } && battle.View.Phase == 1 &&
                    battle.View.Phase + 1 == battle.PhaseCount &&
                    battle.RequiresLukeCompletedPhaseReturn(actor, instance, battle.View.Phase)
                        ? actor.Session.ReturnLukeRejoinToWaiting(actor) : null;
            }
            else receipt = actor.Session.ReturnFailedPreyWaiting(actor, instance);
            // 位置SQL成功后才解除本实例的临时Party；攻坚成员与整局标记仍由原Raid保留。
            PartyNotice[] notices = receipt is not null && parties.Current(actor.Session)?.PreyBattleId == instance
                ? parties.DetachNotices(actor.Session) : [];
            return (Receipt: receipt, Notices: notices);
        });
        if (result.Notices.Length != 0) parties.Publish(result.Notices);
        return result.Receipt;
    }

    public RaidChange? Leave(RaidActor actor, ushort target, Guid? expiredAntonInstance = null)
    {
        var result = actor.Owner.Execute<(RaidChange? Change, PartyNotice[] Notices, AntonRaidBattle? Battle, AntonRaidBattleView? BeforeBattle)>(() =>
        {
            var departingBattle = actor.Session.CurrentRaidBattle(actor);
            var beforeBattle = departingBattle?.View;
            var before = registry.Find(actor);
            // 旧超时回调在任何票据写入前拒绝，不能先放弃后来新团的恢复资格。
            if (expiredAntonInstance is { } expected && (!actor.IsCurrent || departingBattle is not { Kind: RaidKind.Anton or RaidKind.Fiendwar, View.PhaseExpired: true } ||
                departingBattle.Instance != expected || before?.Started?.InstanceId != expected))
                return (null, [], departingBattle, beforeBattle);
            Game.Town.TownTravelReceipt? townReturn = null;
            if (target == actor.Character && actor.CanManage && before is { Type: 3 } &&
                actor.Session.Selected?.Position is { Town: 59 } pos &&
                (before.Guide ? pos.Area is >= 3 and <= 5 : pos.Area is >= 2 and <= 5))
            {
                townReturn = actor.Session.ReturnPreyLobby(actor, before);
                if (townReturn is null) return (null, [], departingBattle, beforeBattle);
            }
            if (target == actor.Character && actor.CanManage && departingBattle is { Kind: RaidKind.Fiendwar } &&
                registry.Find(actor)?.Started?.InstanceId == departingBattle.Instance)
                actor.Session.RecordFiendwarDeparture(actor, departingBattle, disconnected: false);
            var change = registry.Leave(actor, target);
            if (change is not null && townReturn is not null) change = change with { TownReturn = townReturn };
            if (change is { Before.Started: { } started, Removed: { } departed })
                departed.Session.DetachRaidCombatStart(departed, started.InstanceId);
            PartyNotice[] notices = change?.Before.Started is not null && change.Removed is { } removed
                ? parties.DetachNotices(removed.Session) : [];
            return (Change: change, Notices: notices, Battle: departingBattle, BeforeBattle: beforeBattle);
        });
        if (result.Notices.Length != 0) parties.Publish(result.Notices);
        if (result.Battle is { Kind: RaidKind.Luke } battle && !ReferenceEquals(battle.View, result.BeforeBattle)) battle.Publish(battle.View);
        return result.Change is { Before.Type: 2, Removed: { } removedActor } change
            ? change with { TownReturn = TryReturnFiendwarLobby(actor, removedActor) } : result.Change;
    }

    static Game.Town.TownTravelReceipt? TryReturnFiendwarLobby(RaidActor caller, RaidActor removed)
    {
        bool self = ReferenceEquals(removed.Session, caller.Session);
        bool acquired = false;
        if (!self)
        {
            acquired = removed.Session.CommandGate.Wait(50);
            if (!acquired) return null;
        }
        try
        {
            return removed.Session.ReturnFiendwarLobby(removed);
        }
        catch (Exception error) when (error is System.Data.Common.DbException ||
            (error is InvalidOperationException && !removed.IsCurrent))
        {
            return null;
        }
        finally
        {
            if (acquired) removed.Session.CommandGate.Release();
        }
    }

    public RaidStartResult Start(RaidActor actor, RaidParty expected, RaidDefinition definition)
    {
        if (expected.Leader != actor.Character) return new(8, "not-leader");
        if (expected.Started is not null) return new(0, "already-started", Replay: true);
        bool preyGuide = definition.Type == 3 && expected.Guide && expected.Capacity == 1 && expected.Members.Length == 1 && preyRewards is not null;
        bool preyTeam = definition.Type == 3 && !expected.Guide && preyTeamRewards is not null;
        bool prey = preyGuide || preyTeam;
        if (preyTeam)
        {
            if (definition.Resources?.PreyTeam is not { PreyTeamStartReady: true } teamResources)
                return new(19, "prey-team-definition-unavailable");
            definition = definition with { Resources = teamResources };
        }
        bool fiendwar = definition.Type == 2 && fiendwarRewards is not null && definition.Resources?.Fiendwar is not null;
        if (fiendwar && !expected.Guide && (fiendwarFacilities is null ||
            !ReferenceEquals(fiendwarFacilities.Entries, definition.Resources!.EntryCatalog)))
            return new(19, "fiendwar-facility-definition-unavailable");
        if (fiendwar && expected.Guide)
        {
            if (expected.Capacity != 1 || expected.Members.Length != 1 ||
                definition.Resources?.FiendwarGuide is not { ResourcesReady: true, EntryCatalog.Ready: true, Fiendwar.Guide: true } guideResources)
                return new(19, "fiendwar-guide-definition-unavailable");
            definition = definition with { MemberMax = 1, StartMinimum = 1, Resources = guideResources };
        }
        if (definition.Type != 0 && !prey && !fiendwar || definition.Resources?.Script is not { Issues.IsEmpty: true, EntryCost: { } cost, WaitingRoom: { } room })
            return new(19, "anton-start-definition-unavailable");
        if (definition.Resources.MissingItems.Contains(cost.ItemId)) return new(19, "entry-cost-resource-missing");
        if (expected.Members.Length < definition.StartMinimum) return new(22, "too-few-members");
        if (expected.Members.Length > definition.MemberMax || expected.Members.Length is < 1 or > 20 ||
            (!fiendwar && !preyTeam && (expected.Members.Any(m => m.Squad is < 1 or > 5) || expected.Members.GroupBy(m => m.Squad).Any(g => g.Count() > 4))))
            return new(19, "squads-unassigned");
        if (preyTeam && (expected.Members.Any(member => member.Squad is < 1 or > 3 ||
            member.PreyPosition / 10 != member.Squad || member.PreyPosition % 10 is < 1 or > 4) ||
            expected.Members.Select(member => member.PreyPosition).Distinct().Count() != expected.Members.Length))
            return new(19, "prey-team-positions-unassigned");
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var reservations = PlanReservations(expected, cost, room, towns, pieces, now, out var rejection);
        if (rejection is not null) return new(19, rejection);
        // 资源政策只由Runtime装配；不改变显式领域夹具或关闭阶段推进时的行为。
        if (!prey && !fiendwar && rewards is not null)
            reservations = reservations.Select(row => row with { Lifecycle = new( AntonResourceRewards.Source, now,
                Game.Dungeons.DungeonIncountPolicy.Period(now).Week, RaidRewardRules.WeeklyClearLimit) }).ToImmutableArray();
        // etc/raid/anton.etc [PHASE TIME OVER]；沿Luke现有秒制与激活锚点，是本服约定，非客户端原厂证明。
        LukeRaidPhaseTimeoutPolicy? timeout = null;
        if (!prey && !fiendwar && rewards is not null)
        {
            var limits = definition.Resources.Script.Headers.Where(row => row.Tag == "[phase time over]").ToArray();
            if (limits is not [var limit]) return new(19, "anton-phase-timeout-unavailable");
            timeout = new("anton-local-phase-seconds-v1;etc/raid/anton.etc", limit.Values.Select(row => row.Number).ToImmutableArray());
            if (!timeout.Matches(definition.Resources.Script)) return new(19, "anton-phase-timeout-unavailable");
        }
        ImmutableDictionary<ushort, ImmutableArray<RaidPhaseRewardPolicy>>? memberRewards = null;
        decimal epicMultiplier = dropControl?.Current.ResolveReward(DfoServer.Game.Dungeons.DungeonDropScope.Raid)?.Equipment ?? 1;
        var completion = preyGuide ? preyRewards!.Create(actor.Session.PremiumPcRoom, epicMultiplier: epicMultiplier,
            privilege: reservations.Single().Expected.Inventory.PrivilegeService.IsActive(now.ToUnixTimeSeconds())) : null;
        if (preyTeam)
        {
            var policies = reservations.ToDictionary(member => member.Actor.Character,
                member => preyTeamRewards!.CreateTeam(member.Actor.Session.PremiumPcRoom,
                    member.Expected.Inventory.PrivilegeService.IsActive(now.ToUnixTimeSeconds()), epicMultiplier: epicMultiplier));
            completion = policies[actor.Character];
            memberRewards = policies.ToImmutableDictionary(row => row.Key,
                row => row.Value.Phases.Select(phase => phase.Rewards).ToImmutableArray());
        }
        if (completion is not null)
        {
            int daily = definition.Resources.Script.Headers.Single(row => row.Tag == "[daily account enter limit]").Values.Single().Number;
#if DEBUG
            bool ignoreEntryLimits = prey && DebugIgnorePreyEntryLimits;
            if (prey && DebugIgnorePreyRewardLimits)
                completion = completion with { WeeklyClearLimit = int.MaxValue,
                    Phases = completion.Phases.Select(phase => phase with { WeeklyEligibilityLimit = int.MaxValue }).ToImmutableArray() };
#else
            const bool ignoreEntryLimits = false;
#endif
            // 调试策略只改变内存额度，仍沿原事务保存入场、扣票及奖励记录。
            reservations = reservations.Select(row => row with { Lifecycle = new(completion.Source, now,
                ignoreEntryLimits ? null : completion.Cycle.Key(now),
                ignoreEntryLimits ? null : completion.WeeklyClearLimit, ignoreEntryLimits ? null : daily) }).ToImmutableArray();
            int total = definition.Resources.Script.Headers.Single(row => row.Tag == "[phase total time over]").Values.Single().Number;
            timeout = new(completion.Source, Enumerable.Repeat(total, definition.Resources.Script.Phases.Length).ToImmutableArray());
        }
        int guideRoute = fiendwar && expected.Guide ? store.FiendwarGuideRoute(actor, now) : 0;
        if (preyGuide && incounts is not null)
        {
            var group = incounts.SingleGroups.SingleOrDefault(group => group.Id == 3);
            if (group is null) return new(19, "prey-guide-binding-group-missing");
            var binding = SingleDungeonAdmission.At(group, clock ?? TimeProvider.System);
            reservations = reservations.Select(row => row with { SingleBinding = binding }).ToImmutableArray();
        }
        if (fiendwar)
        {
            if (expected.Members.Any(member => RaidAdmissionPlan.Rejection(member.Actor.Session.ChannelEntry,
                member.Actor.Session.Selected!) is not null || parties.Current(member.Actor.Session) is not null))
                return new(19, "fiendwar-member-not-ready");
            // 在全团owner/事务之外抽取每人完整结果，SQL重试与网络重发均复用原产物。
            var policies = reservations.ToDictionary(member => member.Actor.Character,
                member => expected.Guide ? fiendwarRewards!.CreateGuide(member.Actor.Session.PremiumPcRoom,
                    member.Expected.Inventory.PrivilegeService.IsActive(now.ToUnixTimeSeconds()), epicMultiplier: epicMultiplier) :
                    fiendwarRewards!.Create(member.Actor.Session.PremiumPcRoom,
                        member.Expected.Inventory.PrivilegeService.IsActive(now.ToUnixTimeSeconds()), epicMultiplier: epicMultiplier));
            completion = policies[actor.Character];
            memberRewards = policies.ToImmutableDictionary(row => row.Key,
                row => row.Value.Phases.Select(phase => phase.Rewards).ToImmutableArray());
            reservations = reservations.Select(row => row with { Lifecycle = new(completion.Source, now,
                completion.Cycle.Key(now), completion.WeeklyClearLimit, definition.Resources.Fiendwar!.DailyAccountLimit, expected.Guide ? guideRoute : null) }).ToImmutableArray();
        }
        var kind = fiendwar ? RaidKind.Fiendwar : prey ? RaidKind.Prey : RaidKind.Anton;
        AccountMaterialDefinition? songLimit = preyGuide ? preyRewards!.UndefeatedSongLimit
            : preyTeam ? preyTeamRewards!.UndefeatedSongLimit
            : fiendwar ? fiendwarRewards!.UndefeatedSongLimit : null;
        var battle = new AntonRaidBattle(definition.Resources.Script, kind: kind, completion: completion,
            antonPhaseProgress: !prey && !fiendwar && phaseProgress, clock: clock, antonRewards: prey || fiendwar ? null : rewards, phaseTimeout: timeout,
            fiendwar: fiendwar ? definition.Resources.Fiendwar : null, memberRewards: memberRewards, fiendwarRoute: guideRoute,
            fiendwarMazeRandom: fiendwarMazeRandom, preyGuide: preyGuide, epicMultiplier: epicMultiplier, undefeatedSongLimit: songLimit,
            fiendwarFacilities: fiendwar && !definition.Resources.Fiendwar!.Guide ? fiendwarFacilities : null);
        battle.ConfigureClearAnnouncement(expected, announceClear);
        battle.PrepareRaidPayments(reservations);
        var timerLease = timers?.Reserve(battle);
        if (timers is not null && timerLease is null) return new(19, "anton-clock-capacity");
        bool installed = false;
        try
        {
            var startResult = RaidOwnerGroup.Execute(kind, reservations.Select(r => (r.Actor.Owner, r.Expected.Id)).ToArray(), () =>
            {
                if (registry.Find(actor)?.Started is not null) return new RaidStartResult(0, "already-started", Replay: true);
                var combat = new List<Game.Session.GameSession.RaidCombatStartBinding>();
                foreach (var reservation in reservations)
                {
                    var binding = reservation.Actor.Session.PrepareRaidCombatStart(reservation.Actor, battle);
                    if (binding is null) return new RaidStartResult(19, "raid-combat-binding-conflict");
                    combat.Add(binding);
                }
                (RaidStarted Start, ImmutableArray<Character> Characters) CommitMembers()
                {
                    var instance = battle.Instance;
                    var committed = store.CommitRaidStart(kind, definition, instance, reservations);
                    for (int i = 0; i < reservations.Length; i++)
                        reservations[i].Actor.Session.InstallRaidStart(reservations[i], committed[i]);
                    foreach (var binding in combat) binding.Install();
                    return (new RaidStarted(instance, now, expected.Members.OrderBy(m => m.Slot)
                        .Select(m => (m.Actor.Character, m.Slot, m.Squad)).ToImmutableArray()), committed);
                }
                var result = registry.CommitStart(actor, expected, reservations, cost, () =>
                {
                    if (!fiendwar && !preyTeam) return parties.CreateRaidSquads(expected, CommitMembers);
                    if (expected.Members.Any(member => parties.Current(member.Actor.Session) is not null)) return null;
                    var committed = CommitMembers();
                    return (committed.Start, committed.Characters, Array.Empty<PartyNotice>());
                });
                return result.Receipt is { } receipt ? result with { Receipt = receipt with { Battle = battle.View } } : result;
            });
            if (startResult.Receipt is not null)
            {
                installed = true;
                timerLease?.Activate();
                return startResult with { Receipt = startResult.Receipt with { Battle = battle.View } };
            }
            return startResult;
        }
        catch (RaidLifecycleRejectedException error) { return new(19, error.Reason); }
        catch (SingleDungeonAdmissionRejectedException error) { return new(19, error.Message); }
        catch (InvalidOperationException) when (reservations.Any(r => !r.Actor.IsCurrent))
        { return new(19, "member-owner-changed"); }
        finally { if (!installed) timerLease?.Dispose(); }
    }

    internal static ImmutableArray<RaidStartReservation> PlanReservations(RaidParty expected, RaidCost cost, RaidWaitingRoom room,
        TownCatalog towns, EpicPieceCatalog pieces, DateTimeOffset now, out string? rejection)
    {
        if (room.Town is < 0 or > 255 || room.Area is < 0 or > 255 ||
            !towns.Areas.TryGetValue(((byte)room.Town, (byte)room.Area), out var area))
        { rejection = "waiting-room-landing-unavailable"; return []; }
        var plans = ImmutableArray.CreateBuilder<RaidStartReservation>(expected.Members.Length);
        foreach (var member in expected.Members.OrderBy(m => m.Slot))
        {
            var captured = member.Actor.Session.CaptureRaidStart(member.Actor);
            if (captured is null) { rejection = "member-state-changed"; return []; }
            var completed = QuestCompletion(captured);
            var target = new Location(area.Town, area.Area, 0, 0);
            if (towns.DestinationAdmission(target, captured.Level, completed) != "ready") { rejection = "waiting-room-access-denied"; return []; }
            // 已在候战区的合法位置保持不动；跨区才读取真实门或到达标记。
            var landing = captured.Position.Town == target.Town && captured.Position.Area == target.Area &&
                towns.IsPosition(captured.Position, completed) ? captured.Position :
                towns.Entrance(captured.Position, target, completed) ?? area.Map(completed).Links
                .Where(l => l.Gate.Door).OrderBy(l => l.Town).ThenBy(l => l.Area)
                .Select(l => towns.Entrance(new(l.Town, l.Area, 0, 0), target, completed)).FirstOrDefault(p => p is not null);
            if (landing is null) { rejection = "waiting-room-landing-unavailable"; return []; }
            // 数量取匹配 PVF 的 ENTRY COST，集中在资源声明；不解释658的0/1为扣费命令。
            var payment = InventoryMaterialConsumptionService.Plan(captured.Inventory, [new(cost.ItemId, cost.Count)], pieces, now);
            if (!payment.Accepted || payment.Plan is null) { rejection = "entry-cost-insufficient"; return []; }
            plans.Add(new(member.Actor, captured, landing, payment.Plan));
        }
        rejection = null;
        return plans.ToImmutable();
    }

    static IReadOnlySet<int> QuestCompletion(Character character) => DfoServer.Game.Quests.QuestEligibility.Completed(character);

    public static RaidCostStatus Cost(RaidActor actor, RaidCost cost, bool committed = false)
    {
        return actor.Session.CaptureRaidCost(actor, cost, committed);
    }
}
