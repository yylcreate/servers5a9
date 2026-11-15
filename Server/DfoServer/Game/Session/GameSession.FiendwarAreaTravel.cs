using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Raids;
using DfoServer.Game.Town;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    internal Func<FiendwarTransitionReceipt, Task<bool>>? FiendwarAreaTravelArrived { private get; set; }
    internal Action<FiendwarTransitionReceipt>? FiendwarAreaTravelRestore { private get; set; }
    IFiendwarAreaTravelStore? FiendwarAreaTravelStore => repository as IFiendwarAreaTravelStore;

    // 等待真实发送时成员命令门禁已释放，合法后继快照使旧回执失效，不作为普通旅行不变量异常。
    internal bool CanPublishFiendwarTransition(FiendwarTransitionReceipt receipt) => owner.IsCurrent &&
        owner.Generation == receipt.Generation && SelectionEpoch == receipt.SelectionEpoch &&
        ReferenceEquals(receipt.Actor.Session, this) && receipt.Actor.IsCurrent &&
        (receipt.Restoring ? Phase is SessionPhase.Town or SessionPhase.MapSelect && formalDungeon is null &&
            Selected?.Id == receipt.Expected.Id && receipt.Pending.CanRestore(receipt.Actor) :
            Phase == SessionPhase.Town && ReferenceEquals(Selected, receipt.Expected) && receipt.Pending.IsCurrent &&
            ReferenceEquals(CurrentFiendwarPending(), receipt.Pending));

    internal AntonRaidBattle.FiendwarPending? CurrentFiendwarPending() =>
        raidCombat is { Battle.Kind: RaidKind.Fiendwar } raid ? raid.Battle.CaptureFiendwarPending(raid.Actor) : null;

    // 由原发送泵在准确source恢复23写出后、本人owner内收尾；Battle锁只负责排队，不跨owner。
    internal void FinishFiendwarSourceRestore(FiendwarTransitionReceipt receipt)
    {
        if (!receipt.Restoring || !CanPublishFiendwarTransition(receipt) || Phase != SessionPhase.MapSelect ||
            CurrentDungeonSelection?.Raid?.FiendwarTarget != receipt.Pending.Target) return;
        InvalidateFiendwarKeyPreparation();
        CurrentDungeonSelection = null;
        raidDungeonAdmission = null;
        partyPreparation = null;
        preparedPartyDungeon = null;
        SetState(SessionPhase.Town);
    }

    void CancelFiendwarAreaPending()
    {
        if (raidCombat is { Battle.Kind: RaidKind.Fiendwar } raid) raid.Battle.CancelFiendwarPending(raid.Actor);
    }

    internal void CancelFiendwarPendingPreparation(Dungeons.FiendwarEntryPreparation expected)
    {
        try
        {
            owner.Execute(() =>
            {
                if (expected.Takeover is { } transfer && ReferenceEquals(fiendwarKeyEntry, expected) &&
                    fiendwarTakeoverSource?.Transfer == transfer)
                {
                    AntonRaidBattle.DispatchFiendwarTakeoverFailure(transfer);
                    return true;
                }
                if (ReferenceEquals(fiendwarKeyEntry, expected) && formalDungeon is null && raidCombat is { Battle.Kind: RaidKind.Fiendwar } raid &&
                    !raid.Battle.HasInstalledFiendwarPendingRun(raid.Actor))
                {
                    CancelFiendwarAreaPending();
                    if (Phase == SessionPhase.MapSelect)
                    {
                        CurrentDungeonSelection = null; raidDungeonAdmission = null;
                        fiendwarKeyEntry = null; fiendwarKeySelections = null;
                        partyPreparation = null; preparedPartyDungeon = null;
                        SetState(SessionPhase.Town);
                    }
                }
                return true;
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { }
    }

    internal FiendwarAreaTravelReservation? CaptureFiendwarAreaTravel(RaidActor actor, AreaRequest request) =>
        owner.Execute<FiendwarAreaTravelReservation?>(() =>
        {
            if (!actor.IsCurrent || !CanChangeTownParty || ChannelEntry?.Type != 45 ||
                raidCombat is not { Battle.Kind: RaidKind.Fiendwar } binding || binding.Actor != actor ||
                CurrentFiendwarPending() is not null || Selected is not { Position.Town: 57 } character ||
                FiendwarAreaTravelArrived is not { } publish || FiendwarAreaTravelRestore is not { } restore)
                return null;
            var plan = TownTravel.Plan(character, request, towns, completed, ChannelEntry, fiendwarActive: true);
            TravelReason = plan.Reason;
            return plan.Accepted ? new(actor, character, plan, owner.Generation, SelectionEpoch, publish, restore) : null;
        });

    internal bool MatchesFiendwarAreaTravel(FiendwarAreaTravelReservation row) =>
        row.Actor.IsCurrent && ReferenceEquals(row.Actor.Session, this) && row.Actor.Owner == owner &&
        row.Generation == owner.Generation && row.Epoch == SelectionEpoch &&
        (row.PendingId == Guid.Empty ? CanChangeTownParty : Ready && Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement &&
            CurrentFiendwarPending() is { } pending && pending.Id == row.PendingId &&
            pending.RunId == formalDungeon?.Run.Snapshot.Identity.InstanceId) &&
        ReferenceEquals(Selected, row.Expected) && row.Plan.Accepted &&
        raidCombat is { Battle.Kind: RaidKind.Fiendwar } binding && binding.Actor == row.Actor;

    internal static FiendwarAreaTravelReceipt[] PrepareFiendwarAreaTransition(FiendwarAreaTravelReservation[] rows,
        FiendwarAreaEncounter encounter, Func<bool> current) => AccountOwners.Lease.ExecuteGroup(
        rows.Select(row => (row.Actor.Owner, row.Actor.Character)).ToArray(), () =>
        {
            if (!current() || rows.Any(row => !row.Actor.Session.MatchesFiendwarAreaTravel(row)))
                return [];
            if (encounter.Battle.ReserveFiendwarPending(rows, encounter.Source, encounter.Target) is not { } pending) return [];
            return rows.Select(row => new FiendwarAreaTravelReceipt(row.Actor, pending.Receipt(row), row.Publish)).ToArray();
        });

    // 已持原全组owner与PartyDungeonInstance gate；死亡个人账本已提交，失败保留同一ClearFact重试。
    internal static AntonRaidBattleChange? CommitFiendwarAreaClear(
        (RaidActor Actor, Dungeons.DungeonClearFact Fact)[] facts, AntonRaidBattle battle,
        AntonRaidBattle.FiendwarPending pending)
    {
        if (!pending.IsCurrent || pending.RunId != facts[0].Fact.Identity.InstanceId ||
            !pending.Members.Select(row => row.Actor).ToHashSet().SetEquals(facts.Select(row => row.Actor)) ||
            facts[0].Actor.Session.FiendwarAreaTravelStore is not { } store) return null;
        var rows = pending.Members.Select(row => row with {
            Expected = row.Actor.Session.Selected!, PendingId = pending.Id }).ToArray();
        if (rows.Any(row => !row.Actor.Session.MatchesFiendwarAreaTravel(row))) return null;
        AntonRaidBattleChange? result = null;
        _ = store.CommitFiendwarAreaTravel(rows, () => pending.IsCurrent &&
            rows.All(row => row.Actor.Session.MatchesFiendwarAreaTravel(row)), (commit, saved) =>
        {
            bool committed = false;
            result = battle.CompleteFiendwarDungeon(facts, pending, () => { commit(); committed = true; }, () =>
            {
                for (int index = 0; index < rows.Length; index++)
                {
                    var session = rows[index].Actor.Session;
                    session.Selected = saved[index];
                    session.formalDungeon = session.formalDungeon! with { OrdinaryReturnPosition = rows[index].Plan.Position };
                    session.npcTownVisit = null;
                    session.InvalidateImageCommunication(); session.InvalidateExpertJobStore();
                }
            });
            return committed;
        });
        return result;
    }

    // 全员位置COMMIT发生在死亡通知之前；只将本次真实清图的投影绑定到该提交后的角色，
    // 不放宽普通回执快照守卫，也不将另一Run或迟到死亡重新签发为当前结果。
    internal Dungeons.FormalDungeonDeathResult RefreshFiendwarClearDeath(Dungeons.FormalDungeonDeathResult death) => owner.Execute(() =>
    {
        if (death is not { ClearFact: { } fact, Receipt: { } receipt } ||
            receipt.Entry.RaidEntry?.Kind != RaidKind.Fiendwar ||
            receipt.Generation != owner.Generation || receipt.SelectionEpoch != SelectionEpoch ||
            formalDungeon is not { Run.ClearFact: { } currentFact } dungeon || currentFact != fact ||
            dungeon.Run.Snapshot.Identity != receipt.Snapshot.Identity || Selected is not { } selected ||
            raidCombat?.Battle.FiendwarRunPending(receipt.Snapshot.Identity.InstanceId) is not { Completed: true }) return death;
        return death with { Receipt = receipt with { Character = selected } };
    });
}
