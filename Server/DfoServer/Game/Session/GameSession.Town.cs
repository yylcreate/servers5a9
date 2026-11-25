using DfoServer.Game.Town;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    private (NpcTownVisit Visit, long Epoch)? npcTownVisit;

    // 已进入提交的任务依赖原角色快照恢复；未提交手册与已提交的券回执不排斥城镇操作，按普通操作自然失效。
    bool HasPendingTownQuestCommit => formalDungeon is { PendingHopeReward: not null, HopeRewardConfirmed: false } || pendingTrainingCopy is not null || pendingPvpSkills is not null || pendingCommunication is not null || pendingQuestCompletion is not null || pendingQuestLifecycle is not null ||
        pendingQuestQuickClear is { CommitStarted: true } or { Committed: null, Plan.IsPreparedSkip: false } || HasPendingQuestScene;

    public bool Move(PositionRequest request) => owner.Execute(() =>
    {
        if (pendingRental is not null || HasPendingTownQuestCommit || Phase != SessionPhase.Town || Selected is null)
            return false;
        var target = TownTravel.Walk(Selected, request, towns, completed);
        if (target is null)
            return false;
        if (target != Selected.Position)
        {
            var saved = SaveTownPosition(Selected, target, Selected.Return);
            if (saved is null) return false;
            Selected = saved;
        }
        return true;
    });

    public bool Travel(AreaRequest request) => Travel(request, out _);

    public bool Travel(AreaRequest request, out TownTravelReceipt? receipt)
    {
        receipt = owner.Execute(() => CommitTravel(Phase == SessionPhase.Town && Selected is not null
            ? TownTravel.Plan(Selected, request, towns, completed, ChannelEntry,
                npcTownVisit is { } visit && visit.Epoch == SelectionEpoch ? visit.Visit : null,
                raidRegistry?.FindCurrent(this, SelectionEpoch) is { Type: 2, Guide: false, Started: null },
                raidRegistry?.FindCurrent(this, SelectionEpoch) is { Type: 2, Guide: true, Started: null },
                raidCombat is { Actor.IsCurrent: true, Battle.Kind: Game.Raids.RaidKind.Fiendwar },
                HasPreyTeamTownAccess || HasPreyPreparationBoardingAccess &&
                    request is { Town: 59, Area: 3, PreviousTown: 59, PreviousArea: 2, Movement: 5, PathKind: 0, TargetNpc: 0 },
                raidRegistry?.FindCurrent(this, SelectionEpoch)?.Type,
                raidRegistry?.FindCurrent(this, SelectionEpoch)?.Guide ?? false)
            : TownTravelPlan.Reject("not-ready")));
        return receipt is not null;
    }

    public bool LeaveRoom() => LeaveRoom(out _);

    public bool LeaveRoom(out TownTravelReceipt? receipt)
    {
        receipt = owner.Execute(() => CommitTravel(Phase == SessionPhase.Town && Selected is not null
            ? TownTravel.LeaveRoom(Selected, towns, completed, ChannelEntry)
            : TownTravelPlan.Reject("not-in-ready-room")));
        return receipt is not null;
    }

    TownTravelReceipt? CommitTravel(TownTravelPlan plan)
    {
        TravelReason = plan.Reason;
        if (pendingRental is not null || HasPendingTownQuestCommit || !plan.Accepted)
            return null;
        // 候战街区属于当前卢克攻坚队；普通队伍、旧选角身份及客户端目标坐标都不能授权。
        if (plan.Position is { Town: 32, Area: 4 } &&
            (ChannelEntry?.Type != 32 || raidRegistry?.FindCurrent(this, SelectionEpoch) is not { Type: 1 }))
        {
            TravelReason = "luke-raid-required";
            return null;
        }
        if (plan.Position is { Town: 59, Area: >= 2 and <= 5 } preyTarget &&
            (ChannelEntry?.Type != 50 || raidRegistry?.FindCurrent(this, SelectionEpoch) is not { Type: 3 } ||
                preyTarget.Area >= 3 && !HasPreyTeamTownAccess &&
                    !(preyTarget.Area == 3 && HasPreyPreparationBoardingAccess)))
        {
            TravelReason = "prey-raid-required";
            return null;
        }
        // 等待区只允许当前真实魔界大战队伍进入；拒绝必须发生在保存位置和发布切图之前。
        if (ChannelEntry?.Type == 54 && Selected?.Position is { Town: 67, Area: 1 } &&
            plan.Position is { Town: 67, Area: 2 } &&
            (CurrentParty?.Invoke() is not { Settings.Kind: 5 } party ||
             !party.Members.Any(member => ReferenceEquals(member.Actor.Session, this) &&
                 member.Actor.Epoch == SelectionEpoch && member.IsCurrent())))
        {
            TravelReason = "evildom-war-party-required";
            return null;
        }
        var fiendwar = raidCombat is { Actor.IsCurrent: true, Battle.Kind: Game.Raids.RaidKind.Fiendwar } binding ? binding : null;
        if (plan.Position is { Town: Characters.ChannelAreaLanding.EvildomWarChallengeTown, Area: 2 } &&
            (ChannelEntry?.Type != Characters.ChannelAreaLanding.EvildomWarChallengeType ||
                !HasCurrentEvildomWarChallengeSeat(CurrentParty?.Invoke())))
        {
            TravelReason = "evildom-war-challenge-party-required";
            return null;
        }
        if (plan.Position is { Town: 57, Area: >= 2 } && fiendwar is null)
        {
            // 624先将已创建的团送到625候战，随后才发666；候战与开战后的战场资格不同。
            var preparing = raidRegistry?.FindCurrent(this, SelectionEpoch);
            if (ChannelEntry?.Type != 45 || preparing is not { Type: 2, Started: null } ||
                plan.Position.Area != (preparing.Guide ? 33 : 2))
            { TravelReason = "fiendwar-raid-or-battle-required"; return null; }
        }
        bool fiendwarExit = fiendwar is { FiendwarFinalExitCommitted: false } &&
            CanChangeTownParty && formalDungeon is null && PartyDungeon is null && CurrentDungeonSelection is null &&
            Selected is { Position.Town: 57 } departing && departing.Position.Area == fiendwar.Battle.FiendwarBaseArea &&
            plan.Position is { Town: 57, Area: 1 } && fiendwar.Battle.CanExitFiendwarWaiting(fiendwar.Actor);
        using var movement = fiendwar is not null && !fiendwarExit && plan.Position is { Town: 57 } target
            ? fiendwar.Battle.ReserveFiendwarMovement(fiendwar.Actor, target.Area, allowEncounter: false) : null;
        if (fiendwar is not null && !fiendwarExit && movement is null)
        { TravelReason = "fiendwar-area-unavailable"; return null; }
        var prey = raidCombat is { Actor.IsCurrent: true, Battle.Kind: Game.Raids.RaidKind.Prey, Battle.PreyGuide: false } preyBinding
            ? preyBinding : null;
        using var sideEntry = prey is not null && plan.Position is { Town: 59, Area: 4 or 5 } side
            ? prey.Battle.ReservePreySideEntry(prey.Actor, side.Area) : null;
        if (prey is not null && plan.Position is { Town: 59, Area: 4 or 5 } && sideEntry is null)
        { TravelReason = "prey-boarding-full"; return null; }
        var hallEntry = towns.IsGuildHall(plan.Position!, completed) && !towns.IsGuildHall(Selected!.Position, completed)
            ? new DfoServer.Game.BattlePass.GuildHallEntryFact(Guid.NewGuid(),
                (timeProvider ?? TimeProvider.System).GetUtcNow(), timeProvider ?? TimeProvider.System,
                Selected!.Id, Selected.Guild?.Id ?? 0, Selected.Position, plan.Position!) : null;
        var saved = SaveTownPosition(Selected!, plan.Position!, plan.Return, hallEntry);
        if (saved is null) { TravelReason = "guild-membership-required"; return null; }
        Selected = saved;
        // 位置保存失败不消费出口；保留原奖励绑定供重复660，旧最终返场任务据此停止。
        if (fiendwarExit) fiendwar!.FiendwarFinalExitCommitted = true;
        movement?.Install();
        // 保存成功后才替换来源；失败重试保留原票据，不提前消耗也不制造成功入场。
        npcTownVisit = plan.NpcVisit is { } visit ? (visit, SelectionEpoch) : null;
        InvalidateImageCommunication();
        InvalidateExpertJobStore();
        return new(Selected, owner.Generation, SelectionEpoch)
            { BattlePassMissionAt = hallEntry?.Clock.GetUtcNow(), RaidBattleChange = RecordPreyTownLocation() };
    }

    Game.Characters.Character? SaveTownPosition(Game.Characters.Character character,
        GameWorld.Towns.Location position, GameWorld.Towns.Location? returnPoint,
        DfoServer.Game.BattlePass.GuildHallEntryFact? hallEntry = null) =>
        towns.IsGuildHall(position, completed)
            ? repository is Game.Guild.IGuildHallStore hall ? hall.SaveGuildHallPosition(owner, character, position, returnPoint, hallEntry) : null
            : repository.Save(owner, character, position, returnPoint);

    public bool CanPublishTravel(TownTravelReceipt receipt) => owner.Execute(() =>
    {
        if (ReadState(Phase) is not (UserState.Town or UserState.PvpTown) || receipt.Generation != owner.Generation || !MatchesSelection(receipt.SelectionEpoch, receipt.Character.Id))
            return false;
        // 同次选角内不能静默丢掉已提交切图并继续收请求；让连接关闭后重读持久位置。
        if (!ReferenceEquals(Selected, receipt.Character))
            throw new InvalidOperationException("Town travel snapshot changed before publication");
        return true;
    });
}
