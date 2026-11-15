using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    sealed record FiendwarTakeoverSource(AntonRaidBattle.FiendwarTakeover Transfer, FormalDungeon? Dungeon,
        PartyDungeonInstance? Party, HashSet<ushort> Excluded, Guid? OldKeyRun,
        RaidDungeonAdmission? Admission, DungeonRunIdentity? RetiredRun);
    sealed record FiendwarTakeoverInstallation(FiendwarTakeoverSource Source, SessionPhase Phase);
    FiendwarTakeoverSource? fiendwarTakeoverSource;
    internal Func<AntonRaidBattle.FiendwarTakeover, Task<bool>>? FiendwarTakeoverCancelArrived { get; set; }
    internal Func<AntonRaidBattle.FiendwarTakeover, bool>? FiendwarTakeoverFailureArrived { get; set; }
    internal bool IsRetiredFiendwarKeyRun(Guid run) => fiendwarTakeoverSource?.OldKeyRun == run;
    internal Guid? FiendwarTakeoverOldKeyRun(AntonRaidBattle.FiendwarTakeover transfer) => owner.Execute(() =>
        fiendwarTakeoverSource?.Transfer == transfer ? fiendwarTakeoverSource.OldKeyRun : null);
    internal bool CanPublishFiendwarTakeoverCancel(AntonRaidBattle.FiendwarTakeover transfer) => owner.Execute(() =>
        Ready && fiendwarTakeoverSource?.Transfer == transfer && transfer.Current &&
        transfer.Stage is AntonRaidBattle.FiendwarTakeoverStage.Retired or AntonRaidBattle.FiendwarTakeoverStage.Preparing);

    bool IsRetiredFiendwarTakeoverState(SessionPhase phase)
    {
        if (phase != Phase || phase is not (SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement) ||
            !Ready || Selected is not { } selected || fiendwarTakeoverSource is not { Dungeon: { } dungeon } source ||
            !ReferenceEquals(formalDungeon, dungeon) || dungeon.Run.Phase != SinglePlayerDungeonPhase.Returned ||
            source.RetiredRun is null || source.RetiredRun != dungeon.Run.Snapshot.Identity ||
            source.Transfer is not { Restart: false, Stage: AntonRaidBattle.FiendwarTakeoverStage.Retired or AntonRaidBattle.FiendwarTakeoverStage.Preparing } transfer ||
            dungeon.Run.Snapshot.Identity.InstanceId != transfer.SourceRun || dungeon.Run.Snapshot.Identity.CharacterId != selected.Id ||
            dungeon.Entry.RaidEntry is not { Kind: RaidKind.Fiendwar } entry || entry.FiendwarTarget != transfer.Source.Target ||
            CurrentDungeonSelection is not null ||
            raidCombat is not { } combat || !ReferenceEquals(combat.Battle, transfer.Pending.Battle) ||
            raidDungeonAdmission is not { Kind: RaidKind.Fiendwar } admission || !ReferenceEquals(admission, source.Admission) ||
            admission.Actor != combat.Actor || !ReferenceEquals(admission.Battle, combat.Battle) ||
            admission.InstanceId != transfer.Pending.Battle.Instance || entry.InstanceId != admission.InstanceId ||
            entry.Phase != admission.Phase || entry.Squad != admission.Squad) return false;
        var original = transfer.Pending.Members.SingleOrDefault(row => ReferenceEquals(row.Actor.Session, this));
        return original is not null && original.Actor == combat.Actor && original.Actor.IsCurrent &&
            original.Generation == owner.Generation && original.Epoch == SelectionEpoch &&
            original.Actor.Character == selected.Id && selected.Position == original.Expected.Position &&
            selected.Return == original.Expected.Return;
    }

    internal bool CanRetireFiendwarTakeover(AntonRaidBattle.FiendwarTakeover transfer, bool abort = false) => owner.Execute(() =>
        Ready && Selected is not null && transfer.Pending.Members.Any(row => row.Actor.IsCurrent && ReferenceEquals(row.Actor.Session, this)) &&
        (abort ? transfer.Stage != AntonRaidBattle.FiendwarTakeoverStage.Installed : transfer.Current && CurrentFiendwarPending() == transfer.Pending) &&
        (transfer.Restart ? formalDungeon is null && Phase == SessionPhase.MapSelect && CurrentDungeonSelection?.Raid?.FiendwarTarget == transfer.Source.Target :
            formalDungeon is { } dungeon && dungeon.Run.Snapshot.Identity.InstanceId == transfer.SourceRun &&
            Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement &&
            !dungeon.Ground.HasPendingOperation && !dungeon.Run.HasPendingDeath && !dungeon.Run.HasPendingSettlement &&
            !dungeon.HasPendingFatigue && !HasPendingFormalCard && !HasPendingQuestScene && pendingQuestCompletion is null &&
            dungeon.Run.Snapshot.Identity.Epoch < long.MaxValue) && !HasPendingTownQuestCommit && pendingRental is null);

    internal ushort[] CaptureFiendwarPreviousKeys(AntonRaidBattle.FiendwarTakeover transfer) => owner.Execute(() =>
    {
        if (!CanRetireFiendwarTakeover(transfer)) return [];
        var old = formalDungeon ?? preparedPartyDungeon?.Dungeon;
        return (old?.Run.FiendwarPreviousKeys() ?? []).Concat(old?.Ground.OccupiedKeysSnapshot() ?? [])
            .Concat(fiendwarKeyEntry?.Keys.ReservedSnapshot() ?? []).Append(Selected!.Id).Distinct().ToArray();
    });

    internal void RetireFiendwarTakeover(AntonRaidBattle.FiendwarTakeover transfer, HashSet<ushort> excluded, bool abort = false) => owner.Execute(() =>
    {
        if (fiendwarTakeoverSource?.Transfer == transfer) return true;
        if (!CanRetireFiendwarTakeover(transfer, abort)) throw new InvalidOperationException("接管退休资格已变化");
        var source = new FiendwarTakeoverSource(transfer, formalDungeon, PartyDungeon, excluded,
            formalDungeon?.Run.Snapshot.Identity.InstanceId ?? fiendwarKeyEntry?.Instance.Id, raidDungeonAdmission, null);
        if (formalDungeon is { } dungeon)
        {
            var retired = dungeon.Run.Return(dungeon.Run.Snapshot.Identity, transfer.Id);
            if (retired.Outcome != DungeonRunOutcome.Accepted)
                throw new InvalidOperationException("全员预检后的接管退休不能拒绝");
            if (!dungeon.Ground.ExpireRun()) throw new InvalidOperationException("接管原Run成功退休后Ground必须同步退休");
            // 成功退休签发原源收尾责任；新准入取消或超时不能撤销它，只由新Run安装或Fail消费。
            source = source with { RetiredRun = retired.Snapshot.Identity };
        }
        fiendwarTakeoverSource = source;
        fiendwarKeyEntry?.Cancel();
        fiendwarKeyEntry = null; fiendwarKeySelections = null;
        partyPreparation = null; preparedPartyDungeon = null;
        return true;
    });

    bool CanPrepareFiendwarTakeover(AntonRaidBattle.FiendwarTakeover transfer) =>
        Ready && Selected is not null && transfer.Current &&
        transfer.Stage is AntonRaidBattle.FiendwarTakeoverStage.Retired or AntonRaidBattle.FiendwarTakeoverStage.Preparing &&
        fiendwarTakeoverSource is { } source && source.Transfer == transfer && ReferenceEquals(formalDungeon, source.Dungeon) &&
        (source.Dungeon is null || source.Dungeon.Run.Phase == SinglePlayerDungeonPhase.Returned) &&
        CurrentFiendwarPending() == transfer.Pending && raidDungeonAdmission is { Current: true, Kind: RaidKind.Fiendwar };

    internal PartyDungeonPreparation? PrepareFiendwarTakeover(AntonRaidBattle.FiendwarTakeover transfer,
        DungeonRoomCatalog rooms, Guid instance, PartyDungeonPreparation? shared)
    {
        var capture = owner.Execute(() => (Character: CanPrepareFiendwarTakeover(transfer) ? Selected : null,
            Epoch: SelectionEpoch, Admission: raidDungeonAdmission, Source: fiendwarTakeoverSource));
        if (capture.Character is not { } character || capture.Admission is not { } admission || capture.Source is not { } source ||
            admission.Catalog.Find(transfer.Target.Dungeon) is not { } definition) return null;
        var identity = new RaidDungeonIdentity(admission.InstanceId, admission.Phase, admission.Squad, RaidKind.Fiendwar)
            { FiendwarTarget = transfer.Target };
        if (!DungeonEntryPlan.TryCreate(definition, character, checked((uint)transfer.Target.Dungeon), 0, 2,
            out var entry, out _, resolveMaze: maze => admission.Catalog.ResolveMaze(definition, maze, null),
            partyRoute: shared?.Session.PreparedParty(shared).Dungeon.Entry, raid: identity, raidMaze: transfer.Target.MazeOrdinal)) return null;
        entry = entry! with { RaidEntry = identity,
            CoinLimit = definition.CoinLimit,
            FiendwarScale = shared?.Session.PreparedParty(shared).Dungeon.Entry.FiendwarScale ??
                new FiendwarCombatScale(transfer.Pending.Members.Select(row => row.Actor.Character), original: false, grade: transfer.Target.Grade),
            DisableMonsterAndClearExperience = true, DisableClearReward = true, DisableFatigueConsumption = true, DisableGiveupPenalty = true };
        var prepared = PrepareFormalDungeonResources(character, capture.Epoch, entry, rooms, null, null, null, null,
            shared: shared, partyFirstKey: CharacterDungeonState.FirstObjectKey, partyInstance: instance, fiendwarExcluded: source.Excluded);
        return owner.Execute(() =>
        {
            if (prepared is null || !CanPrepareFiendwarTakeover(transfer) || !ReferenceEquals(Selected, character) || SelectionEpoch != capture.Epoch) return null;
            preparedPartyDungeon = prepared with { FiendwarTakeover = transfer };
            return partyPreparation = new(this, character);
        });
    }

    bool CanReserveFiendwarTakeover(PreparedFormalDungeon plan) => plan.FiendwarTakeover is { } transfer && CanPrepareFiendwarTakeover(transfer);

    // 原全员owner/命令门禁内、SQL前冻结；COMMIT后不重新按deadline或新target拒绝半队。
    internal bool FreezeFiendwarTakeoverInstallation(PartyDungeonPreparation token, Guid instance) => owner.Execute(() =>
    {
        var plan = PreparedParty(token);
        if (plan.FiendwarTakeover is not { } transfer || !CanPrepareFiendwarTakeover(transfer) ||
            fiendwarTakeoverSource is not { } source || source.Transfer != transfer || source.Party != PartyDungeon ||
            !ReferenceEquals(source.Admission, raidDungeonAdmission) || !ReferenceEquals(plan.Character, Selected) ||
            plan.SelectionEpoch != SelectionEpoch ||
            !transfer.Pending.Members.Any(row => ReferenceEquals(row.Actor.Session, this) && row.Actor.IsCurrent &&
                row.Generation == owner.Generation && row.Epoch == SelectionEpoch && row.Actor.Character == plan.Character.Id &&
                row.Expected.Position == plan.Character.Position && row.Expected.Return == plan.Character.Return) ||
            plan.Dungeon.Run.Snapshot.Identity.InstanceId != instance || instance == transfer.SourceRun ||
            plan.Dungeon.Run.Snapshot.Identity.CharacterId != plan.Character.Id ||
            plan.Dungeon.Entry.RaidEntry?.FiendwarTarget != transfer.Target ||
            plan.Dungeon.Run.Phase != SinglePlayerDungeonPhase.Loading || plan.Dungeon.Run.LastLoadingFact is not null ||
            plan.Dungeon.Run.HasPendingDeath || plan.Dungeon.Run.HasPendingSettlement || plan.Dungeon.Ground.HasPendingOperation ||
            (transfer.Restart ? Phase != SessionPhase.MapSelect || source.Dungeon is not null : !IsRetiredFiendwarTakeoverState(Phase)) ||
            !(Phase == SessionPhase.Loading && source.Dungeon is not null || UserStatePolicy.CanTransition(Phase, SessionPhase.Loading))) return false;
        preparedPartyDungeon = plan with { FiendwarInstallation = new(source, Phase) };
        return true;
    });

    internal Town.TownTravelReceipt? FailFiendwarTakeover(AntonRaidBattle.FiendwarTakeover transfer) => owner.Execute(() =>
    {
        if (fiendwarTakeoverSource is not { } source || source.Transfer != transfer || !Ready ||
            !ReferenceEquals(formalDungeon, source.Dungeon) || Selected is not { } selected ||
            source.Dungeon is { Run.Phase: not SinglePlayerDungeonPhase.Returned }) return null;
        var origin = transfer.Pending.Members.Single(row => ReferenceEquals(row.Actor.Session, this));
        // 准备从未保存target；只在仍是原source的当前持久快照上完成内存退场，不再Return或写一遍SQL。
        if (selected.Position != origin.Expected.Position || selected.Return != origin.Expected.Return) return null;
        fiendwarKeyEntry?.Cancel(); fiendwarKeyEntry = null; fiendwarKeySelections = null;
        partyPreparation = null; preparedPartyDungeon = null;
        formalDungeon = null; PartyDungeon = null; partyDungeonRun = null;
        CrossConsumableCooldownBoundary(ConsumableMaintenance.Town);
        var restored = source.Dungeon is { } previous ? RestoreAfterFreeConsumables(previous) : (Cooldowns: ImmutableArray<ConsumableStateUpdate>.Empty, Effects: ImmutableArray<ConsumableStateUpdate>.Empty);
        CurrentDungeonSelection = null; raidDungeonAdmission = null; fiendwarTakeoverSource = null;
        SetState(SessionPhase.Town);
        return new Town.TownTravelReceipt(selected, owner.Generation, SelectionEpoch) {
            ConsumableCooldowns = restored.Cooldowns, ConsumableEffects = restored.Effects };
    });

    internal bool AbortFiendwarTakeover(AntonRaidBattle.FiendwarTakeover transfer) => owner.Execute(() =>
    {
        if (fiendwarTakeoverSource?.Transfer == transfer) return true;
        if (!CanRetireFiendwarTakeover(transfer, abort: true)) return false;
        RetireFiendwarTakeover(transfer, [], abort: true);
        return true;
    });

    // 原规划只抽取一次；统一重映射所有引用，不重抽怪物、精英、掉落或资源迷宫。
    static uint RemapFiendwarTakeoverPlans(List<DungeonMonsterPlan> plans, List<DungeonGroundReservation> grounds,
        ImmutableDictionary<ushort, DungeonDropGenerationPlan>.Builder drops,
        ImmutableDictionary<ushort, DungeonDropGenerationPlan>.Builder hellDrops, IReadOnlySet<ushort> excluded)
    {
        var oldKeys = plans.SelectMany(plan => plan.Monsters.Select(row => row.ObjectKey)
            .Concat(plan.SpecialObjects.Select(row => row.ObjectKey)).Concat(plan.HellWaves.Select(row => row.ObjectKey)))
            .Concat(grounds.Select(row => checked((ushort)row.GroundKey))).Distinct().Order().ToArray();
        var mapping = new Dictionary<ushort, ushort>(oldKeys.Length);
        uint next = CharacterDungeonState.FirstObjectKey;
        foreach (ushort old in oldKeys)
        {
            while (next < ushort.MaxValue && excluded.Contains((ushort)next)) next++;
            if (next >= ushort.MaxValue) throw new DungeonObjectKeyOverflowException("接管新实例对象键空洞容量不足");
            mapping.Add(old, checked((ushort)next++));
        }
        for (int index = 0; index < plans.Count; index++)
        {
            var plan = plans[index];
            plans[index] = plan with {
                Monsters = plan.Monsters.Select(row => row with { ObjectKey = mapping[row.ObjectKey],
                    HellWave = row.HellWave is { } wave ? wave with { ObjectKey = mapping[wave.ObjectKey] } : null }).ToArray(),
                SpecialObjects = plan.SpecialObjects.Select(row => row with { ObjectKey = mapping[row.ObjectKey] }).ToArray(),
                HellWaves = plan.HellWaves.Select(row => row with { ObjectKey = mapping[row.ObjectKey] }).ToArray(),
                HellBattleLevelOverrides = plan.HellBattleLevelOverrides.ToImmutableDictionary(row => mapping[row.Key], row => row.Value) };
        }
        for (int index = 0; index < grounds.Count; index++)
            grounds[index] = grounds[index] with { MonsterKey = mapping[grounds[index].MonsterKey], GroundKey = mapping[checked((ushort)grounds[index].GroundKey)] };
        Remap(drops); Remap(hellDrops);
        return next;
        void Remap(ImmutableDictionary<ushort, DungeonDropGenerationPlan>.Builder values)
        {
            var frozen = values.ToArray(); values.Clear();
            foreach (var row in frozen) values.Add(mapping[row.Key], row.Value);
        }
    }
}
