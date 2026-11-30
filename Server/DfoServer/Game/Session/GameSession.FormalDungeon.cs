using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.GameWorld.Quests;
using DfoServer.Game.Quests;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Inventory.Models;
using System.Security.Cryptography;
using System.Collections.Immutable;
using DfoServer.Game.Settings;
using DfoServer.Game.Caching;
using DfoServer.Game.Skills;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    sealed record FormalDungeon(DungeonEntryPlan Entry, DungeonFixedRoute Route,
        SinglePlayerDungeonRun Run, NativeDungeonCombatAuthority Authority, uint MapSeed,
        DungeonGroundState Ground, IReadOnlyDictionary<int, DungeonExplicitDropPool> Pools, Func<int, int> Draw,
        Func<DungeonEntryPlan, Func<DungeonPlannedMonster, DungeonDropGenerationPlan>>? PrepareDrops,
        ImmutableDictionary<ushort, DungeonDropGenerationPlan> DropPlans)
    {
        public uint NextObjectKey { get; set; }
        public GuildTrainingSnapshot? GuildTraining { get; init; }
        public DungeonPracticeTransition? Practice { get; init; }
        public ImmutableArray<ushort> PartyActors { get; init; } = [];
        public ImmutableArray<DfoServer.Game.Guild.GuildDungeonMembership> GuildMemberships { get; init; } = [];
        public byte PartySlot { get; init; }
        public bool HasPendingFatigue { get; set; }
        public DungeonInventoryDiscardPreparation? PendingInventoryDiscard { get; set; }
        public bool CharacterDead { get; set; }
        public NpcFavorAppearance? FavorNpc { get; set; }
        public GriefTowerItemUse? GriefItems { get; init; }
        public DungeonPotionUse? PotionUses { get; init; }
        public GriefTowerAdmission? GriefAdmission { get; init; }
        public BossRushRunState? BossRush { get; init; }
        public ImmutableArray<ConsumableState> FreeConsumableEffects { get; set; } = [];
        public Dictionary<int, RecoveryConsumableDefinition> FreeEffectDefinitions { get; } = new();
        public HashSet<int> FreeTouchedNormalCooldowns { get; } = new();
        public HashSet<int> FreeTouchedNormalEffects { get; } = new();
        public BossSelectionBuff? BossSelectionBuff { get; init; }
        public ImmutableArray<VariousBuffState> VariousBuffEntryEffects { get; init; } = [];
        public DungeonSkillSwitchInput? SkillSwitchInput { get; init; }
        public DungeonSkillSwitchInput? StandbySkillSwitchInput { get; init; }
        public ImmutableArray<int> PendingVariousEffectApplications { get; set; } = [];
        public long DeathSerial { get; set; }
        public long? AltarRevivalDue { get; set; }
        public long? RevisedBeastDeathDue { get; set; }
        public RevisedBeastStageRewardPlan? RevisedBeastStageReward { get; set; }
        public RevisedBeastStageReceipt? RevisedBeastStageReceipt { get; set; }
        public RevisedBeastRewardPlan? RevisedBeastReward { get; set; }
        public RevisedBeastSettlementReceipt? RevisedBeastSettlement { get; set; }
        public uint? RevisedBeastElapsedSeconds { get; set; }
        public int ReviveCount { get; set; }
        public int ReviveCoinsSpent { get; set; }
        public Location? OrdinaryReturnPosition { get; init; }
        public long StartedTimestamp { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
        public long ClearClockStartedTimestamp { get; init; }
        public long AltarStartedTimestamp { get; init; }
        public uint KillExperienceTotal { get; set; }
        public uint KillGrowthContractExperience { get; set; }
        public uint KillEquipmentExperience { get; set; }
        public uint KillFatigueBurningExperience { get; set; }
        public uint KillGuildExperience { get; set; }
        public uint KillFatigueBuffExperience { get; set; }
        public uint KillPartyExperience { get; set; }
        public uint KillRandomChampionExperience { get; set; }
        // 结果页“领主”行只读评分quartet的147槽；按本实例实际到账的领主基础经验累计（不含加成）。
        public uint KillBossExperience { get; set; }
        // 结果页对象明细：每只已确认击杀一条（对象键、基础经验），保留Named等逐对象展示。
        public List<DungeonObjectExperience> KillObjectExperience { get; } = [];
        public uint ClearTimeMilliseconds { get; set; }
        public bool SettlementEnabled { get; set; }
        public bool ClearAnnouncementClaimed { get; set; }
        public FormalSettlement? Settlement { get; set; }
        public TagEvildomEntrySelection? TagEvildomEntry { get; init; }
        public ImperialArenaEntrySelection? ImperialArenaEntry { get; init; }
        public ImperialArenaDeathPreparation? PendingImperialArenaDeath { get; set; }
        public DfoServer.Game.ImperialArena.ImperialArenaDeathPlan? PendingImperialArenaReward { get; set; }
        public (byte Ordinal, DfoServer.Game.TagEvildom.TagEvildomLifeResult Result)? PendingImperialArenaDefeat { get; set; }
        public EvildomWarAdmission? EvildomWarEntry { get; init; }
        public EvildomWarChallengeAdmission? EvildomWarChallengeEntry { get; init; }
        public long? TagEvildomStartedTimestamp { get; set; }
        public TagEvildomClearPreparation? PendingTagEvildomClear { get; set; }
        public DfoServer.Game.TagEvildom.TagEvildomRewardSelection? TagEvildomRewardSelection { get; set; }
        public DfoServer.Game.TagEvildom.TagEvildomClearPlan? PendingTagEvildomReward { get; set; }
        public TagEvildomClearReceipt? CommittedTagEvildomClear { get; set; }
        public Strongway2019RewardPreparation? PendingStrongway2019Reward { get; set; }
        public DfoServer.Game.Strongway2019.Strongway2019Admission? Strongway2019Admission { get; init; }
        public DfoServer.Game.Strongway2019.Strongway2019RewardPlan? Strongway2019RewardPlan { get; set; }
        public Strongway2019RewardReceipt? CommittedStrongway2019Reward { get; set; }
        public bool TagEvildomResultPublished { get; set; }
        public OperationHopeRewardPlan? PendingHopeReward { get; set; }
        public bool HopeRewardConfirmed { get; set; }
        public EpicPieceShopState? EpicPieceShop { get; set; }
        public PendingEpicPieceShop? PendingEpicPieceShop { get; set; }
        public DungeonRunIdentity? EpicPieceShopPresentation { get; set; }
        public SecretShopState? SecretShop { get; set; }
        public bool SecretShopQuoted { get; set; }
        public bool SecretShopOpen { get; set; }
        public PendingSecretShopPurchase? PendingSecretShopPurchase { get; set; }
        public DungeonRunIdentity? SecretShopPresentation { get; set; }
        public Dictionary<(DungeonMap Map, int Template, int Ordinal), PendingQuestScene> QuestSceneEvents { get; } = [];
        public QuestDropResources? QuestDrops { get; init; }
        public QuestDropPlan? PendingQuestDrop { get; set; }
        public ItemCatalog? RewardItems { get; init; }
        public PendingSpecialDungeonClearReward? PendingSpecialClearReward { get; set; }
        public (PreparedDungeonDeath Death, DungeonExperienceReward Reward, DateTimeOffset At,
            EquipmentRarityBonus RarityBonus, int EpicPieceBonus)? PendingDeathReward { get; set; }
        public DfoServer.Game.Tutorials.TutorialCheckpointPlan? PendingTutorialClear { get; set; }
        public ushort? TutorialClearTarget { get; set; }
        public AssaultModeSelection? Assault { get; init; }
        public AssaultModeRewardServices? AssaultRewards { get; init; }
        public CrackDimensionRewardServices? CrackRewards { get; init; }
        // 实验性：深渊派对入场票；入场提交（InstallFormalDungeon）时按当前背包重算并扣除。
        public HellPartyTicket? HellTicket { get; init; }
        public HellPartyTicket? LegendTicket { get; init; }
        public EpicPieceCatalog? HellPieces { get; init; }
        public ImmutableArray<CosmoPassCost> CosmoPasses { get; init; } = [];
        public int CosmoInvitationCount { get; init; }
        public int CosmoStoneCount { get; init; }
        // #510/#511 普通入场票（[required item]「物品 1 1」）的规划目录；入场提交时按最新背包重算。
        public EpicPieceCatalog? EntryPieces { get; init; }
        // 入场代价：DungeonIncountInfo 角色/账号次数与频道专属城镇 [required item] 消耗，入场提交时同一事务扣除。
        public DungeonEntryCost? ChannelCost { get; init; }
        public DungeonSpecialEntry? SpecialEntry { get; init; }
        public DazzlementTowerAdmission? Dazzlement { get; init; }
        public DazzlementTowerCatalog? DazzlementCatalog { get; init; }
        public AltarSettlementState? AltarSettlement { get; set; }
        public DespairSettlementState? DespairSettlement { get; set; }
        // 实验性：波次怪"带奖励"的掉落计划；死亡时若它是本波次最后一只存活者则用它替换 DropPlans 里的普通计划。
        public ImmutableDictionary<ushort, DungeonDropGenerationPlan> HellRewardPlans { get; init; } = ImmutableDictionary<ushort, DungeonDropGenerationPlan>.Empty;
    }
    static readonly GameCacheSlot<FormalDungeon> dungeonCacheSlot = new();
    FormalDungeon? formalDungeon
    {
        get => gameCache.Get(dungeonCacheSlot);
        set
        {
            var previous = gameCache.Get(dungeonCacheSlot);
            if (previous is not null && (value is null || previous.Run.Snapshot.Identity.InstanceId != value.Run.Snapshot.Identity.InstanceId))
                DungeonTransientReceipts.Forget(owner, previous.Run.Snapshot.Identity);
            if (value is null) gameCache.Remove(dungeonCacheSlot);
            else gameCache.Set(dungeonCacheSlot, value);
        }
    }
    internal int CachedGameContexts => gameCache.Count;
    internal int? FormalEnteredDungeonId => formalDungeon is null ? null : checked((int)formalDungeon.Entry.DungeonId);
    bool PreservesDungeonConsumables => Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement &&
        formalDungeon?.Entry.HasFreeCombatConsumption == true;
    sealed record PreparedFormalDungeon(Character Character, long SelectionEpoch, FormalDungeon Dungeon, uint NextKey)
    {
        public FormalDungeonReceipt? AntonHatcherySource { get; init; }
        internal DfoServer.Game.Raids.AntonRaidBattle.FiendwarTakeover? FiendwarTakeover { get; init; }
        internal FiendwarTakeoverInstallation? FiendwarInstallation { get; init; }
        public DungeonPracticeAdmission? Practice { get; init; }
        public InventoryItem? QuickSlotEnergySource { get; init; }
        public InventoryEventPrecondition? RequiredEvent { get; init; }
        public DungeonSelectionContext? ClassExperienceSelection { get; init; }
        // 本次入场计入的冒险团每周地下城列；练习、训练、职业体验与比赛为 null。
        public WeeklyDungeonEntry? Weekly { get; init; }
    }
    InventoryItem? CaptureQuickSlotEnergy(Character character, ItemCatalog? resourceItems = null) =>
        QuickSlotEquipmentEnergy.Capture(character, resourceItems ?? items,
            (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds());
    public DungeonRunSnapshot? DungeonSnapshot => owner.Execute(() => formalDungeon?.Run.Snapshot);

    public FormalDungeonReceipt? EnterFormalDungeon(uint dungeonId, uint questId, byte difficulty,
        DungeonCatalog catalog, DungeonRoomCatalog rooms, DungeonMonsterDropCatalog? drops = null, ItemCatalog? items = null,
        Func<int, int>? draw = null, EpicPieceCatalog? pieces = null, Character? requiredCharacter = null,
        FormalDungeonReceipt? retry = null,
        Func<DungeonEntryPlan, Func<DungeonPlannedMonster, DungeonDropGenerationPlan>>? prepareDrops = null,
        TutorialCatalog? tutorials = null, TutorialScenes? tutorialScenes = null, bool classExperience = false,
        bool hellParty = false, bool hellLegend = false, bool sealDoor = false, bool practice = false,
        CrackDimensionRewardServices? crackRewards = null, bool allowDimensionHidden = true,
        AssaultModeSelection? assaultRetry = null, AssaultModeRewardServices? assaultRetryRewards = null, bool revisedBeast = false,
        OperationHopeAdmission? hopeRetry = null)
    {
        LastFormalDungeonRejection = null;
        var prepared = PrepareFormalDungeon(dungeonId,questId,difficulty,catalog,rooms,drops,items,draw,pieces,requiredCharacter,retry,
            prepareDrops,tutorials,tutorialScenes,classExperience,hellParty,hellLegend,sealDoor,practice,crackRewards, allowDimensionHidden: allowDimensionHidden,
            assaultRetry: assaultRetry, assaultRetryRewards: assaultRetryRewards, revisedBeast: revisedBeast, hopeRetry: hopeRetry);
        if (prepared is null) { LastFormalDungeonRejection ??= "prepare-returned-null"; return null; }
        var installed = owner.Execute(() => CanEnterFormalDungeon(retry) ? InstallFormalDungeon(prepared) : null);
        if (installed is null) LastFormalDungeonRejection ??= "state-changed-before-install";
        return installed;
    }

    /// <summary>最近一次入场规划的拒绝原因；明确的疲劳或材料不足也用于选择客户端提示。</summary>
    public string? LastFormalDungeonRejection { get => Volatile.Read(ref lastFormalDungeonRejection); private set => Volatile.Write(ref lastFormalDungeonRejection, value); }
    string? lastFormalDungeonRejection;
    PreparedFormalDungeon? RejectFormal(string reason) { LastFormalDungeonRejection = reason; return null; }

    PreparedFormalDungeon? PrepareFormalDungeon(uint dungeonId, uint questId, byte difficulty,
        DungeonCatalog catalog, DungeonRoomCatalog rooms, DungeonMonsterDropCatalog? drops, ItemCatalog? items,
        Func<int, int>? draw, EpicPieceCatalog? pieces, Character? requiredCharacter, FormalDungeonReceipt? retry,
        Func<DungeonEntryPlan, Func<DungeonPlannedMonster, DungeonDropGenerationPlan>>? prepareDrops = null,
        TutorialCatalog? tutorials = null, TutorialScenes? tutorialScenes = null, bool classExperience = false, bool hellParty = false,
        bool hellLegend = false, bool sealDoor = false, bool practice = false,
        CrackDimensionRewardServices? crackRewards = null, PartyDungeonPreparation? shared = null,
        uint? partyFirstKey = null, Guid? partyInstance = null, bool partyAdmission = false, bool allowDimensionHidden = true,
        byte partyMemberCount = 1, HelperRotationCapture? helperRotation = null,
        DfoServer.Game.Strongway2019.Strongway2019Admission? strongwayAdmission = null,
        AssaultModeSelection? assaultRetry = null, AssaultModeRewardServices? assaultRetryRewards = null, bool revisedBeast = false,
        OperationHopeAdmission? hopeRetry = null)
    {
        if (revisedBeast && (!RevisedBeastSelection.IsQuestContext(questId) || hellParty || hellLegend || sealDoor || practice ||
            classExperience || retry is not null)) return RejectFormal("revised-beast-mode-conflict");
        if (hellParty) questId = 0;
        InventoryEventPrecondition? requiredEvent = null;
        if (dungeonId is 400000097 or 400000098)
        {
            var activity = serverEvents?.Read(Game.Events.ServerEventService.EpicRoadId);
            if (activity?.Active != true) return RejectFormal("epic-road-event-closed");
            requiredEvent = new(activity.Schedule, timeProvider ?? TimeProvider.System);
        }
        if (monsterMockBattle?.ContainsDungeon(dungeonId) == true)
            return RejectFormal("monster-mock-battle-admission-required");
        // 普通超时空之战与漩涡团队分别走普通入口和原Battle授权，不能从通用16请求串入。
        if (dungeonId == 400000016 && ChannelEntry?.Type is not (null or ChannelAreaLanding.OrdinaryType))
            return RejectFormal("normal-fiendwar-ordinary-channel-required");
        if (ChannelEntry?.Type is 23 or 32 or 45 or 50 && !HasRaidDungeonAdmission)
            return RejectFormal("raid-dungeon-admission-required");
        if (HasRaidDungeonAdmission || dungeonId <= int.MaxValue && raidDungeonAdmission?.Catalog.Find((int)dungeonId) is not null)
            return PrepareRaidDungeon(dungeonId, questId, difficulty, catalog, rooms, draw, requiredCharacter,
                retry is not null || classExperience || hellParty || hellLegend || sealDoor || practice,
                shared, partyFirstKey, partyInstance, partyAdmission);
        var (expected, epoch, selection) = owner.Execute(() => (Ready && (retry is not null || pendingDungeonContinuation is null) &&
            (helperRotation is null ? CanEnterFormalDungeon(retry, partyAdmission) : CanRotateHelperHell(helperRotation)) &&
            (requiredCharacter is null || ReferenceEquals(requiredCharacter,Selected)) ? Selected : null, SelectionEpoch, CurrentDungeonSelection));
        if (expected is null || expected.DungeonState is null ||
            !partyAdmission && HasMultiplePartyMembers?.Invoke() == true)
            return RejectFormal("session-not-ready-or-no-dungeon-state");
        if (revisedBeast && !RevisedBeastAdmission.Check(ChannelEntry, expected, checked((int)dungeonId), difficulty, IncountNow()).Accepted)
            return RejectFormal("revised-beast-qualification-or-rotation");
        if (dungeonId is >= 5335 and <= 5339 && !revisedBeast) return RejectFormal("revised-beast-admission-required");
        DfoServer.Game.Strongway2019.Strongway2019Admission? strongway = null;
        if (DfoServer.Game.Strongway2019.Strongway2019EntryPolicy.Contains(dungeonId))
        {
            if (questId != 0 || practice || classExperience || hellParty || hellLegend || sealDoor ||
                !catalog.Get(checked((int)dungeonId)).TryGetDesignatedDifficulty(out byte strongwayDifficulty) ||
                difficulty != strongwayDifficulty)
                return RejectFormal("strongway2019-mode-conflict");
            string? strongwayRejection = null;
            strongway = strongwayAdmission ?? PrepareStrongway2019Admission(dungeonId, out strongwayRejection);
            if (strongway is null) return RejectFormal(strongwayRejection ?? "strongway2019-admission-required");
            if (!ReferenceEquals(strongway.Character, expected) || strongway.DungeonId != dungeonId ||
                !IsCurrentStrongway2019Admission(strongway) ||
                strongway.Mode == DfoServer.Game.Strongway2019.Strongway2019Mode.Matching &&
                    (strongwayAdmission is null || !partyAdmission || !CanPrepareStrongway2019Matching(strongway)))
                return RejectFormal("strongway2019-admission-required");
        }
        else if (strongwayAdmission is not null) return RejectFormal("strongway2019-wrong-dungeon");
        if (dungeonId <= int.MaxValue &&
            catalog.DungeonPath((int)dungeonId)?.StartsWith("dungeon/fiendwar_kr/", StringComparison.Ordinal) == true &&
            catalog.Get((int)dungeonId).IsRaid)
            return RejectFormal("fiendwar-raid-admission-required");
        // 普通卢克/安徒恩也带IsRaid分类，只有团队声明要求Battle准入，不能误封普通讨伐。
        if (dungeonId <= int.MaxValue && catalog.DungeonPath((int)dungeonId) is not null &&
            catalog.Get((int)dungeonId).RawSections.Any(row => row.Tag == "raid dungeon"))
            return RejectFormal("raid-dungeon-admission-required");
        DazzlementTowerAdmission? dazzlement = null;
        DazzlementDungeonEntry? dazzlementRoute = null;
        if (dungeonId <= int.MaxValue && catalog.DungeonPath((int)dungeonId)?.StartsWith("dungeon/towers/towerofdazzlement", StringComparison.Ordinal) == true &&
            catalog.Get((int)dungeonId).IsDazzlementTower)
        {
            if (dungeonId != catalog.DazzlementTower.BaseLayerDungeonId)
                return RejectFormal("dazzlement-floor-dungeon-mismatch");
            if (questId != 0 || difficulty != 0 || practice || classExperience || hellParty || hellLegend || sealDoor || partyAdmission)
                return RejectFormal("dazzlement-mode-conflict");
            dazzlement = DazzlementTowerAdmission.At(IncountNow());
            var (dazzlementState, dazzlementProgress) = repository.LoadDazzlementTowerSnapshot(owner, expected.Id);
            if (dazzlementState.Rejection(expected.Id, dazzlement) is { } reason)
                return RejectFormal(reason);
            if (dazzlementProgress.EntryRejection(dazzlement, catalog.DazzlementTower) is { } progressReason)
                return RejectFormal(progressReason);
            dazzlementRoute = catalog.DazzlementTower.SelectDungeon(draw ?? RandomNumberGenerator.GetInt32);
        }
        var tagEntry = dungeonId is 9608 or 400000095 ? CurrentTagEvildomSelection(expected, epoch, dungeonId) : null;
        var imperialEntry = dungeonId is 320 or 336 ? CurrentImperialArenaSelection(expected, epoch, dungeonId) : null;
        if (dungeonId is 320 or 336 && (imperialEntry is null || questId != 0 || difficulty != 0 || retry is not null ||
            practice || classExperience || hellParty || hellLegend || sealDoor || partyAdmission)) return RejectFormal("imperial-arena-selection-required");
        bool evildomDungeon = dungeonId <= int.MaxValue &&
            catalog.DungeonPath((int)dungeonId)?.StartsWith("dungeon/kcontents2/theevildomwar/", StringComparison.Ordinal) == true &&
            catalog.Get((int)dungeonId).RawSections.Any(row => row.Tag == "evildom war dungeon");
        var war = evildomDungeon ? owner.Execute(() => CurrentEvildomWar(expected)) : null;
        if (evildomDungeon && (war is null || !partyAdmission || questId != 0 || hellParty || hellLegend || practice || classExperience ||
            retry is not null || selection is null || selection.SelectionEpoch != epoch || selection.CharacterId != expected.Id ||
            selection.OriginPosition != expected.Position || war.SelectionDungeon != dungeonId || !war.Dungeons.Any(row => row.Id == dungeonId && row.State == 0) ||
            !war.Catalog.Dungeons.Any(row => row.Mode == war.Mode && row.Id == dungeonId && row.Difficulty == difficulty)))
            return RejectFormal("evildom-war-start-and-selection-required");
        if (war is { Charged: false } && owner.Execute(() => EvildomWarCostRejection(expected, war.Catalog)) is { } warCostReason)
            return RejectFormal("evildom-war-" + warCostReason);
        EvildomWarChallengeAdmission? challenge = null;
        if (dungeonId <= int.MaxValue && catalog.DungeonPath((int)dungeonId) is not null &&
            catalog.Get((int)dungeonId) is { RequiresEvildomWarChallengeContract: true } challengeDefinition)
        {
            challenge = owner.Execute(() => PrepareEvildomWarChallengeAdmission(challengeDefinition, expected, epoch, selection,
                difficulty, partyMemberCount, partyAdmission,
                questId != 0 || retry is not null || hellParty || hellLegend || sealDoor || practice || classExperience));
            if (challenge is null) return null;
        }
        if (dungeonId is 9608 or 400000095 && (tagEntry is null || questId != 0 || difficulty != 0 || retry is not null ||
            practice || classExperience || hellParty || hellLegend || sealDoor || partyAdmission)) return RejectFormal("tag-evildom-selection-required");
        // 结算页再次挑战由 RetryFormalDungeon/组队入场按原准入重新抽签并随 retry 传入；1598 的 hopeSelection 只对普通入场生效。
        var hope = dungeonId == 8523 ? (hopeRetry ?? CurrentHopeAdmission(expected,epoch)) : null;
        if (dungeonId == 8523 && (hope is null || questId != 0 || difficulty != hope.Catalog.Difficulty ||
            (retry is not null) != (hopeRetry is not null) || hopeRetry is { SourceRevision: { } retryRevision } && retryRevision != expected.Revision ||
            classExperience || hellParty || hellLegend || sealDoor || practice)) return RejectFormal("operation-hope-admission-required");
        GriefTowerAdmission? grief = null;
        uint selectionDungeon = dungeonId;
        if (dazzlementRoute is { } drawnDazzlement)
            dungeonId = checked((uint)drawnDazzlement.DungeonId);
        if (war is not null) dungeonId = war.Battle.View.ActualDungeon(dungeonId);
        if (dungeonId == DisasterDungeonPolicy.EntranceId)
        {
            var entrance = catalog.Get(DisasterDungeonPolicy.EntranceId);
            if (questId != 0 || retry is not null || classExperience || hellParty || hellLegend || sealDoor || practice ||
                !entrance.TryGetDesignatedDifficulty(out byte designated) || difficulty != designated)
                return RejectFormal("disaster-entrance-mode-conflict");
            try
            {
                // 选图资格仍认5340；队员复用队长已规划的实图，不各自随机。
                int? sharedDungeon = shared is null ? null : checked((int)shared.Session.PreparedParty(shared).Dungeon.Entry.DungeonId);
                dungeonId = checked((uint)DisasterDungeonPolicy.SelectPlayable(entrance, draw ?? Random.Shared.Next, sharedDungeon));
                if (!DisasterDungeonPolicy.IsPlayable(catalog.Get(checked((int)dungeonId))))
                    return RejectFormal("disaster-route-resource-mismatch");
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or FileNotFoundException)
            { return RejectFormal("disaster-route-resource-unavailable"); }
        }
        if (dungeonId <= int.MaxValue && catalog.GriefTower.FloorsByDungeon.TryGetValue((int)dungeonId, out var requestedGrief))
        {
            if (difficulty != 0 || retry is not null || classExperience || hellParty || hellLegend || sealDoor || practice)
                return RejectFormal("grief-tower-mode-conflict");
            var progress = repository.ReadGriefTower(owner,expected.Id);
            // 选图控制器以首层副本作为塔入口；实际层由账号下该角色的持久账本和专表共同确定。
            var entrance = catalog.GriefTower.FloorsByDungeon.Values.Single(floor => floor.Layer == 1);
            var floor = catalog.GriefTower.FloorsByDungeon.Values.SingleOrDefault(floor => floor.Layer == progress.State.Layer);
            if (floor is null) return RejectFormal("grief-tower-completed");
            if (requestedGrief.Layer != 1 && requestedGrief != floor) return RejectFormal("grief-tower-floor-mismatch");
            dungeonId = checked((uint)floor.DungeonId);
            selectionDungeon = checked((uint)entrance.DungeonId);
            if (questId != 0 && (questId >= 30000 || questCatalog is null || !questCatalog.TryGet((int)questId,out var griefQuest) ||
                !QuestDungeonClearProgress.MatchesAlternative(griefQuest,dungeonId,difficulty)))
                return RejectFormal("grief-tower-quest-mismatch");
            var decision = GriefTowerEntryPolicy.Evaluate(catalog.GriefTower,progress.State,floor.DungeonId,
                expected.Level,progress.AdventureLevel,1,(timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!decision.Accepted) return RejectFormal(decision.Reason);
            grief = new(progress,decision,floor.DungeonId);
            if (decision.UsesInvitation)
            {
                if (pieces is null) return RejectFormal("grief-tower-item-catalog-unavailable");
                var ticket = InventoryMaterialConsumptionService.Plan(expected.Inventory,
                    [new ItemMaterialCost(GriefTowerEntryDecision.InvitationItem,1)],pieces,
                    (timeProvider ?? TimeProvider.System).GetUtcNow());
                if (!ticket.Accepted || ticket.Plan is null) return RejectFormal("grief-tower-invitation-required");
            }
        }
        // #233 强袭：只有 ACK1547 授权过的任务副本可绕过选图地图选项，改以主副本(7300)在当前选图中核对。
        var assault = practice ? null : owner.Execute(() =>
        {
            if (assaultRetry is not null && assaultRetryRewards is not null)
            {
                var effectiveRetry = assaultRetry.Cost is not null ? assaultRetry : assaultRetry with
                {
                    Cost = DungeonFreePassEntryCost.SelectAssault(assaultRetry.Requirement, expected.Inventory,
                        assaultRetryRewards.Pieces, (timeProvider ?? TimeProvider.System).GetUtcNow(),
                        assaultRetryRewards.Items.DungeonFreePasses())
                };
                assaultAuthorization = new(expected.Id, effectiveRetry, assaultRetryRewards.Pieces,
                    System.Diagnostics.Stopwatch.GetTimestamp()) { Rewards = assaultRetryRewards, Retry = true };
                return assaultAuthorization;
            }
            return CurrentAssaultAuthorization(expected, dungeonId);
        });
        if (assault is not null)
        {
            if (classExperience || retry is not null && !assault.Retry) return RejectFormal("assault-retry-or-class-experience");
            DungeonDefinition assaultDefinition;
            try { assaultDefinition = catalog.Get(checked((int)dungeonId)); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or FileNotFoundException) { return RejectFormal("assault-dungeon-definition-missing"); }
            if (!assaultDefinition.TryGetDesignatedDifficulty(out byte designated) ||
                difficulty != designated && difficulty != AssaultModeEntryPolicy.ClientAssaultDifficulty) return RejectFormal("assault-difficulty-mismatch");
            difficulty = designated;
            if (!AssaultModeEntryPolicy.ConsumptionPlan(expected.Inventory, assault.Selection.EffectiveCost, assault.Pieces,
                (timeProvider ?? TimeProvider.System).GetUtcNow()).Accepted) return RejectFormal("assault-consumption-rejected");
        }
        uint optionDungeon = assault?.Selection.Parent ?? selectionDungeon;
        DungeonDespairAdmission? despair = null;
        if (dungeonId is >= 11008 and <= 11107)
        {
            if (questId != 0 || difficulty != 0 || practice ||
                hellParty || hellLegend || sealDoor || classExperience || assault is not null || retry is not null)
                return RejectFormal("despair-mode-or-floor-conflict");
            int day = ShopPurchaseCount.Today((timeProvider ?? TimeProvider.System).GetUtcNow());
            var progress = repository.LoadDespairProgress(owner, expected);
            var floor = catalog.Despair.Floors[progress.NextLayer - 1];
            despair = DungeonDespairEntryPolicy.Prepare(dungeonId, expected, day, progress,
                repository.LoadSpecialEntryUsage(owner, expected, day, DungeonSpecialEntryKind.Despair),
                catalog.Despair, catalog.Get(floor.DungeonId), repository.ReadAdventureLevel(owner),
                repository.AdventureCatalog);
            if (despair is null) return RejectFormal("despair-entry-count-or-progress-rejected");
            optionDungeon = checked((uint)catalog.Despair.RootDungeonId);
            dungeonId = checked((uint)despair.DungeonId);
        }
        if ((dungeonId == 7142) != classExperience || classExperience && (questId != 0 || difficulty != 0 || retry is not null ||
            selection is not { IsClassExperience: true } || selection.SelectionEpoch != epoch || selection.CharacterId != expected.Id ||
            selection.OriginPosition != expected.Position)) return RejectFormal("class-experience-selection-mismatch");
        // 乔安菜单只建立本次普通选图身份。已接取且声明4000的任务可以携带任务号；直接16、练习、深渊和重试不能借用。
        if (dungeonId == 4000 && (difficulty != 0 || retry is not null || practice || classExperience ||
            hellParty || hellLegend || sealDoor || assault is not null || selection is null || selection.IsTutorial ||
            selection.IsClassExperience || selection.SelectionEpoch != epoch || selection.CharacterId != expected.Id ||
            selection.OriginPosition != expected.Position)) return RejectFormal("lost-land-selection-mismatch");
        var done = QuestEligibility.Completed(expected);
        var flow = tutorials?.Get(expected.Job);
        bool training = expected.Tutorial is { Completed: false } pending && pending.DungeonId == dungeonId &&
            flow?.DungeonId == dungeonId && questId == 0 && difficulty == 0 &&
            tutorials!.Owns(expected.Job, dungeonId, catalog.Get(checked((int)dungeonId)));
        bool trainingRoom = dungeonId == 5000 && questId == 0 && difficulty == 0;
        if (practice && (training || trainingRoom || classExperience || hellParty || hellLegend || sealDoor || assault is not null || questId != 0 ||
            owner.Execute(() => HasPendingQuestReplay))) return RejectFormal("practice-mode-conflict");
        if (practice && retry is null && (selection is null || selection.IsClassExperience || selection.IsTutorial ||
            selection.SelectionEpoch != epoch || selection.CharacterId != expected.Id || selection.OriginPosition != expected.Position))
            return RejectFormal("practice-selection-missing");
        var practiceAdmission = practice ? DungeonPracticeAdmission.Prepare(expected.DungeonState, timeProvider ?? TimeProvider.System) : null;
        if (practice && practiceAdmission is null) return RejectFormal("practice-entry-limit");
        var approvedPartyRoute = shared?.Session.PreparedParty(shared).Dungeon.Entry.PartyRoute;
        DimensionDungeonAdmission? dimension = null;
        if (!practice && dungeonId <= int.MaxValue && incounts?.Dimension is { } dimensionCatalog && dimensionCatalog.Contains((int)dungeonId))
        {
            if (hellParty || classExperience) return RejectFormal("dimension-mode-conflict");
            var period = IncountPeriod(dimensionCatalog.DailyRow.CountKey);
            var usage = repository.LoadDungeonIncount(owner, expected.Id, dimensionCatalog.DailyRow.CountKey, period);
            var hidden = repository.LoadDungeonIncount(owner, expected.Id, DimensionDungeonCatalog.Entrance, period);
            int extraEntries = DimensionEntryTicketService.Extra(expected.Inventory, IncountNow());
            usage = DimensionDungeonAdmission.NormalizeLegacyOverflow(usage, dimensionCatalog.BaseDailyLimit, extraEntries);
            if (!DungeonIncountPolicy.CanEnter(dimensionCatalog.DailyRow with { Limit = dimensionCatalog.BaseDailyLimit + extraEntries }, usage)) return RejectFormal("dimension-daily-exhausted");
            bool hiddenBoss = shared?.Session.PreparedParty(shared).Dungeon.Entry.Dimension?.HiddenBoss ??
                (allowDimensionHidden && DungeonIncountPolicy.CanEnter(dimensionCatalog.HiddenRow, hidden) &&
                 (draw ?? RandomNumberGenerator.GetInt32)(10000) < dimensionCatalog.HiddenRate(usage.DailyUsed + 1));
            if (hiddenBoss && !DungeonIncountPolicy.CanEnter(dimensionCatalog.HiddenRow, hidden))
                return RejectFormal("dimension-hidden-weekly-exhausted");
            dimension = new((int)dungeonId, dimensionCatalog.Tiers[(int)dungeonId], hiddenBoss, period, usage, hidden, dimensionCatalog, extraEntries);
        }
        var marriageAdmission = MarriageDungeonAdmission.Applies(dungeonId)
            ? PrepareMarriageDungeonAdmission(catalog, expected, questId, difficulty,
                practice || hellParty || hellLegend || sealDoor || classExperience, partyAdmission) : null;
        if (MarriageDungeonAdmission.Applies(dungeonId) && marriageAdmission is null)
            return RejectFormal("marriage-dungeon-pair-or-npc-required");
        if (strongway is null && marriageAdmission is null && war is null && tagEntry is null && imperialEntry is null && !training && !trainingRoom && !classExperience && SelectionRejection(expected, done, optionDungeon, approvedPartyRoute) is { } selectionReason)
            return RejectFormal(selectionReason);
        // 频道专属城镇（最后防线）的选图副本要求持有 dgn [required item]；次数与第三列消耗见 EntryCost。
        bool channelTown = !training && !trainingRoom && !classExperience && assault is null && !hellParty &&
            ChannelAreaLanding.IsChannelBoundTown(towns, expected.Position.Town);
        // 悲叹/绝望之塔与祭坛的入场券、邀请函由各自准入策略规划，不再按频道城镇 [required item] 先行拒绝。
        bool specialAdmission = strongway is not null || war is not null || tagEntry is not null || imperialEntry is not null || grief is not null || despair is not null || dungeonId is 11006 or 11007;
        var freePasses = (items ?? SessionItems)?.DungeonFreePasses() ?? default;
        if (channelTown && !specialAdmission &&
            ChannelTownDungeonRequirement.Check(catalog.Get(checked((int)dungeonId)), expected.Inventory, pieces, (timeProvider ?? TimeProvider.System).GetUtcNow(), freePasses) is { } missingItem)
            return RejectFormal(missingItem);
        // DungeonIncountInfo 次数：任意城镇、非练习的普通入场（含任务与结算再挑战）；新手训练、训练室、职业体验、强袭、深渊派对不计。
        // 悲叹之塔、绝望之塔与血之/究极祭坛已由各自专表（账号日额度、特殊入场账本）计次扣费，这里不再叠加一次。
        DungeonEntryCost? channelCost = null;
        if (war is { Charged: false })
        {
            var row = incounts!.Find(war.Catalog.IncountDungeon)!;
            channelCost = new(row.CountKey, row, IncountPeriod(row.CountKey), null, null);
        }
        if (!practice && !training && !trainingRoom && !classExperience && assault is null && !hellParty &&
            !specialAdmission)
        {
            if (dungeonId is 5097 or 5098)
            {
                var cycle = CaptureEkernCycle()!.Progress;
                if (!catalog.EkernCycle.CanEnter(dungeonId,cycle.Normal,cycle.Trial))
                    return RejectFormal("ekern-cycle-not-available");
            }
            channelCost = EntryCost(expected, dungeonId, catalog.Get(checked((int)dungeonId)), pieces, channelTown, out string? costRejection, dimension?.DailyBefore, revisedBeast ? rooms.RevisedBeastEncounter(difficulty).EntryCounts : null, freePasses);
            if (costRejection is not null) return RejectFormal(costRejection);
        }
        // 实验性（未在95客户端实证；依据参考项目 dungeon_hell_party_entry.go）：深渊派对入场条件 = 所在选图区域 [hell dungeon] 为真
        // 且该区域 [hell quest] 列表全部已完成（列表为空视为满足）。拒绝原因以 "hell-party-" 前缀写入 LastFormalDungeonRejection，由 handler 回拒绝包。
        // 票据在下面统一规划并随实例安装原子提交；组队逐人核验并由共享入场事务扣除。
        if (hellParty)
        {
            // 结算页只继承已结算实例的深渊模式；所有类型仍按当前背包重算门票与入场费用。
            if (retry is not null && retry.Entry.HellParty is null && !retry.Entry.IsCosmo && !retry.Entry.IsInfernoParty && !partyAdmission || training || trainingRoom || classExperience || assault is not null || questId != 0 ||
                sealDoor && (hellLegend || dungeonId == DungeonCosmoRewardCatalog.DungeonId))
                return RejectFormal("hell-party-mode-unsupported");
            if (!towns.Areas.TryGetValue((expected.Position.Town, expected.Position.Area), out var hellArea) || hellArea.DungeonWorldMap is not { } hellWorld ||
                !towns.DungeonMaps.TryGetValue(hellWorld, out var hellMap) || hellMap.Error is not null ||
                !(sealDoor || (hellLegend ? hellMap.HellLegendDungeon : hellMap.HellDungeon)))
                return RejectFormal("hell-party-area-unavailable");
            // 实验性：密门（普通入场里按概率换成深渊房间）不查深渊任务；传奇深渊查 [hell legend quest]（6081）。
            var missingHellQuests = sealDoor ? [] : (hellLegend ? hellMap.HellQuests.Concat(hellMap.HellLegendQuests) : hellMap.HellQuests)
                .Where(id => !done.Contains(id)).ToArray();
            if (missingHellQuests.Length > 0) return RejectFormal("hell-party-quest-required:" + missingHellQuests[0]);
            if (dungeonId == DungeonCosmoRewardCatalog.DungeonId)
            {
                var cosmoDefinition = catalog.Get(checked((int)dungeonId));
                if (!cosmoDefinition.IsCosmoDungeon || cosmoDefinition.CosmoQuestId <= 0 || !done.Contains(cosmoDefinition.CosmoQuestId))
                    return RejectFormal("hell-party-quest-required:10112");
            }
            if (hellLegend && shared is null && retry is null && (selection is null || selection.SelectionEpoch != epoch || selection.CharacterId != expected.Id ||
                selection.HellLegendDungeonId != dungeonId)) return RejectFormal("hell-party-legend-selection-mismatch");
        }
        if (hellParty && !hellLegend && !sealDoor && selection?.HellLegendDungeonId == dungeonId)
            return RejectFormal("hell-party-legend-selection-mismatch");
        StoryQuest? quest = null;
        if (questCatalog is not null && questId != 0)
        {
            if (questId >= 30000 || !questCatalog.TryGet((int)questId, out quest) ||
                !QuestCoverage.HasOrdinaryDeclarations(quest) ||
                !QuestEligibility.Evaluate(expected with { ActiveMainQuests = expected.ActiveMainQuests.Where(row => row.QuestId != questId).ToArray() },
                    // 地区每日上限只约束新分配；已接任务的进图与领奖采用同一升级兼容规则。
                    quest, questCatalog, allowAboveMaximum: QuestAutoDailyPlan.Hunt(quest)).Eligible) return RejectFormal("quest-not-eligible-or-undeclared");
        }
        bool allowClearedQuest = questId is > 0 and < 30000 &&
            repository.LoadQuestClear(owner, expected, (ushort)questId) is not null;
        var bossBuff = hellParty && expected.Inventory.BossSelectionBuff is { } activeBossBuff &&
            activeBossBuff.Allows(dungeonId, partyAdmission, practice, (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds())
            ? activeBossBuff : null;
        DungeonEntryPlan? entry;
        string entryReason;
        // 眩惑请求已经禁止携带任务号。抽到的塔副本若再按角色已接任务选迷宫，
        // 部分图会落到不满足单起点单 Boss 的任务迷宫，入场被 quest-maze-layout-unsupported 拒绝，1608 发不出去。
        QuestCatalog? entryQuests = dazzlement is null ? questCatalog : null;
        bool entryReady = revisedBeast
            ? DungeonEntryPlan.TryCreateRevisedBeast(catalog, expected, dungeonId, difficulty, out entry, out entryReason, approvedPartyRoute)
            : DungeonEntryPlan.TryCreate(catalog, expected, dungeonId, questId, difficulty, out entry, out entryReason, allowClearedQuest, quest,draw,entryQuests,
            allowClearedTerminalQuest: questId == 0 ? HasOriginalTerminalClear : null,
            hellParty: hellParty,hellLegend: hellLegend,practice: practice,
            // 频道专属城镇的选图副本（超时空之战 400000016 的 [boss map] 6 0 只写 `map`）按客户端规则把 Boss 坐标格当 Boss 图；其他副本不变。
            bossCellFromBossMap: channelTown && questId == 0 && !practice && !specialAdmission,grief:grief,hope:hope,partyRoute:approvedPartyRoute,tagEvildom:tagEntry?.Admission,tagMaze:tagEntry?.MazeOrdinal,
            bossWeights: bossBuff?.Definition.Weights.ToDictionary(row => row.MapId, row => row.Weight), imperialArena: imperialEntry?.Admission, dimension: dimension);
        if (!entryReady)
            return RejectFormal(hellParty ? "hell-party-entry-plan:" + entryReason : "entry-plan:" + entryReason);
        difficulty = entry!.Difficulty;
        entry = entry with { PartyMemberCount = shared?.Session.PreparedParty(shared).Dungeon.Entry.PartyMemberCount ?? partyMemberCount };
        // 只消费本次已通过首期准入的真实资源标记，避免扩大普通副本的经验规则。
        if (strongway is not null && catalog.Get(checked((int)dungeonId)).RawSections.Any(row => row.Tag == "disable exp"))
            entry = entry! with { DisableMonsterAndClearExperience = true };
        if (strongway is not null)
        {
            if (catalog.Get(checked((int)dungeonId)).PersonalCoinInfoLimit(difficulty) is not { } coinLimit)
                return RejectFormal("strongway2019-personal-coin-limit-missing");
            entry = entry! with { CoinLimit = coinLimit };
        }
        if (strongway is { Mode: not DfoServer.Game.Strongway2019.Strongway2019Mode.Matching })
        {
            if (catalog.Get(checked((int)dungeonId)).LimitTimeSeconds is not { } seconds)
                return RejectFormal("strongway2019-normal-time-limit-missing");
            entry = entry! with { Strongway2019TimeLimitSeconds = seconds };
        }
        if (marriageAdmission is not null) entry = entry! with { Marriage = marriageAdmission };
        if (dimension is not null) entry = entry! with { Dimension = dimension, DimensionRewardProfession = (expected.Job, expected.GrowType) };
        // 普通卢克目前只证实单人Run额度；组队共享/个人语义未闭合，不把十二次解释成每人十二次。
        // 祭坛、绝望之塔等原有限额仍由EntryPlan设置，不受这项窄范围投影影响。
        if (!partyAdmission && entry!.IsOrdinary && catalog.Get(checked((int)dungeonId)) is { IsOrdinaryLuke:true } luke)
            entry = entry with { CoinLimit = luke.CoinLimit };
        if (OrdinaryLukeProgress.Applies(entry!))
        {
            // 队长只采样一次入场日；队员共用该日，但逐人核验自己的进度，不借用队长资格。
            int? sharedDay = shared?.Session.PreparedParty(shared).Dungeon.Entry.OrdinaryLukeDay;
            if (shared is not null && sharedDay is null) return RejectFormal("party-luke-day-missing");
            int day = sharedDay ?? QuestCycle.Day((timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!repository.LoadOrdinaryLukeProgress(owner, expected.Id).Allows(day, dungeonId))
                return RejectFormal("luke-normal-progress-locked");
            entry = entry! with { OrdinaryLukeDay = day };
        }
        if (AntonNormalProgress.Applies(entry!))
        {
            var sharedAdmission = shared?.Session.PreparedParty(shared).Dungeon.Entry.AntonNormal;
            if (shared is not null && sharedAdmission is null) return RejectFormal("party-anton-normal-day-missing");
            int day = sharedAdmission?.Day ?? QuestCycle.Day((timeProvider ?? TimeProvider.System).GetUtcNow());
            var progress = repository.LoadAntonNormalProgress(owner, expected.Id);
            var admission = sharedAdmission ?? new AntonNormalAdmission(day, checked((int)progress.Information(day).Branch), catalog.AntonNormalSequence);
            if (!progress.Allows(admission, dungeonId)) return RejectFormal("anton-normal-progress-locked");
            entry = entry! with { AntonNormal = admission };
        }
        if (PreyNormalProgress.Applies(entry!))
        {
            var sharedAdmission = shared?.Session.PreparedParty(shared).Dungeon.Entry.PreyNormal;
            if (shared is not null && sharedAdmission is null) return RejectFormal("party-prey-normal-day-missing");
            int day = sharedAdmission?.Day ?? QuestCycle.Day((timeProvider ?? TimeProvider.System).GetUtcNow());
            var admission = sharedAdmission ?? new PreyNormalAdmission(day, PreyNormalCatalog.BranchForDay(day), catalog.PreyNormal);
            if (!repository.LoadPreyNormalProgress(owner, expected.Id).Allows(admission, dungeonId))
                return RejectFormal("prey-normal-progress-locked");
            entry = entry! with { PreyNormal = admission };
        }
        if (partyAdmission && (entry!.Maze.IsGriefTower || entry.IsBossRush || entry.IsAltar || entry.IsDespair || entry.IsTournament))
            return RejectFormal("party-special-dungeon-unsupported");
        if (entry!.IsBossRush && (practice || hellParty || questId != 0 || classExperience || training || trainingRoom))
            return RejectFormal("boss-rush-mode-conflict");
        if (entry.IsBossRush && entry.TimeoutMilliseconds <= 0) return RejectFormal("boss-rush-timeout-unspecified");
        if (entry.IsBossRush)
        {
            try
            {
                if (catalog.BossRush.Bosses.IsDefaultOrEmpty) return RejectFormal("boss-rush-catalog-unavailable");
            }
            catch (Exception error) when (error is InvalidDataException or FileNotFoundException or NotSupportedException)
            {
                return RejectFormal("boss-rush-catalog-unavailable");
            }
        }
        // 时空裂缝：除区域 [hell quest] 外，副本头 [inferno quest] 也须已满足（世界地图同一副本声明为 [is clear quest]）。
        if (entry.IsInfernoParty && catalog.Get(checked((int)dungeonId)).InfernoQuestId is int infernoQuest and > 0 && !InfernoQuestUnlock.Satisfied(infernoQuest, done))
            return RejectFormal("hell-party-quest-required:" + infernoQuest);
        if (hellParty && entry.HellParty is null && !entry.IsCosmo && !entry.IsInfernoParty) return RejectFormal("hell-party-room-unavailable");
        HellPartyTicket? hellTicket = null;
        HellPartyTicket? legendTicket = null;
        var cosmoPasses = entry!.IsCosmo && items is not null ? items.CosmoPasses() : [];
        var cosmoDefinitionForCost = entry.IsCosmo ? catalog.Get(checked((int)dungeonId)) : null;
        // 密门不收费；星空裂缝在原深渊邀请函之外消耗客户端指定的灵石，数量来自迷宫声明。
        if (hellParty && !sealDoor)
        {
            // 实验性：入场票。未配置 EpicPieceCatalog 时无法规划消耗，保守拒绝（不免费放行）。
            int? ticketWorld = towns.Areas.TryGetValue((expected.Position.Town, expected.Position.Area), out var ticketArea)
                ? ticketArea.DungeonWorldMap : null;
            var ticketMap = ticketWorld is { } world && towns.DungeonMaps.TryGetValue(world, out var map) ? map : null;
            var hellTickets = ticketMap is not null ? ticketMap.HellItemConditions : [];
            var dungeonDefinition = catalog.Get(checked((int)dungeonId));
            int ticketCount = entry!.IsCosmo ? dungeonDefinition.CosmoInvitationCount :
                entry.IsInfernoParty ? dungeonDefinition.HellPartyItemCount :
                HellPartyEntryCost.RequiredCount(entry.HellParty!, dungeonDefinition.MinimumLevel);
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var pass = entry.IsCosmo && pieces is not null ? HellPartyEntryCost.CosmoPass(expected.Inventory, cosmoPasses, pieces, now) :
                hellLegend && !entry.IsCosmo && items is not null && pieces is not null &&
                HellPartyEntryCost.LegendPass(expected.Inventory, items.LegendHellPasses(), pieces, now) is ({ } legendPass, { } legendPlan)
                ? (legendPass, null, legendPlan) : (null, null, null);
            bool usesPass = pass.Item1 is not null;
            var infernoPass = entry.IsInfernoParty && !entry.IsCosmo && ticketMap is not null &&
                !ticketMap.InfernoFreePasses.IsDefaultOrEmpty && pieces is not null
                ? HellPartyEntryCost.InfernoPass(expected.Inventory, ticketMap.InfernoFreePasses, pieces, now) : (null, null);
            // 普通券仅替代邀请函；魔界裂缝、时空裂缝及超星空保持各自费用入口。
            var ordinaryPass = !entry.IsCosmo && !entry.IsInfernoParty && entry.DungeonId != 316 && ticketCount > 0 && !hellTickets.IsEmpty &&
                items is not null && pieces is not null && ticketWorld is { } passWorld
                ? HellPartyEntryCost.OrdinaryPass(expected.Inventory, items.OrdinaryHellPasses(), passWorld, pieces, now) : (null, null);
            var ticketPlan = usesPass ? (pass.Item1, pass.Item3) :
                infernoPass.Item1 is not null ? infernoPass :
                ordinaryPass.Item1 is not null ? ordinaryPass : pieces is null ? (null, null) :
                HellPartyEntryCost.Plan(expected.Inventory, hellTickets, ticketCount, pieces, now);
            if (ticketPlan.Item1 is null) return RejectFormal("hell-party-item-required");
            hellTicket = ticketPlan.Item1;
            legendTicket = usesPass ? pass.Item2 : null;
            if (!usesPass && (hellLegend || entry.IsCosmo))
            {
                int count = entry.IsCosmo ? dungeonDefinition.CosmoStoneCount : entry.HellParty!.LegendRequiredCount;
                var stones = pieces is null || ticketPlan.Item2 is null ? (null, null) :
                    HellPartyEntryCost.Plan(ticketPlan.Item2.After, HellPartyEntryCost.LegendStones, count, pieces, now);
                if (stones.Item1 is null) return RejectFormal("hell-party-item-required");
                legendTicket = stones.Item1;
            }
            // 实验性：档位（A..D）= 请求没点名时按 etc/hellparty.etc [difficulty] 的 Probability 加权随机（95 PVF 里只有 A 有权重，所以实际总是 A）。
            if (!entry.IsCosmo && shared is null) entry = entry with { HellPartyMode = rooms.HellParty.ResolveManualMode(RandomNumberGenerator.GetInt32) };
        }
        // #233 强袭材料走自己的入场消耗；不叠加 [required item] / 入场一次性疲劳。
        if (assault is not null) entry = entry! with { EntryItem = null, StartFatigue = 0, EntryCostNote = null };
        if (war is not null) entry = entry! with
        {
            StartFatigue = war.Charged ? (ushort)0 : war.Catalog.NeedFatigue,
            EvildomWarMode = war.Mode,
            EvildomWarProfession = (expected.Job, expected.GrowType, expected.Level)
        };
        DungeonSpecialEntry? specialEntry = despair?.Entry;
        if (dazzlement is not null) entry = entry! with { IsDazzlementTower = true };
        if (despair is not null) entry = entry! with { EntryItem = despair.Ticket };
        if (despair is null && entry!.EntryItem is { } plannedEntryItem && pieces is not null &&
            DungeonFreePassEntryCost.Select(checked((int)dungeonId),
                new DungeonRequiredItem(plannedEntryItem.ItemId, plannedEntryItem.Count, plannedEntryItem.Third),
                expected.Inventory, pieces, (timeProvider ?? TimeProvider.System).GetUtcNow(), freePasses) is { } resolvedEntryItem &&
            (resolvedEntryItem.ItemId != plannedEntryItem.ItemId || resolvedEntryItem.Count != plannedEntryItem.Count ||
             resolvedEntryItem.Flag != plannedEntryItem.Third))
            entry = entry with { EntryItem = new(resolvedEntryItem.ItemId, resolvedEntryItem.Count, resolvedEntryItem.Flag) };
        if (dungeonId is 11006 or 11007)
        {
            // 关联支线已由原任务资格与普通路线核验，不把原生请求携带的任务号当成模式冲突。
            if (questId != 0 && !entry!.IsOrdinaryHunt || difficulty != 0 || practice || hellParty || classExperience || assault is not null)
                return RejectFormal("altar-mode-conflict");
            int day = ShopPurchaseCount.Today((timeProvider ?? TimeProvider.System).GetUtcNow());
            var kind = dungeonId == 11006 ? DungeonSpecialEntryKind.Blood : DungeonSpecialEntryKind.Ultimate;
            var usage = repository.LoadSpecialEntryUsage(owner, expected, day, kind);
            specialEntry = DungeonAltarEntryPolicy.Prepare(expected, catalog.Get((int)dungeonId), day, usage, catalog.AltarAdmission, out var altarRejection);
            if (specialEntry is null) return RejectFormal(altarRejection switch
            {
                DungeonAltarRejection.DailyLimit => "altar-entry-daily-limit",
                DungeonAltarRejection.InsufficientGold => "altar-entry-insufficient-gold",
                _ => "altar-entry-ineligible"
            });
        }
        if (entry!.EntryItem is { } entryItem)
        {
            // #510/#511 普通入场票：准入阶段只按当前背包规划，不写库；入场提交时重算并与尝试号同事务扣除。
            if (pieces is null) return RejectFormal("entry-item-catalog-unavailable");
            var entrySpent = InventoryMaterialConsumptionService.Plan(expected.Inventory,
                [new ItemMaterialCost(entryItem.ItemId, entryItem.Count)], pieces, (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!entrySpent.Accepted || entrySpent.Plan is null) return RejectFormal("entry-item-required:" + entryItem.ItemId);
        }
        if (entry.QuestId != 0 && entry.QuestAcceptanceId == Guid.Empty)
            return RejectFormal("quest-acceptance-missing");
        if (entry.IsClassExperience != classExperience) return RejectFormal("class-experience-mismatch");
        if (entry.IsTutorial && !training) return RejectFormal("tutorial-entry-not-training");
        if (questId == 0 && entry.RouteQuestId > 0 && questCatalog is not null &&
            expected.ActiveMainQuests.Any(row => row.QuestId == entry.RouteQuestId))
        {
            var routeQuest = questCatalog.Get((int)entry.RouteQuestId);
            if (!QuestEligibility.Evaluate(expected with { ActiveMainQuests = expected.ActiveMainQuests.Where(row => row.QuestId != entry.RouteQuestId).ToArray() },
                routeQuest,questCatalog,allowAboveMaximum: QuestAutoDailyPlan.Hunt(routeQuest)).Eligible)
                return RejectFormal("route-quest-not-eligible");
        }
        if (partyAdmission && (entry.IsPractice || entry.IsTournament || entry.IsTrainingRoom || entry.IsClassExperience ||
            entry.IsTutorial || entry.IsQuestReplay || assault is not null)) return RejectFormal("party-mode-unsupported");
        if (partyAdmission && shared is null) entry = entry with { PartyRoute = entry };
        if (war?.Battle.View.Hidden?.Dungeon == entry.DungeonId) entry = entry with { IsEvildomWarHidden = true };
        if (helperRotation is not null)
        {
            entry = helperRotation.Rotation.Apply(entry);
            if (entry is null) return RejectFormal("helper-hell-target-room-unavailable");
        }
        var prepared = PrepareFormalDungeonResources(expected,epoch,entry!,rooms,drops,items,draw,pieces,prepareDrops,
            training ? flow!.Destination : null,tutorialScenes,crackRewards,shared,partyFirstKey,partyInstance,entry.IsBossRush ? catalog.BossRush : null,
            helperRotation);
        if (prepared is not null && bossBuff is not null)
            prepared = prepared with { Dungeon = prepared.Dungeon with { BossSelectionBuff = bossBuff } };
        if (prepared is not null && catalog.StackableLimits.Dungeons.TryGetValue(checked((int)dungeonId), out int potionMaximum))
            prepared = prepared with { Dungeon = prepared.Dungeon with { PotionUses = new(catalog.StackableLimits, potionMaximum) } };
        if (prepared is not null && entry.Maze.IsGriefTower)
            prepared = prepared with { Dungeon = prepared.Dungeon with { GriefItems = new(catalog.GriefTower), GriefAdmission = grief } };
        if (prepared is not null && entry.IsBossRush)
            prepared = prepared with { Dungeon = prepared.Dungeon with { BossRush = new BossRushRunState(catalog.BossRush, entry.TimeoutMilliseconds) } };
        // 只有正式入场计入冒险团每周地下城信息：练习、训练、职业体验与比赛不消耗次数。
        WeeklyDungeonEntry? weekly = null;
        if (tagEntry is null && imperialEntry is null && war?.Charged != true && !entry.IsPractice && !entry.IsTutorial && !entry.IsClassExperience && !entry.IsTournament && !entry.IsTrainingRoom &&
            WeeklyDungeonPolicy.SlotOf(catalog.Get(checked((int)dungeonId))) is { } weeklySlot)
            weekly = new(WeeklyDungeonPolicy.WeekKey((timeProvider ?? TimeProvider.System).GetUtcNow()), weeklySlot);
        return prepared is null ? null : prepared with { Practice = practiceAdmission, RequiredEvent = requiredEvent, ClassExperienceSelection = classExperience ? selection : null, Weekly = weekly,
            // 普通入场票已覆盖相同物品时，频道代价只保留次数；超星空通行证规划字段仍完整传入提交阶段。
            Dungeon = (assault is null ? prepared.Dungeon : prepared.Dungeon with { Assault = assault.Selection, AssaultRewards = assault.Rewards }) with { EvildomWarEntry = war, TagEvildomEntry = tagEntry, ImperialArenaEntry = imperialEntry, HellTicket = hellTicket, LegendTicket = legendTicket, HellPieces = pieces, CosmoPasses = cosmoPasses,
                CosmoInvitationCount = cosmoDefinitionForCost?.CosmoInvitationCount ?? 0, CosmoStoneCount = cosmoDefinitionForCost?.CosmoStoneCount ?? 0, EntryPieces = pieces, SpecialEntry = specialEntry, Dazzlement = dazzlement, DazzlementCatalog = dazzlement is null ? null : catalog.DazzlementTower,
                Strongway2019Admission = strongway, EvildomWarChallengeEntry = challenge,
                ChannelCost = channelCost is { Consume: not null } && entry.EntryItem is not null ? channelCost with { Consume = null } : channelCost } };

        // 普通0只在选中显式末层目标后核对该原接取，不按请求0查库或给裸state0补资格。
        bool HasOriginalTerminalClear(ActiveMainQuest original) =>
            repository.LoadQuestClear(owner,expected,original.QuestId) is { } clear &&
            clear.QuestId == original.QuestId && clear.QuestSlot == original.Slot && clear.AcceptanceId == original.AcceptanceId &&
            clear.DungeonId == dungeonId && questCatalog is not null && questCatalog.TryGet(original.QuestId,out var targetQuest) &&
            QuestClearEligibility.IsSingleMap(targetQuest) && clear.MapId == targetQuest.IntData[0];
    }

    PreparedFormalDungeon? PrepareFormalDungeonResources(Character expected,long epoch,DungeonEntryPlan entry,
        DungeonRoomCatalog rooms,DungeonMonsterDropCatalog? drops,ItemCatalog? items,Func<int,int>? draw,EpicPieceCatalog? pieces,
        Func<DungeonEntryPlan, Func<DungeonPlannedMonster, DungeonDropGenerationPlan>>? prepareDrops = null,
        Location? tutorialReturn = null, TutorialScenes? tutorialScenes = null,
        CrackDimensionRewardServices? crackRewards = null, PartyDungeonPreparation? shared = null,
        uint? partyFirstKey = null, Guid? partyInstance = null, BossRushCatalog? bossRush = null,
        HelperRotationCapture? helperRotation = null, IReadOnlySet<ushort>? fiendwarExcluded = null)
    {
        if (expected.DungeonState is not { } state) return RejectFormal("resources-no-dungeon-state");
        if (shared is null && helperRotation is null && !entry.IsTutorial && !entry.IsTrainingRoom && !entry.IsClassExperience &&
            !entry.IsPractice && !entry.IsTournament && entry.AllowsCompanionAi)
        {
            var ids = debugSettings?.AccountSupports.Read(owner.Account).CharacterIds ?? [];
            ids = [.. ids.Where(id => id != expected.Id).Take(DungeonCompanion.AvailablePartySlots(entry.PartyMemberCount))];
            if (!ids.IsEmpty)
            {
                if (accountSupportSkills is null || accountSupportStats is null || accountSupportBoxes is null ||
                    CaptureAccountSupportCharacters(ids, accountSupportSkills, accountSupportStats, accountSupportBoxes) is not { } sources)
                    return RejectFormal("account-support-source-unavailable");
                entry = entry with { AccountSupports = sources };
            }
        }
        if (items is not null) EquipmentRarityBonusPolicy.Prepare(expected, items);
        state.Validate();
        // 保留 #693 的兼容游标和溢出重试；这个数值只选择新实例编号范围，不恢复旧房间或地面对象。
        // 只有完整准备超界才重试，沿用实例隔离的历史账本和单调尝试号。
        // 助手轮换保留客户端旧支援兵，所有新演员和掉落key必须避开其范围；溢出重试也沿用此下限。
        uint minimumKey = helperRotation is { Companions.IsEmpty: false }
            ? Math.Max(CharacterDungeonState.FirstObjectKey, (uint)helperRotation.Companions.Max(actor => actor.ObjectKey) + 1)
            : CharacterDungeonState.FirstObjectKey;
        uint first = fiendwarExcluded is not null ? CharacterDungeonState.FirstObjectKey : helperRotation is null ? partyFirstKey ?? state.NextObjectKey :
            Math.Max(partyFirstKey ?? state.NextObjectKey, minimumKey);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return PrepareFormalDungeonKeyRange(expected, epoch, entry, rooms, drops, items, draw, pieces,
                    first, prepareDrops, tutorialReturn, tutorialScenes, crackRewards, shared, partyInstance, bossRush, helperRotation, fiendwarExcluded);
            }
            catch (DungeonObjectKeyOverflowException)
            {
                if (first == minimumKey) break;
                first = minimumKey;
            }
        }
        return RejectFormal("instance-object-key-capacity-exceeded");
    }

    PreparedFormalDungeon? PrepareFormalDungeonKeyRange(Character expected,long epoch,DungeonEntryPlan entry,
        DungeonRoomCatalog rooms,DungeonMonsterDropCatalog? drops,ItemCatalog? items,Func<int,int>? draw,EpicPieceCatalog? pieces,
        uint firstObjectKey,
        Func<DungeonEntryPlan, Func<DungeonPlannedMonster, DungeonDropGenerationPlan>>? prepareDrops,
        Location? tutorialReturn, TutorialScenes? tutorialScenes, CrackDimensionRewardServices? crackRewards,
        PartyDungeonPreparation? shared, Guid? partyInstance, BossRushCatalog? bossRush, HelperRotationCapture? helperRotation,
        IReadOnlySet<ushort>? fiendwarExcluded)
    {
        if (expected.DungeonState is not { } state) return RejectFormal("resources-no-dungeon-state");
        state.Validate();
        if (entry.RequiresFatigueOwner && expected.Fatigue is null) return RejectFormal("fatigue-owner-missing");
        // 希望1598只冻结选择；疲劳不足交正式16的错误22恢复选图，不在1598的静默失败分支截断。
        // need fatigue是准入门槛，独立于fatigue value的首区收费，不能因当前两者相等而省略。
        if (entry.Hope is { } hopeAdmission && !InfiniteFatigue &&
            (expected.Fatigue is not { } hopeFatigue || hopeFatigue.Remaining < hopeAdmission.Catalog.NeedFatigue))
            return RejectFormal("start-fatigue-insufficient:" + hopeAdmission.Catalog.NeedFatigue);
        if (entry.UsesFatigue && FatigueForClient(expected).Remaining == 0) return RejectFormal("fatigue-exhausted");
        // #511 [use fatigue only start dungeon] N：余额（客户端可见值与库内值取小）不足 N 时不进图，不扣到负数。
        if (entry.StartFatigue > 0 && !InfiniteFatigue)
        {
            if (expected.Fatigue is not { } storedFatigue) return RejectFormal("fatigue-owner-missing");
            if (storedFatigue.Remaining < entry.StartFatigue || FatigueForClient(expected).Remaining < entry.StartFatigue)
                return RejectFormal("start-fatigue-insufficient:" + entry.StartFatigue);
        }
        // 灾难领域等逐房副本的入场门槛。剩余 0 已在上面返回 fatigue-exhausted。
        // 图内耗尽后的下一房间仍沿原通用语义，这里不另加拦截。
        if (DisasterDungeonPolicy.EntryFatigueRejection(entry.MinimumEntryFatigue, InfiniteFatigue,
                expected.Fatigue?.Remaining, FatigueForClient(expected).Remaining) is { } minimumFatigue)
            return RejectFormal(minimumFatigue);
        var ordinaryReturn = entry.RaidEntry is not null ? CurrentDungeonSelection?.ReturnPosition ?? formalDungeon?.OrdinaryReturnPosition : entry.IsTrainingRoom || entry.IsClassExperience ? expected.Position :
            entry.IsTutorial ? tutorialReturn : entry.IsOrdinary ? towns.SelectionReturn(expected.Position, expected.CompletedQuests.ToHashSet()) : null;
        if (entry.IsOrdinary && ordinaryReturn is null) return RejectFormal("ordinary-return-location-missing");
        QuestDropResources? questDrops = null;
        if (!entry.IsQuestReplay && !entry.IsTagSystem && !entry.IsTutorial && !entry.IsClassExperience && !entry.IsPractice && questCatalog is not null && items is not null && pieces is not null)
        {
            try { questDrops = QuestDropResources.Create(expected,entry,questCatalog,items,pieces,contracts?.Growth); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or FileNotFoundException) { return RejectFormal("quest-drop-resources-unsupported"); }
        }
        if (shared is not null)
        {
            var source = shared.Session.PreparedParty(shared).Dungeon;
            // 物理路线及伴侣集合均取队长已冻结快照，不能用成员重新读取的开关或空集合复验同一场景。
            var participantEntry = entry with { CharacterRevision = checked(expected.Revision + 1),
                CompanionMapRows = source.Entry.CompanionMapRows, CompanionProfiles = source.Entry.CompanionProfiles,
                RevisedBeastEncounter = source.Entry.RevisedBeastEncounter,
                CoinLimit = entry.IsRevisedBeast ? source.Entry.CoinLimit : entry.CoinLimit,
                DropControlCaptured = source.Entry.DropControlCaptured, DropMultipliers = source.Entry.DropMultipliers };
            var participantAuthority = new NativeDungeonCombatAuthority();
            if (!SinglePlayerDungeonRun.TryCreate(participantEntry, state.LastAttempt + 1, epoch, source.Route, participantAuthority,
                out var participant, out var reason, timeProvider, battleLevels: monsterBattleLevels, sharedBattleLevels: source.Run.BattleLevels,
                monsterAi: monsterAi, sharedMonsterAi: source.Run.MonsterAiRooms)) return RejectFormal("party-participant:" + reason);
            participant!.BindPartyInstance(source.Run.Snapshot.Identity.InstanceId);
            if (entry.Hope is { } participantHope)
            {
                var binding = OperationHopePlan.TryBind(participantHope.Catalog,participantHope.Acceptance.QuestId,
                    participantHope.MazeOrdinal,expected.Level,participant.Snapshot.Identity,participantHope.Acceptance);
                if (binding is null || !participant.ConfigureHope(participantHope.Catalog,binding))
                    return RejectFormal("party-operation-hope-run-bind-failed");
            }
            if (!participantAuthority.BindTo(participant)) return RejectFormal("party-participantAuthority-bind-failed");
            var participantGround = source.Ground.ForPartyParticipant(participant, source.Route.AllRooms);
            var participantDropPlans=source.DropPlans;
            if ((entry.Hope is not null || entry.Dimension is not null) && source.PrepareDrops is not null)
            {
                // 物理怪物和预留key共用；每人专属装备池按本人的冻结职业准备。
                var preparePersonal=source.PrepareDrops(participantEntry);
                participantDropPlans=source.Route.Rooms.SelectMany(room=>room.Monsters)
                    .Where(monster=>source.DropPlans.ContainsKey(monster.ObjectKey))
                    .ToImmutableDictionary(monster=>monster.ObjectKey,preparePersonal);
            }
            else if (participantEntry.EvildomWarMode is not null && items is not null)
            {
                participantDropPlans = source.Route.Rooms.SelectMany(room => room.Monsters)
                    .Where(monster => source.DropPlans.ContainsKey(monster.ObjectKey) && EvildomWarMonsterDropPolicy.IsThroneBoss(participantEntry, monster))
                    .ToImmutableDictionary(monster => monster.ObjectKey, monster => EvildomWarMonsterDropPolicy.PrepareBoss(participantEntry, monster, items));
            }
            var participantDungeon = new FormalDungeon(participant.Entry, source.Route, participant, participantAuthority, source.MapSeed,
                participantGround, source.Pools, draw ?? RandomNumberGenerator.GetInt32, source.PrepareDrops, participantDropPlans)
                { NextObjectKey = shared.Session.PreparedParty(shared).NextKey, QuestDrops = questDrops, RewardItems = items ?? SessionItems ?? source.RewardItems, OrdinaryReturnPosition = ordinaryReturn, EntryPieces = pieces,
                    HellRewardPlans = source.HellRewardPlans, CrackRewards = crackRewards ?? source.CrackRewards,
                    ClearClockStartedTimestamp = source.ClearClockStartedTimestamp };
            return new(expected, epoch, participantDungeon, shared.Session.PreparedParty(shared).NextKey)
            { QuickSlotEnergySource = CaptureQuickSlotEnergy(expected, items) };
        }
        if (!entry.DropControlCaptured)
            entry = entry with { DropControlCaptured = true, DropMultipliers = dropControl?.Current.Resolve(entry) };
        if (state.LastAttempt == long.MaxValue) return RejectFormal("attempt-overflow");
        if (firstObjectKey > ushort.MaxValue) throw new DungeonObjectKeyOverflowException("对象key尾部已耗尽");
        var topology = entry!.Maze.StaticTopology;
        if (!topology.Supported) return RejectFormal("maze-topology-unsupported");
        // GM伴侣：王富贵20900、专用光兵9986、奶妈74990与奶萝19973各自默认关闭，可独立临时开启。
        // 只作用于正式副本流程，训练/职业体验/练习/比赛不注入；祭坛、绝望之塔与眩惑之塔按资源标记 AllowsCompanionAi 整类排除。
        // 深渊派对与宇宙裂缝也放行；地图自带原生 AI 演员的房间同样叠加。
        // 放行集合冻结进入场计划，只在起始房间发送：客户端会让该AIC跨房间跟随，逐房重发会每房多出一名并卡清房。
        if (helperRotation is not null)
        {
            // 现场助手连续轮换仍保留旧友方APC；只接管原演员，不重发工厂创建，也不重新抽GM模板。
            // 此策略仅限无正常离场的助手轮换；原生27→28完整清理链仍需实机验证。
            entry = entry with { CompanionMapRows = [], CompanionProfiles = helperRotation.Source.Entry.CompanionProfiles,
                AccountSupports = helperRotation.Source.Entry.AccountSupports };
        }
        else if (!entry.IsTutorial && !entry.IsTrainingRoom && !entry.IsClassExperience && !entry.IsPractice &&
            !entry.IsTournament && entry.AllowsCompanionAi)
        {
            var support = debugSettings?.SupportConfiguration ?? SupportCompanionConfiguration.Default;
            int occupied = entry.PartyMemberCount + entry.AccountSupports.Length;
            var companionRows = DungeonCompanion.EnabledRows(support.SelectionMask, occupied);
            if (!companionRows.IsEmpty) entry = entry with { CompanionMapRows = companionRows,
                CompanionProfiles = DungeonCompanion.FreezeProfiles(support, debugSettings?.SupportProfiles ?? SupportCompanionCatalog.Empty,
                    draw ?? RandomNumberGenerator.GetInt32, occupied) };
        }
        if (entry.IsRevisedBeast)
        {
            var encounter = rooms.RevisedBeastEncounter(entry.Difficulty);
            entry = entry with { RevisedBeastEncounter = encounter, CoinLimit = encounter.CoinLimit };
        }
        var plans = new List<DungeonMonsterPlan>();
        int bossRushOffset = 0;
        uint next = firstObjectKey;
        uint mapSeed = checked((uint)RandomNumberGenerator.GetInt32(1, int.MaxValue));
        try
        {
            foreach (var map in entry.Maze.MapSpecification!.Concat(entry.Maze.DummyStages)
                .Concat(entry.Maze.LayeredMaps).Concat(entry.Maze.ConditionalMaps).Distinct())
            {
                if (next > ushort.MaxValue) throw new DungeonObjectKeyOverflowException("整条路线对象key超界");
                var room = rooms.Get(map, requirePassiveDefinitions: false, allowUnresolvedSpecialMetadata: entry.IsTutorial);
                if (entry.IsRevisedBeast) room = entry.RevisedBeastEncounter!.Apply(room);
                if (entry.IsBossRush)
                {
                    room = rooms.WithBossRushMonsters(room, bossRush ?? throw new InvalidDataException("BossRush 专表未装配"), bossRushOffset);
                    bossRushOffset += room.Monsters.Count;
                }
                if (entry.LostLand is not null) room = rooms.WithLostLandWarps(room);
                if (entry.IsTutorial) room = (tutorialScenes ?? throw new InvalidDataException("训练动作目录未装配")).Apply(room);
                // 实验性（#259）：比赛副本在唯一比赛图上追加四轮对手（依据来自 Go 项目反汇编，未经 V31 客户端验证）。
                var plan = entry.IsAltar
                    ? DungeonMonsterPlan.FromAltarRoom(room, expected.Id, checked((ushort)next),
                        entry.BasisLevel ?? throw new InvalidDataException("祭坛缺少基础等级"), draw ?? RandomNumberGenerator.GetInt32)
                    : entry.IsTournament && entry.BasisLevel is { } tournamentLevel
                    ? DungeonTournamentPlan.CreateRoomPlan(rooms,room,rooms.ReadTournamentSource(map),mapSeed,expected.Id,checked((ushort)next),
                        tournamentLevel,entry.PlayerTeam)
                    : entry.MockBattle is { } mockBattle
                    ? DungeonMonsterPlan.FromMockBattleRoom(room, expected.Id, checked((ushort)next), mockBattle, mockBattle.Catalog)
                    : DungeonMonsterPlan.FromRoom(room, expected.Id, checked((ushort)next), entry.MonsterBasisLevel,
                        includeSpecial: !entry.IsTutorial, playerTeam: entry.PlayerTeam,
                        // 伴侣行只进起始房间：客户端会让该AIC跨房间跟随，逐房间重发会每房多出一名并卡清房。
                        companionRows: map == entry.StartMap ? entry.CompanionMapRows : [], companionProfiles: entry.CompanionProfiles,
                        suppressCompanions: entry.IsTagSystem,
                        accountSupports: map == entry.StartMap ? entry.AccountSupports : []);
                if (entry.ChampionPercents.IsEnabled)
                    plan = plan.WithChampionRolls(entry.ChampionPercents, entry.Difficulty, draw ?? RandomNumberGenerator.GetInt32,
                        entry.NamedMonsters);
                // 实验性（未在95客户端实证）：深渊派对房间（[seal door pos] 处换成 [seal door map index] 深渊图）抽波次。
                if (entry.HellParty is { } hellRoom && map.Position == hellRoom.Room && map.Id == hellRoom.MapId)
                    plan = plan.WithHellWaves(rooms.ResolveHellWaves(room, entry.HellPartyMode, entry.BasisLevel, RandomNumberGenerator.GetInt32), expected.Id,
                        rooms.HellParty.RewardRollCount(entry.HellPartyMode));
                // 时空裂缝没有密门柱子波次：把同一份深渊装备骰绑到终点 Boss，死亡时沿用末波末杀的地面奖励事务。
                else if (entry.IsInfernoParty && map.Position == entry.BossMap.Position && map.Id == entry.BossMap.Id)
                    plan = plan.WithHellRewardRolls(rooms.HellParty.RewardRollCount(entry.HellPartyMode));
                plans.Add(plan);
                if (plan.Monsters.Count > 0 || plan.SpecialObjects.Count > 0 || plan.HellWaves.Count > 0) next = plan.NextObjectKey;
            }
            if (entry.IsBossRush && bossRushOffset != bossRush!.Bosses.Length)
                return RejectFormal("boss-rush-monster-count-mismatch");
            if (entry.IsAltar && (plans.Any(plan => plan.Altar is null || plan.Altar.Definition.Ultimate != (entry.DungeonId == 11007)) ||
                plans.Sum(plan => plan.Altar!.Rounds.Select(row => row.Round).Distinct().Count()) != (entry.DungeonId == 11006 ? 15 : 7)))
                return RejectFormal("altar-room-round-contract-mismatch");
        }
        catch (Exception error) when (error is not DungeonObjectKeyOverflowException &&
            error is InvalidDataException or NotSupportedException or FileNotFoundException or OverflowException) { return RejectFormal("room-data-unsupported"); }
        var pools = new Dictionary<int, DungeonExplicitDropPool>();
        var dropPlans = ImmutableDictionary.CreateBuilder<ushort, DungeonDropGenerationPlan>();
        var hellRewardPlans = ImmutableDictionary.CreateBuilder<ushort, DungeonDropGenerationPlan>();
        var groundReservations = new List<DungeonGroundReservation>();
        if ((drops is null) != (items is null)) throw new InvalidDataException("掉落资源依赖必须同时提供");
        // DGN禁掉落开关适用于所有模式；不准备怪物通用、显式或独立掉落。
        if (drops is not null && items is not null && !entry.DisableItemDrops && !entry.IsTagSystem && !entry.IsClassExperience && !entry.IsTournament && !entry.IsPractice && !entry.IsAltar && !entry.IsRevisedBeast)
        {
            Func<DungeonPlannedMonster, DungeonDropGenerationPlan>? prepareMonsterDrops = null;
            if (entry.EvildomWarMode is null)
            {
                try
                {
                    prepareMonsterDrops = prepareDrops?.Invoke(entry)
                        ?? (TayberrsDropPolicy.Applies(entry) ? new TayberrsDropPolicy(new(), items.Get).Prepare(entry) : null);
                }
                catch (Exception error) when (error is NotSupportedException or FileNotFoundException) { return RejectFormal("drop-plan-unsupported"); }
            }
            foreach (var plan in plans)
            foreach (var monster in plan.Monsters.Where(monster =>
                monster.HellWave is not null && monster.HellRewardRolls > 0 && monster.Source is null ||
                monster.IsBlocking && monster.Source is not null &&
                (entry.EvildomWarMode is not null || prepareMonsterDrops is not null || DisasterDungeonPolicy.IsRewardStone(entry, monster) || monster.MonsterId is 1 or 2 && monster.SpawnType == 0 ||
                    springTreasure is not null && SpringTreasureDropPolicy.MayDrop(entry, monster))))
            {
                if (entry.EvildomWarMode is not null && !EvildomWarMonsterDropPolicy.IsThroneBoss(entry, monster))
                    continue;
                // 资源准备在owner锁外；每个真实monster保留自己的等级、类型、难度及完整数量规则。
                DungeonDropGenerationPlan? dropGeneration;
                try
                {
                    dropGeneration = entry.EvildomWarMode is not null
                        ? EvildomWarMonsterDropPolicy.PrepareBoss(entry, monster, items)
                        : DisasterDungeonPolicy.PrepareStoneDrop(entry, monster, items.Get) ?? prepareMonsterDrops?.Invoke(monster);
                }
                catch (Exception error) when (error is NotSupportedException or FileNotFoundException) { return RejectFormal("drop-plan-unsupported"); }
                if ((prepareMonsterDrops is not null || entry.EvildomWarMode is not null) && dropGeneration is null)
                    throw new InvalidDataException("掉落规则准备不能以空引用替代未支持的怪物");
                DungeonDropGenerationPlan? rewardGeneration = null;
                if (dropGeneration is not null && monster.HellRewardRolls > 0)
                {
                    // 波次怪：普通计划 = 不带奖励骰；带奖励计划另存，死亡时若是本波次最后一只才用（地面槽位按带奖励计划的上限预留）。
                    rewardGeneration = dropGeneration;
                    try { dropGeneration = prepareMonsterDrops?.Invoke(monster with { HellRewardRolls = 0 }); }
                    catch (Exception error) when (error is NotSupportedException or FileNotFoundException) { return RejectFormal("drop-plan-unsupported"); }
                    hellRewardPlans[monster.ObjectKey] = rewardGeneration;
                }
                if (dropGeneration is not null) dropPlans.Add(monster.ObjectKey, dropGeneration);
                if (dropGeneration is null && prepareMonsterDrops is null && entry.EvildomWarMode is null && !pools.ContainsKey(monster.MonsterId))
                    pools.Add(monster.MonsterId, DungeonExplicitDropPolicy.CreatePool("monster/monster.lst", drops.Get(monster.MonsterId), items.Get));
                // 创建位置是已证资源位置；不将首次受击坐标冒充死亡瞬间位置。
                // 地面RAW不携带最终库存目的槽，独立对象使用显式临时record slot0。
                // 剧情对象可生成在负坐标，位置按协议的16位字段保留，不作为入场资格。
                int reservedObjects = SpringTreasureDropPolicy.ReservationCount(rewardGeneration?.MaximumObjects ?? dropGeneration?.MaximumObjects ?? 1,
                    springTreasure is not null && SpringTreasureDropPolicy.MayDrop(entry, monster));
                for (int ordinal = 0; ordinal < reservedObjects; ordinal++)
                {
                    if (next == expected.Id) next++;
                    if (next > ushort.MaxValue) throw new DungeonObjectKeyOverflowException("地面对象预留超界");
                    ushort groundX = 0, groundY = 0;
                    if (monster.Source is { } source)
                    {
                        groundX = unchecked((ushort)source.RawValues[3]);
                        groundY = unchecked((ushort)source.RawValues[4]);
                    }
                    groundReservations.Add(new(monster.ObjectKey, next++, plan.Room.Map, groundX, groundY, 0, ordinal));
                }
            }
        }
        else if (prepareDrops is not null && !entry.DisableItemDrops && !entry.IsTagSystem && !entry.IsClassExperience && !entry.IsTournament && !entry.IsPractice && !entry.IsAltar && !entry.IsRevisedBeast)
            throw new InvalidDataException("集合掉落生成计划必须同时装配实际物品依赖");
        if (fiendwarExcluded is not null)
            next = RemapFiendwarTakeoverPlans(plans, groundReservations, dropPlans, hellRewardPlans, fiendwarExcluded);
        var route = new DungeonFixedRoute(Array.AsReadOnly(plans.ToArray()),
            Array.AsReadOnly(topology.Links!.Select(link => new DungeonRouteConnection(link.First, link.Second)).ToArray()));
        // 原生clear condition/destroy object独立发送39，不要求OBJ另声明quest type。
        if (entry.Maze.ClearConditions is [{ Type: "destroy object", Count: 1 } condition] && questCatalog is not null &&
            (entry.IsEvildomWarHidden || entry.RaidEntry is { Kind: DfoServer.Game.Raids.RaidKind.Anton, Phase: 0 } &&
                entry.DungeonId is 212 or 214 && condition.TargetId == 15467 ||
             entry.RaidEntry is { Kind: DfoServer.Game.Raids.RaidKind.Luke, Phase: 1 } &&
                entry.LukeEnergyObject is { } energy && energy.MatchesEnergy(entry.DungeonId, entry.Maze, entry.BossMap,
                    condition.TargetId, energy.Ordinal) ||
             expected.ActiveMainQuests.Any(active => active.QuestId == entry.RouteQuestId && QuestHuntProgress.Bound(active, entry))))
        {
            var sources = plans.SelectMany(plan => plan.Room.PassiveObjects.Where(source => source.ObjectId == condition.TargetId &&
                plan.Room.PassiveObjects.Count(other => other.ObjectId == source.ObjectId) == 1)).ToArray();
            if (sources.Length > 0)
                route = route with { PassiveClearTarget = condition.TargetId };
        }
        var authority = new NativeDungeonCombatAuthority();
        var committedEntry = entry with { CharacterRevision = checked(expected.Revision + 1) };
        if (!SinglePlayerDungeonRun.TryCreate(committedEntry, state.LastAttempt + 1, epoch, route, authority, out var run, out var runReason, timeProvider,
            battleLevels: monsterBattleLevels, monsterAi: monsterAi))
            return RejectFormal("run-create:" + runReason);
        if (helperRotation is not null && !run!.TryCarryCompanions(helperRotation.Companions, firstObjectKey))
            return RejectFormal("helper-companion-carry-invalid");
        if (partyInstance is { } instance) run!.BindPartyInstance(instance);
        if (entry.Hope is { } hope)
        {
            var binding = OperationHopePlan.TryBind(hope.Catalog,hope.Acceptance.QuestId,hope.MazeOrdinal,
                expected.Level,run!.Snapshot.Identity,hope.Acceptance);
            if (binding is null || !run.ConfigureHope(hope.Catalog,binding)) return RejectFormal("operation-hope-run-bind-failed");
        }
        if (!authority.BindTo(run!)) return RejectFormal("run-authority-bind-failed");
        var passiveGrounds = new List<DungeonGroundObject>();
        if (passiveDrops is not null && !entry.IsAltar && entry.RaidEntry is null && entry.EvildomWarMode is null)
        {
            try
            {
                var preparePassiveDrops = passiveDrops.PrepareEntry(entry, dropPlans.Values.FirstOrDefault());
                foreach (var plan in route.AllRooms)
                foreach (var prepared in preparePassiveDrops(plan, draw ?? RandomNumberGenerator.GetInt32, DateTimeOffset.UtcNow))
                {
                    var eventId = Guid.NewGuid();
                    for (int ordinal = 0; ordinal < prepared.Contents.Length; ordinal++)
                    {
                        if (next == expected.Id) next++;
                        if (next > ushort.MaxValue) throw new DungeonObjectKeyOverflowException("被动掉落预留超界");
                        var source = prepared.Parent.Source.RawValues;
                        passiveGrounds.Add(new(eventId, run!.Snapshot.Identity,
                            new(prepared.Parent.ObjectKey, next++, prepared.Map, unchecked((ushort)source[1]),
                                unchecked((ushort)source[2]), 0, ordinal), prepared.Contents[ordinal])
                        {
                            PassiveOrigin = prepared.Origin,
                            ResourceIdentity = prepared.ResourceSource,
                            UsesCollectionLedger = true
                        });
                    }
                }
            }
            catch (Exception error) when (error is not DungeonObjectKeyOverflowException &&
                error is InvalidDataException or NotSupportedException or FileNotFoundException or OverflowException)
            { return null; }
        }
        var ground = new DungeonGroundState(run!, route.AllRooms, groundReservations, drops is null ? "" : "monster/monster.lst", passiveGrounds, fiendwarExcluded);
        var dungeon = new FormalDungeon(run!.Entry, route, run, authority, mapSeed,
            ground, pools, draw ?? RandomNumberGenerator.GetInt32, prepareDrops, dropPlans.ToImmutable())
            { NextObjectKey = next, QuestDrops = questDrops, RewardItems = items ?? SessionItems, OrdinaryReturnPosition = ordinaryReturn, HellRewardPlans = hellRewardPlans.ToImmutable(),
                CrackRewards = crackRewards, AltarStartedTimestamp = (timeProvider ?? TimeProvider.System).GetTimestamp(),
                ClearClockStartedTimestamp = (timeProvider ?? TimeProvider.System).GetTimestamp() };
        return new(expected,epoch,dungeon,next)
        { QuickSlotEnergySource = CaptureQuickSlotEnergy(expected, items) };
    }

    // #510/#511 选图准入逐项给出具体拒绝原因；未知或未核验的原因仍按原静默失败处理。
    // 判定与原合并条件等价：区域→世界地图→该副本选项（任一选项满足即可）→无条件入口。
    string? SelectionRejection(Character expected, IReadOnlySet<int> done, uint optionDungeon, DungeonEntryPlan? partyRoute = null)
    {
        if (!towns.Areas.TryGetValue((expected.Position.Town, expected.Position.Area), out var area)) return "selection-area-missing";
        if (area.DungeonWorldMap is not { } worldMap) return "selection-area-without-world-map";
        if (!towns.DungeonMaps.TryGetValue(worldMap, out var selectionMap)) return "selection-world-map-missing:" + worldMap;
        if (selectionMap.Error is not null) return "selection-world-map-invalid:" + worldMap;
        var options = selectionMap.Options.Where(option => option.DungeonId == optionDungeon).ToArray();
        if (options.Length == 0) return "selection-dungeon-not-listed:" + optionDungeon;
        if (!options.Any(option => option.QuestId == -1 || (option.InProgress ?
                expected.ActiveMainQuests.Any(active => active.QuestId == option.QuestId) ||
                    partyRoute?.QuestAcceptances.Any(active => active.QuestId == option.QuestId) == true : InfernoQuestUnlock.Satisfied(option.QuestId, done))))
            return (options[0].InProgress ? "selection-quest-in-progress-required:" : "selection-quest-required:") + options[0].QuestId;
        if (!towns.HasDungeonEntrance(area, done, optionDungeon))
            return "selection-gate-unavailable";
        return null;
    }

    bool CanEnterFormalDungeon(FormalDungeonReceipt? retry, bool partyAdmission = false) =>
        (PartyDungeon is null || partyAdmission && retry is not null) &&
        (partyAdmission || HasMultiplePartyMembers?.Invoke() != true) &&
        !HasPendingTownQuestCommit && (retry is null ?
        Phase is SessionPhase.Town or SessionPhase.MapSelect && formalDungeon is null :
        CanPublishFormalDungeon(retry) && CanReplaceSettledDungeon(formalDungeon, retry, partyAdmission) && !HasPendingQuestScene && !HasPendingFormalCard);

    bool CanInstallDungeonEvent(PreparedFormalDungeon prepared)
    {
        var required = prepared.RequiredEvent;
        if (required is null && prepared.Dungeon.Entry.DungeonId is not (400000097 or 400000098)) return true;
        if (required is not null && serverEvents is not null && required.Matches(serverEvents.Read(required.Schedule.EventId).Schedule)) return true;
        LastFormalDungeonRejection = "epic-road-event-closed";
        return false;
    }

    FormalDungeonReceipt? InstallFormalDungeon(PreparedFormalDungeon prepared)
    {
        if (prepared.Dungeon.EvildomWarChallengeEntry is not null) return null;
        if (HasMultiplePartyMembers?.Invoke() == true) return null;
        if (HasPendingTownQuestCommit || !Ready || SelectionEpoch != prepared.SelectionEpoch || !ReferenceEquals(Selected,prepared.Character)) return null;
        if (!CanInstallDungeonEvent(prepared)) return null;
        if (!CanInstallRaidDungeon(prepared.Dungeon.Entry)) return null;
        if (prepared.Dungeon.Entry.IsClassExperience && (prepared.ClassExperienceSelection is not { IsClassExperience: true } ||
            !ReferenceEquals(CurrentDungeonSelection, prepared.ClassExperienceSelection))) return null;
        // 先持久预留本实例key/attempt；通知失败不重新安装或复用原实例身份。
        var character = prepared.Character;
        var installing = prepared.Dungeon;
        if (installing.Strongway2019Admission is { } strongway && !IsCurrentStrongway2019Admission(strongway)) return null;
        if (installing.TagEvildomEntry is { } tagEntry &&
            !ReferenceEquals(CurrentTagEvildomSelection(character, prepared.SelectionEpoch, installing.Entry.DungeonId), tagEntry)) return null;
        if (installing.ImperialArenaEntry is { } imperialEntry &&
            !ReferenceEquals(CurrentImperialArenaSelection(character, prepared.SelectionEpoch, installing.Entry.DungeonId), imperialEntry)) return null;
        if (installing.Entry.OrdinaryLukeDay is { } lukeDay &&
            (lukeDay != QuestCycle.Day((timeProvider ?? TimeProvider.System).GetUtcNow()) ||
             !repository.LoadOrdinaryLukeProgress(owner, character.Id).Allows(lukeDay, installing.Entry.DungeonId))) return null;
        if (installing.Entry.AntonNormal is { } anton &&
            (anton.Day != QuestCycle.Day((timeProvider ?? TimeProvider.System).GetUtcNow()) ||
             !repository.LoadAntonNormalProgress(owner, character.Id).Allows(anton, installing.Entry.DungeonId))) return null;
        if (installing.Entry.PreyNormal is { } prey &&
            (prey.Day != QuestCycle.Day((timeProvider ?? TimeProvider.System).GetUtcNow()) ||
             !repository.LoadPreyNormalProgress(owner, character.Id).Allows(prey, installing.Entry.DungeonId))) return null;
        if (installing.GriefAdmission is { } grief &&
            grief.Decision.Day != QuestCycle.Day((timeProvider ?? TimeProvider.System).GetUtcNow())) return null;
        if (installing.Entry.IsPractice && (installing.Entry.HellParty is not null || installing.Entry.IsHellLegend ||
            installing.HellTicket is not null || installing.Assault is not null)) return null;
        System.Collections.Immutable.ImmutableArray<InventorySlot> assaultSlots = [];
        if (installing.Assault is { } assault)
        {
            // #233 入场提交才扣强袭材料：授权必须仍是同一份选择，按当前背包重新规划后先提交扣除，再重基入场revision。
            if (assaultAuthorization is not { } authorization || !ReferenceEquals(authorization.Selection, assault) ||
                authorization.CharacterId != character.Id) return null;
            var spent = AssaultModeEntryPolicy.ConsumptionPlan(character.Inventory, assault.EffectiveCost, authorization.Pieces, (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!spent.Accepted || spent.Plan is not { } plan) return null;
            character = repository.CommitInventory(owner, character, plan);
            assaultSlots = plan.ChangedSlots;
            var rebased = installing.Entry with { CharacterRevision = checked(character.Revision + 1) };
            installing.Run.RebasePreparedRevision(rebased.CharacterRevision);
            installing = installing with { Entry = rebased };
            assaultAuthorization = null;
        }
        System.Collections.Immutable.ImmutableArray<InventorySlot> hellSlots = [];
        InventoryPlan? entryItems = null;
        if (installing.HellTicket is { } hellTicket)
        {
            if (installing.HellPieces is not { } hellPieces) return null;
            ItemMaterialCost[] costs = installing.LegendTicket is { } stone
                ? [new(hellTicket.ItemId, hellTicket.Count), new(stone.ItemId, stone.Count)]
                : [new(hellTicket.ItemId, hellTicket.Count)];
            var spent = InventoryMaterialConsumptionService.Plan(character.Inventory, costs, hellPieces, (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!spent.Accepted || spent.Plan is not { } hellPlan) return null;
            entryItems = hellPlan;
            hellSlots = hellPlan.ChangedSlots;
        }
        if (installing.Entry.EntryItem is { } pendingEntryItem && entryItems is null)
        {
            // 次数落库前先按当前背包核对普通入场票，避免票已不足却先记了次数。
            if (installing.EntryPieces is not { } checkPieces) return null;
            var check = InventoryMaterialConsumptionService.Plan(character.Inventory,
                [new ItemMaterialCost(pendingEntryItem.ItemId, pendingEntryItem.Count)], checkPieces, (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!check.Accepted || check.Plan is null) return null;
        }
        System.Collections.Immutable.ImmutableArray<InventorySlot> channelSlots = [];
        System.Collections.Immutable.ImmutableArray<DungeonEnterCount> enterCounts = [];
        DungeonEntryIncount? entryIncount = null;
        var singleBinding = SingleDungeonBinding(installing.Entry);
        if (installing.Entry.Dimension is { } dimension && dimension.Period != IncountPeriod(dimension.Catalog.DailyRow.CountKey)) return null;
        if (installing.ChannelCost is { } cost)
        {
            // 入场提交时按当前背包重算材料；次数已满或材料不足则整个入场作废。
            InventoryPlan? consumption = null;
            if (cost.Consume is not null)
            {
                if (cost.Pieces is null) return null;
                var spent = InventoryMaterialConsumptionService.Plan(entryItems?.After ?? character.Inventory,
                    cost.Materials, cost.Pieces, IncountNow());
                if (!spent.Accepted || spent.Plan is not { } plan) return null;
                consumption = plan;
            }
            if (singleBinding is not null || prepared.RequiredEvent is not null || installing.Entry.Hope is not null || installing.Entry.LostLand is not null || installing.Entry.Dimension is not null ||
                installing.Entry.IsRevisedBeast || installing.Entry.IsAncientInfinite || installing.Entry.DungeonId == 530 ||
                cost.Incount is { HasCountNotification: false })
            {
                // 活动前置、专用入场、远古无限与黎明在末段仍可能失败，次数和材料必须随尝试号预留一起回滚。
                if (consumption is not null && entryItems is not null) return null;
                entryItems ??= consumption;
                int countKey = cost.Incount?.CountKey ?? cost.DungeonId;
                var period = IncountPeriod(countKey);
                if (installing.Entry.LostLand is not null && period != cost.Period) return null;
                entryIncount = new(countKey, period, cost.Incount,
                    AccountCharges(cost.DungeonId), !cost.ChargeOnClear);
                // 远古双材料、魔界与黎明的实际抵料按原频道扣料槽位投影。
                if (installing.Entry.IsAncientInfinite || installing.Entry.DungeonId is 316 or 530) channelSlots = consumption?.ChangedSlots ?? [];
            }
            else
            {
                // [sub incount on clear dungeon] 的副本这里只核对不记次，通关结算时记（ChargeIncountOnClear）。
                if (repository.CommitDungeonIncountEntry(owner, character, cost.Incount?.CountKey ?? cost.DungeonId, cost.Period, cost.Incount, consumption,
                    cost.Account, increment: !cost.ChargeOnClear) is not { } counted)
                    return null;
                character = counted.Character;
                if (cost.Incount is { } row && !cost.ChargeOnClear) enterCounts = [.. DungeonIncountPolicy.Views(row, counted.Usage)];
                if (consumption is not null)
                {
                    channelSlots = consumption.ChangedSlots;
                    var rebased = installing.Entry with { CharacterRevision = checked(character.Revision + 1) };
                    installing.Run.RebasePreparedRevision(rebased.CharacterRevision);
                    installing = installing with { Entry = rebased };
                }
            }
        }
        System.Collections.Immutable.ImmutableArray<InventorySlot> entrySlots = [];
        if (installing.GriefAdmission is { Decision.UsesInvitation: true })
        {
            if (installing.EntryPieces is not { } griefPieces || entryItems is not null) return null;
            var spent = InventoryMaterialConsumptionService.Plan(character.Inventory,
                [new ItemMaterialCost(GriefTowerEntryDecision.InvitationItem,1)],griefPieces,
                (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!spent.Accepted || spent.Plan is not { } griefPlan) return null;
            entryItems = griefPlan;
        }
        if (installing.Entry.EntryItem is { } entryItem)
        {
            if (entryItems is not null) throw new InvalidDataException("普通入场票不能叠加深渊入场费用");
            // #510/#511 入场提交时按最新背包重算入场票；prepare 之后变少则整个入场作废。
            if (installing.EntryPieces is not { } entryPieces) return null;
            var spent = InventoryMaterialConsumptionService.Plan(character.Inventory,
                [new ItemMaterialCost(entryItem.ItemId, entryItem.Count)], entryPieces, (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!spent.Accepted || spent.Plan is not { } entryPlan) return null;
            entryItems = entryPlan;
        }
        // 无限疲劳开关与逐房规则一致：不扣余额也不写扣点账本。
        if (installing.SpecialEntry is { } specialEntry)
        {
            if (specialEntry.Day != ShopPurchaseCount.Today((timeProvider ?? TimeProvider.System).GetUtcNow()))
                return null;
            if (specialEntry.Kind != DungeonSpecialEntryKind.Despair)
            {
                if (entryItems is not null) return null;
                entryItems = DungeonAltarEntryPolicy.Payment(character, specialEntry);
                if (entryItems is null) return null;
            }
        }
        if (installing.BossSelectionBuff is { } bossBuff)
        {
            if (!installing.Entry.IsCosmo || !bossBuff.Active((timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds()) ||
                !BossSelectionBuff.Same(character.Inventory.BossSelectionBuff, bossBuff)) return null;
            var before = entryItems?.Before ?? character.Inventory;
            var after = (entryItems?.After ?? before) with { BossSelectionBuff = bossBuff.Remaining == 1 ? null : bossBuff with { Remaining = bossBuff.Remaining - 1 } };
            entryItems = entryItems is null ? new(before, after, "boss_selection_buff_entry") : entryItems.WithAfter(after);
        }
        var variousEntry = PlanVariousBuffEntry(installing.Entry, (timeProvider ?? TimeProvider.System).GetUtcNow());
        if (!character.Inventory.VariousBuffs.SequenceEqual(variousEntry.Saved))
        {
            var before = entryItems?.Before ?? character.Inventory;
            var after = (entryItems?.After ?? before) with { VariousBuffs = variousEntry.Saved };
            entryItems = entryItems is null ? new(before, after, "various_buff_entry") : entryItems.WithAfter(after);
        }
        int accelerationPercent = CaptureFatigueAcceleration(installing.Entry);
        ushort entryFatigue = InfiniteFatigue ? (ushort)0 :
            DfoServer.Game.PcRoom.FatigueAccelerationRules.Cost(installing.Entry.StartFatigue,
                accelerationPercent, character.Fatigue?.Remaining ?? 0);
        if (installing.Dazzlement is { } dazzlement)
        {
            if (dazzlement != DazzlementTowerAdmission.At(IncountNow())) return null;
            var (dazzlementState, dazzlementProgress) = repository.LoadDazzlementTowerSnapshot(owner, character.Id);
            if (dazzlementState.Rejection(character.Id, dazzlement) is not null) return null;
            if (installing.DazzlementCatalog is { } dazzlementCatalog &&
                dazzlementProgress.EntryRejection(dazzlement, dazzlementCatalog) is not null)
                return null;
        }
        DfoServer.Game.Guild.GuildDungeonAdmission? guildAdmission = null;
        if (guildDungeons?.Find(installing.Entry.DungeonId) is not null)
        {
            guildAdmission = repository.PrepareGuildDungeonEntry(owner, character.Id, installing.Entry.DungeonId, guildDungeons);
            if (guildAdmission is null) { LastFormalDungeonRejection = "guild-dungeon-unavailable"; return null; }
        }
        // 训练币在所有入场票之后规划，独立表达费用，仍由原入场事务一并提交。
        var training = PrepareGuildTraining(character, entryItems);
        if (training is not null)
        {
            installing = installing with { GuildTraining = training.Snapshot };
        }
        Character committed;
        if (prepared.Practice is not null || singleBinding is not null || prepared.RequiredEvent is not null || installing.Entry.MockBattle is not null || installing.Strongway2019Admission is not null || training is not null || entryItems is not null || entryIncount is not null || entryFatigue > 0 || installing.Entry.OrdinaryLukeDay is not null || installing.Entry.PreyNormal is not null || installing.GriefAdmission is not null || installing.SpecialEntry is not null || installing.Dazzlement is not null || installing.Entry.Hope is not null || installing.TagEvildomEntry is not null || installing.ImperialArenaEntry is not null || guildAdmission is not null)
        {
            // 入场票、入场一次性疲劳、每周地下城计数与尝试号预留同一写事务：重复请求或提交失败都不会只扣一半。
            DungeonEntryCommit entryCommit;
            try
            {
                entryCommit = repository.CommitDungeonEntry(owner, character, prepared.NextKey,
                    new DungeonEntryCharge(entryItems, entryFatigue, installing.Run.Snapshot.Identity, installing.Entry.StartMap.Id,
                        prepared.Weekly,installing.GriefAdmission) { Practice = prepared.Practice, QuickSlotEnergySource = prepared.QuickSlotEnergySource, BattlePassMissionClock = timeProvider ?? TimeProvider.System, GuildTraining = training?.Inventory, OrdinaryLukeEntry = installing.Entry.OrdinaryLukeDay is null ? null : installing.Entry, PreyNormalEntry = installing.Entry.PreyNormal is null ? null : installing.Entry,
                AntonNormalEntry = installing.Entry.AntonNormal is null ? null : installing.Entry, Special = installing.SpecialEntry, Dazzlement = installing.Dazzlement, DazzlementCatalog = installing.DazzlementCatalog, DungeonId = checked((int)installing.Entry.DungeonId), Hope = installing.Entry.Hope, Incount = entryIncount, TagEvildom = installing.TagEvildomEntry?.Admission, GuildDungeon = guildAdmission, ImperialArena = installing.ImperialArenaEntry?.Admission, Dimension = installing.Entry.Dimension,
                MockBattle = installing.Entry.MockBattle, SingleBinding = singleBinding,
                RequiredEvent = prepared.RequiredEvent ?? (installing.Entry.MockBattle is { } mockEntry ? new(mockEntry.Schedule, timeProvider ?? TimeProvider.System) :
                    Strongway2019RequiredEvent(installing.Strongway2019Admission)) });
            }
            catch (DungeonPracticeRejectedException error)
            {
                LastFormalDungeonRejection = error.Message;
                return null;
            }
            catch (DungeonEventAdmissionRejectedException)
            {
                LastFormalDungeonRejection = "epic-road-event-closed";
                return null;
            }
            catch (SingleDungeonAdmissionRejectedException error)
            {
                LastFormalDungeonRejection = error.Message;
                return null;
            }
            catch (DfoServer.Game.Guild.GuildDungeonAdmissionRejectedException)
            {
                LastFormalDungeonRejection = "guild-dungeon-unavailable";
                return null;
            }
            committed = entryCommit.Character;
            installing = installing with { Practice = entryCommit.Practice, GuildMemberships = entryCommit.GuildMembership is { } membership ? [membership] : [] };
            // 异界共用次数由专用入口投影下发，不再混入通用入场次数通知。
            if (installing.Entry.Dimension is null && entryIncount is { Row: { } countRow, Increment: true } && entryCommit.IncountUsage is { } actualUsage)
                enterCounts = [.. DungeonIncountPolicy.EntryViews(countRow, actualUsage, installing.Entry.Hope is not null)];
            if (installing.HellTicket is null && channelSlots.IsDefaultOrEmpty) entrySlots = entryItems?.ChangedSlots ?? [];
            if (committed.Revision != installing.Entry.CharacterRevision)
            {
                var rebased = installing.Entry with { CharacterRevision = committed.Revision };
                installing.Run.RebasePreparedRevision(rebased.CharacterRevision);
                installing = installing with { Entry = rebased };
            }
        }
        else
        {
            var entryCommit = repository.ReserveDungeonEntry(owner,character,prepared.NextKey,prepared.Weekly);
            committed = entryCommit.Character;
            installing = installing with { GuildMemberships = entryCommit.GuildMembership is { } membership ? [membership] : [] };
        }
        if (installing.TagEvildomEntry is { } tagInstalled &&
            !installing.Run.InstallTagEvildom(new(committed, tagInstalled.Admission.Standby, tagInstalled.Admission.Configuration.Revision), tagInstalled.Admission))
            throw new InvalidOperationException("已提交TAG准入不能安装原正式实例");
        if (installing.ImperialArenaEntry is { } imperialInstalled &&
            !installing.Run.InstallImperialArena(imperialInstalled.Admission, imperialInstalled.Catalog.SwitchCooldownMilliseconds))
            throw new InvalidOperationException("已提交帝国竞技场准入不能安装原正式实例");
        prepared.Dungeon.Ground.PublishPassiveEntry();
        if (formalDungeon is { } previous)
        {
            if (previous.Run.Return(previous.Run.Snapshot.Identity, Guid.NewGuid()).Outcome != DungeonRunOutcome.Accepted)
                throw new InvalidOperationException("已提交再挑战不能结束已复验的原结算实例");
            previous.Ground.ExpireRun();
        }
        installing.Run.FreezeFatigueAcceleration(PremiumPcRoom ? accelerationPercent : 0);
        Selected = committed;
        long enteredAt = (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        Character? standby = installing.TagEvildomEntry?.Admission.Standby ??
            installing.ImperialArenaEntry?.Admission.Standby;
        installing = installing with
        {
            VariousBuffEntryEffects = variousEntry.Active,
            SkillSwitchInput = CaptureDungeonSkillSwitchInput(committed, installing, enteredAt),
            StandbySkillSwitchInput = standby is null ? null : CaptureDungeonSkillSwitchInput(standby, installing, enteredAt)
        };
        transientVariousBuffs = variousEntry.Transient;

        formalDungeon = installing;
        tagEvildomSelection = null;
        imperialArenaSelection = null;
        if (installing.Entry.Hope is not null) hopeSelection = null;
        pendingDungeonContinuation = null;
        pendingQuestReplay = null;
        CurrentDungeonSelection = null;
        SetState(SessionPhase.Loading);
        if (training is not null)
            entrySlots = [.. entrySlots.Concat(training.Inventory.ChangedSlots.Except(hellSlots).Except(channelSlots).Except(assaultSlots)).Distinct()];
        return FormalReceipt() with { AssaultConsumedSlots = assaultSlots, HellConsumedSlots = hellSlots, HellTicket = installing.HellTicket, LegendTicket = installing.LegendTicket,
            EntryItemConsumedSlots = entrySlots, EntryFatigueCharged = entryFatigue,
            FatigueEnergySlots = QuickSlotEquipmentEnergy.ChangedSlots(character.Inventory, committed.Inventory),
            BattlePassMissionClock = entryFatigue > 0 ? timeProvider ?? TimeProvider.System : null, ChannelConsumedSlots = channelSlots, EnterCounts = enterCounts,
            EntryChangedCurrencies = entryItems?.ChangedCurrencies ?? [],
            GriefAdmission = installing.GriefAdmission, SpecialEntry = installing.SpecialEntry, Dazzlement = installing.Dazzlement };
    }

    bool CanReplaceSettledDungeon(FormalDungeon? dungeon, FormalDungeonReceipt receipt, bool partyAdmission = false) =>
        (PartyDungeon is null || partyAdmission) && Phase == SessionPhase.Settlement && dungeon is not null && HasFinishedDungeon(dungeon) &&
        dungeon.Run.Snapshot.Identity == receipt.Snapshot.Identity && !dungeon.Run.HasPendingDeath &&
        receipt.Entry == (dungeon.Entry with { StartMap = dungeon.Run.Snapshot.CurrentMap }) &&
        !dungeon.Run.HasPendingSettlement && dungeon.Run.Snapshot.Identity.Epoch != long.MaxValue &&
        !dungeon.HasPendingFatigue && !dungeon.Ground.HasPendingOperation && pendingQuestCompletion is null;

    public (DungeonSkillSwitchInput? Primary, DungeonSkillSwitchInput? Standby) ReadDungeonSkillSwitchInputs(ushort characterId) =>
        owner.Execute<(DungeonSkillSwitchInput? Primary, DungeonSkillSwitchInput? Standby)>(() =>
        {
            if (!Ready || Phase is not (SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement) ||
                formalDungeon is not { } dungeon || Selected?.Id != characterId || dungeon.Entry.CharacterId != characterId ||
                !IsCurrentRaidDungeon(dungeon.Entry))
                return default;

            // 双角色副本的备用输入直接取本次准入，调用方只提交当前登录角色。
            Guid instance = dungeon.Run.Snapshot.Identity.InstanceId;
            var primary = dungeon.SkillSwitchInput;
            var standby = dungeon.StandbySkillSwitchInput;
            return (primary?.InstanceId == instance && primary.CharacterId == characterId ? primary : null,
                standby?.InstanceId == instance ? standby : null);
        });

    public FormalDungeonReceipt? CurrentFormalDungeonScene() => owner.Execute(() =>
        Ready && Selected is not null && formalDungeon is not null &&
        Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement ? FormalReceipt() : null);

    public FormalDungeonReceipt? CompleteFormalDungeonLoading()
    {
        if (!CanMutatePartyDungeon) return null;
        var presentation = owner.Execute(() =>
        {
            if (formalDungeon is not { } dungeon || !dungeon.Run.HasScriptedReturn)
                return (Handled: false,Receipt: (FormalDungeonReceipt?)null);
            if (!CanUseScriptedReturn(dungeon)) return (Handled: true,Receipt: (FormalDungeonReceipt?)null);
            var result = dungeon.Run.CompleteScriptedReturn(dungeon.Run.Snapshot.Identity);
            return (Handled: true,Receipt: result == DungeonRunOutcome.Rejected ? null : FormalReceipt() with
            {
                ScriptedReturnId = dungeon.Run.ScriptedReturnId,
                NavigationReplay = result == DungeonRunOutcome.Duplicate
            });
        });
        if (presentation.Handled)
        {
            CancelHostedDungeonEligibility();
            return presentation.Receipt;
        }
        var (expected,dungeon,epoch,identity,entry) = owner.Execute(() =>
            (Ready && Phase == SessionPhase.Loading ? Selected : null, formalDungeon, SelectionEpoch,
                formalDungeon?.Run.Snapshot.Identity,formalDungeon?.Run.Entry));
        if (expected is null || dungeon is null || identity is null || entry is null || !IsCurrentRaidDungeon(entry)) return null;
        bool hasMatchingQuest = !entry.IsClassExperience && !entry.IsPractice && questCatalog is not null && expected.ActiveMainQuests.Any(active =>
            QuestHuntProgress.Bound(active,entry) && questCatalog.TryGet(active.QuestId,out var quest) &&
            QuestDungeonClearProgress.CountsInitializations(quest,entry));
        // 先冻结资格，不依赖可切换的调试开关；事务内实际未扣疲劳时自然不扣能量。
        var energySource = entry.UsesRoomFatigue || entry.Hope is not null ? CaptureQuickSlotEnergy(expected) : null;
        var receipt = owner.Execute(() =>
        {
            if (!Ready || !ReferenceEquals(Selected,expected) || SelectionEpoch != epoch || Phase != SessionPhase.Loading || !IsCurrentRaidDungeon(dungeon.Entry) ||
                !ReferenceEquals(formalDungeon,dungeon) || dungeon.Run.Snapshot.Identity != identity ||
                dungeon.Run.HasScriptedTransit && ScriptedNavigationBlocked(dungeon) ||
                dungeon.Run.HasPendingDeath || dungeon.Run.HasPendingSettlement || identity.Epoch == long.MaxValue) return null;
            if (dungeon.Entry.Hope is not null && !InfiniteFatigue)
            {
                dungeon.HasPendingFatigue = true;
                Selected = repository.ConsumeOperationHopeAreaFatigue(owner,expected,dungeon.Run,timeProvider ?? TimeProvider.System, energySource);
                dungeon.HasPendingFatigue = false;
            }
            if (dungeon.Entry.UsesRoomFatigue && !InfiniteFatigue)
            {
                dungeon.HasPendingFatigue = true;
                Selected = repository.ConsumeDungeonRoomFatigue(owner, expected, dungeon.Run,timeProvider ?? TimeProvider.System, energySource);
                dungeon.HasPendingFatigue = false;
            }
            var result = dungeon.Run.CompleteLoading(identity,Guid.NewGuid(),hasMatchingQuest);
            if (result.Outcome != DungeonRunOutcome.Accepted) return null;
            if (dungeon.Run.TagEvildomLife is not null)
                dungeon.TagEvildomStartedTimestamp ??= (timeProvider ?? TimeProvider.System).GetTimestamp();
            bool lostLandStarted = dungeon.Run.LostLandClock?.Start() == true;
            pendingDungeonContinuation = null;
            pendingQuestReplay = null;
            SetState(dungeon.Run.Phase == SinglePlayerDungeonPhase.Settlement ? SessionPhase.Settlement : SessionPhase.Dungeon);
            return FormalReceipt() with { LostLandStarted = lostLandStarted,
                PracticeInitialLoaded = dungeon.Entry.IsPractice && dungeon.Run.LastLoadingFact is { IsInitialLoading: true },
                BossRushStart = dungeon.BossRush is { } rush && dungeon.Run.LastLoadingFact is { IsInitialLoading: true }
                    ? rush.Hud(dungeon.StartedTimestamp) : null,
                FatigueEnergySlots = QuickSlotEquipmentEnergy.ChangedSlots(expected.Inventory, Selected!.Inventory),
                BattlePassMissionClock = expected.Fatigue is {} oldFatigue && Selected?.Fatigue is {} newFatigue && newFatigue.Remaining < oldFatigue.Remaining ? timeProvider ?? TimeProvider.System : null };
        });
        ScheduleHostedDungeonEligibility(receipt);
        return receipt;
    }

    public bool ConfirmFormalDungeonLayerBase(byte x, byte y) => owner.Execute(() =>
    {
        if (formalDungeon is not { } dungeon) return false;
        if (dungeon.Run.HasScriptedReturn)
            return CanUseScriptedReturn(dungeon) && dungeon.Run.ConfirmScriptedReturnBase(dungeon.Run.Snapshot.Identity,new(x,y));
        return Ready && Selected is not null && Phase is SessionPhase.Loading or SessionPhase.Dungeon &&
            !HasPendingQuestScene && (!dungeon.Run.HasScriptedTransit || !ScriptedNavigationBlocked(dungeon)) &&
            dungeon.Run.ConfirmLayerBase(dungeon.Run.Snapshot.Identity,new(x,y));
    });

    bool CanUseScriptedReturn(FormalDungeon dungeon) => Ready && Selected is not null &&
        Phase is SessionPhase.Dungeon or SessionPhase.Settlement && !ScriptedNavigationBlocked(dungeon);

    bool ScriptedNavigationBlocked(FormalDungeon dungeon, bool allowDead = false) => !allowDead && dungeon.CharacterDead ||
        dungeon.Ground.HasPendingOperation || dungeon.PendingTutorialClear is not null || HasPendingQuestScene ||
        dungeon.HasPendingFatigue || HasPendingTownQuestCommit || HasPendingFormalCard ||
        dungeon.Run.HasPendingDeath || dungeon.Run.HasPendingSettlement;

    public void ConfirmScriptedReturnLoading(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (receipt.ScriptedReturnId != Guid.Empty && CanPublishFormalDungeon(receipt))
            formalDungeon!.Run.ConfirmScriptedReturnLoading(receipt.Snapshot.Identity,receipt.ScriptedReturnId);
        return true;
    });

    public void ConfirmScriptedReturnPresentation(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (receipt.ScriptedReturnId != Guid.Empty && CanPublishFormalDungeon(receipt))
            formalDungeon!.Run.ConfirmScriptedReturnPresentation(receipt.Snapshot.Identity,receipt.ScriptedReturnId);
        return true;
    });

    // 3984 的 CMT 2843 末段是 CHANGE MAP。两个 CharacterView 都发 kind1，Boss 死亡后阶段已是结算。
    bool CinematicSettlementLayer(FormalDungeon dungeon, DungeonPoint target)
    {
        var snapshot = dungeon.Run.Snapshot;
        if (dungeon.Run.ClearFact is null || snapshot.CurrentMap.Position != target || snapshot.CurrentMap.Kind == "layered" ||
            dungeon.Entry.RouteQuestId is 0 or >= 30000 || questCatalog is null || Selected is null ||
            !questCatalog.TryGet((int)dungeon.Entry.RouteQuestId,out var quest) ||
            !QuestClientSceneProgress.DungeonCinematic(quest) || quest.CinematicMapId != snapshot.CurrentMap.Id ||
            !quest.Definition!.Dungeons.Any(row => row.DungeonId == dungeon.Entry.DungeonId) ||
            !(dungeon.Entry.PartyRoute is not null ||
                Selected.ActiveMainQuests.Any(active => active.QuestId == quest.Id && QuestHuntProgress.Bound(active,dungeon.Entry))))
            return false;
        return dungeon.Entry.Maze.LayeredMaps.Count(map => map.Position == target) == 1;
    }

    public DungeonRunResult? OperateFormalRidable(byte operation, uint resourceId, byte mapX, byte mapY) => owner.Execute(() =>
    {
        if (!CanMutatePartyDungeon || !Ready || Selected is null || Phase != SessionPhase.Dungeon || formalDungeon is not { } dungeon ||
            dungeon.CharacterDead || dungeon.Ground.HasPendingOperation || dungeon.PendingTutorialClear is not null || HasPendingQuestScene ||
            !(dungeon.Entry.PartyRoute is not null || Selected.ActiveMainQuests.Any(active => active.QuestId == dungeon.Entry.RouteQuestId && QuestHuntProgress.Bound(active,dungeon.Entry))))
            return null;
        return dungeon.Run.OperateRidable(dungeon.Run.Snapshot.Identity,operation,resourceId,new(mapX,mapY));
    });

    public FormalDungeonReceipt? MoveFormalDungeon(byte x, byte y, byte moveKind = 0, bool helperForced = false) => owner.Execute(() =>
    {
        if (!CanMutatePartyDungeon || !Ready || Selected is null || Phase is not (SessionPhase.Dungeon or SessionPhase.Settlement) || formalDungeon is not { } dungeon || dungeon.CharacterDead && PartyDungeon is null ||
            dungeon.Ground.HasPendingOperation || dungeon.PendingTutorialClear is not null || HasPendingQuestScene) return null;
        if (moveKind > 1) return null;
        if (dungeon.Run.HasScriptedTransit && !CanUseScriptedReturn(dungeon)) return null;
        // 上车后放弃或重接任务也不能沿用旧接取的移动资格。
        if (dungeon.Entry.PartyRoute is null && !Selected.ActiveMainQuests.Any(active => active.QuestId == dungeon.Entry.RouteQuestId && QuestHuntProgress.Bound(active,dungeon.Entry)))
            dungeon.Run.CancelRidable();
        var target = new DungeonPoint(x,y);
        if (dungeon.Run.HopeCatalog is { } hope && !InfiniteFatigue &&
            dungeon.Entry.Maze.MapSpecification?.SingleOrDefault(map => map.Position == target) is { } targetMap &&
            hope.Maps.TryGetValue(targetMap.Id,out var area) && !dungeon.Run.HasLoadedHopeArea(area.AreaId) &&
            (Selected.Fatigue is null || Selected.Fatigue.Remaining < hope.FatigueValue)) return null;
        if (dungeon.Run.HasScriptedReturn || dungeon.Run.CanPresentScriptedBase(target))
        {
            if (!CanUseScriptedReturn(dungeon) ||
                dungeon.Run.BeginScriptedReturn(dungeon.Run.Snapshot.Identity,target,moveKind) is not { } presentation) return null;
            return presentation.Outcome == DungeonRunOutcome.Rejected ? null : FormalReceipt() with
            {
                Snapshot = presentation.Snapshot,
                ScriptedReturnId = dungeon.Run.ScriptedReturnId,
                NavigationReplay = presentation.Outcome == DungeonRunOutcome.Duplicate
            };
        }
        bool settlementLayer = Phase == SessionPhase.Settlement && moveKind == 1 && CinematicSettlementLayer(dungeon,target);
        if (Phase != SessionPhase.Dungeon && !settlementLayer) return null;
        var result = moveKind == 1 || target == dungeon.Run.Snapshot.CurrentMap.Position && dungeon.Run.Snapshot.CurrentMap.Kind == "layered"
            ? dungeon.Run.MoveLayer(dungeon.Run.Snapshot.Identity,Guid.NewGuid(),target,moveKind == 1,settlementLayer)
            : dungeon.Run.Move(dungeon.Run.Snapshot.Identity,Guid.NewGuid(),target,helperForced);
        if (result.Outcome != DungeonRunOutcome.Accepted) return null;
        CancelHostedDungeonEligibility();
        SetState(SessionPhase.Loading);
        return FormalReceipt();
    });

    public FormalDungeonReceipt? PendingDungeonBossEntrance() => owner.Execute(() =>
        Ready && Selected is not null && formalDungeon is { } dungeon &&
        Phase is SessionPhase.Dungeon or SessionPhase.Settlement && dungeon.Run.BossEntranceReady && !dungeon.Run.BossEntranceOpen
            ? FormalReceipt() : null);

    public void ConfirmDungeonBossEntrance(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (CanPublishFormalDungeon(receipt)) formalDungeon!.Run.ConfirmBossEntranceOpen();
        return true;
    });

    public FormalDungeonDeathResult ObserveFormalDungeonDeath(NativeDungeonDeathObservation observation,
        DungeonKillExperienceCatalog rewards, CharacterGrowthCatalog growth,
        DfoServer.Game.Raids.AntonRaidBattle.RaidDeathEligibility? raidEligibility = null, bool raidEligibilityCaptured = false) =>
        ObserveDungeonDeath(observation,null,rewards,growth,raidEligibility,raidEligibilityCaptured);

    public FormalDungeonDeathResult ObserveFormalDungeonScriptedDeath(NativeDungeonScriptedDeathObservation observation,
        DungeonKillExperienceCatalog rewards, CharacterGrowthCatalog growth,
        DfoServer.Game.Raids.AntonRaidBattle.RaidDeathEligibility? raidEligibility = null, bool raidEligibilityCaptured = false) =>
        ObserveDungeonDeath(null,observation,rewards,growth,raidEligibility,raidEligibilityCaptured);

    internal DfoServer.Game.Raids.AntonRaidBattle.RaidDeathEligibility? CaptureRaidDeathEligibility(ushort key) => owner.Execute(() =>
        CanMutatePartyDungeon && Ready && Selected is not null && Phase == SessionPhase.Dungeon && formalDungeon is { } dungeon &&
        raidCombat is { } combat ? combat.Battle.CaptureRaidDeathEligibility(combat.Actor,dungeon.Run,key) : null);

    FormalDungeonDeathResult ObserveDungeonDeath(NativeDungeonDeathObservation? normal, NativeDungeonScriptedDeathObservation? scripted,
        DungeonKillExperienceCatalog rewards, CharacterGrowthCatalog growth,
        DfoServer.Game.Raids.AntonRaidBattle.RaidDeathEligibility? raidEligibility, bool raidEligibilityCaptured) => owner.Execute(() =>
    {
        if (!CanMutatePartyDungeon || !Ready || Selected is null || Phase is not (SessionPhase.Dungeon or SessionPhase.Settlement) || formalDungeon is not { } dungeon || dungeon.Ground.HasPendingOperation || dungeon.Run.HasPendingPassiveClear || HasPendingQuestScene)
            return new FormalDungeonDeathResult(DungeonRunOutcome.Rejected);
        uint objectKey = normal?.MonsterKey ?? scripted!.MonsterKey;
        var currentRoom = dungeon.Run.CurrentMonsterPlan;
        var target = currentRoom.Monsters.SingleOrDefault(monster => monster.ObjectKey == objectKey);
        target ??= objectKey <= ushort.MaxValue ? dungeon.Run.PublishedFriendlyActor((ushort)objectKey) : null;
        if (target is null && objectKey <= ushort.MaxValue && currentRoom.HellWaves.Any(wave => wave.ObjectKey == objectKey))
        {
            // 实验性：深渊波次怪死亡只登记（回 DIE_MONSTER，无经验/掉落/清房影响）。
            var waveOutcome = dungeon.Run.RetireHellWave((ushort)objectKey);
            return waveOutcome is DungeonRunOutcome.Accepted or DungeonRunOutcome.Duplicate
                ? new FormalDungeonDeathResult(waveOutcome, waveOutcome == DungeonRunOutcome.Accepted ? FormalReceipt() : null, (ushort)objectKey)
                    { SpecialChildRetired = waveOutcome == DungeonRunOutcome.Accepted }
                : new FormalDungeonDeathResult(waveOutcome);
        }
        var issued = normal is not null ? dungeon.Authority.ValidateAndIssue(dungeon.Run,dungeon.Run.Snapshot.Identity,normal) :
            dungeon.Authority.ValidateAndIssueScripted(dungeon.Run,dungeon.Run.Snapshot.Identity,scripted!);
        if (issued.Death is null)
        {
            if (issued.Outcome is not (DungeonRunOutcome.Accepted or DungeonRunOutcome.Duplicate))
                return new FormalDungeonDeathResult(issued.Outcome) { ReportedTarget = target };
            ushort key = checked((ushort)objectKey);
            if (target is not { CanReportDeath: false })
                return new FormalDungeonDeathResult(issued.Outcome,MonsterKey:key) { ReportedTarget = target };
            if (dungeon.Run.HasPendingDeath || dungeon.Run.HasPendingSettlement)
                return new FormalDungeonDeathResult(DungeonRunOutcome.Rejected) { ReportedTarget = target };
            dungeon.Run.RetireNonCombatObject(key);
            return new FormalDungeonDeathResult(issued.Outcome,FormalReceipt(),key) { ReportedTarget = target };
        }
        if (dungeon.Run.FindCurrentFiendwarDynamic(dungeon.Run.Snapshot.Identity, issued.Death.MonsterKey, includeRetired: true) is not null)
        {
            var retired = dungeon.Run.RetireCurrentFiendwarDynamic(issued.Death);
            return retired is DungeonRunOutcome.Accepted or DungeonRunOutcome.Duplicate
                ? new FormalDungeonDeathResult(retired, FormalReceipt(), issued.Death.MonsterKey) { SpecialChildRetired = true }
                : new FormalDungeonDeathResult(retired);
        }
        if (issued.Outcome == DungeonRunOutcome.Duplicate && dungeon.Route.AllRooms.Any(room => room.Monsters.Any(monster =>
            monster.IsSpecialChild && monster.ObjectKey == issued.Death.MonsterKey)))
            return new FormalDungeonDeathResult(DungeonRunOutcome.Duplicate) { ReportedTarget = target };
        if (dungeon.Run.CurrentLivingMonster(issued.Death.MonsterKey) is { } retiring &&
            (retiring.IsSpecialChild || dungeon.Entry.IsTutorial && (retiring.IsScriptedRetirement || retiring.AiCharacter?.Faction is "[character]" or "[neutral]")))
        {
            var retired = dungeon.Run.RetireSpecialChild(issued.Death);
            var elevator = retired == DungeonRunOutcome.Accepted && dungeon.Run.CurrentElevator is { } state &&
                state.Complete(issued.Death.MonsterKey) is { } notice ? ElevatorReceipt(state, notice) : null;
            return new(retired, retired == DungeonRunOutcome.Accepted ? FormalReceipt() : null, issued.Death.MonsterKey)
                { ReportedTarget = target, SpecialChildRetired = retired == DungeonRunOutcome.Accepted, Elevator = elevator };
        }
        var preparation = dungeon.Run.PrepareConfirmedDeath(issued.Death);
        if (preparation.Outcome == DungeonRunOutcome.Duplicate)
            return new FormalDungeonDeathResult(DungeonRunOutcome.Duplicate,MonsterKey:issued.Death.MonsterKey) { ReportedTarget = target };
        if (preparation.Outcome != DungeonRunOutcome.Accepted)
            return new FormalDungeonDeathResult(preparation.Outcome) { ReportedTarget = target };
        var pending = preparation.Pending!;
        if (pending.ImperialArenaRound is not null)
        {
            pending.FreezeBattlePassActivity(dungeon.Run,timeProvider ?? TimeProvider.System);
            return new FormalDungeonDeathResult(DungeonRunOutcome.Accepted, MonsterKey: pending.Death.MonsterKey)
                { PendingImperialArenaDeath = PrepareImperialArenaDeath(dungeon, pending), ReportedTarget = target };
        }
        if (pending.TagEvildomClear is not null)
            return new FormalDungeonDeathResult(DungeonRunOutcome.Accepted, MonsterKey: pending.Death.MonsterKey)
                { PendingTagEvildomClear = PrepareTagEvildomClear(dungeon, pending), ReportedTarget = target };
        if (dungeon.Entry.IsRevisedBeast || dungeon.Entry.IsClassExperience || dungeon.Entry.IsPractice || dungeon.Run.TagEvildomLife is not null)
        {
            // 体验、练习及尚无经济生产者的TAG只推进本次内存死亡，不写成长、掉落或任务账本。
            var death = dungeon.Run.ConfirmCommittedDeath(pending);
            if (death.Outcome != DungeonRunOutcome.Accepted)
                throw new InvalidOperationException("无经济死亡不能确认原实例准备");
            if (dungeon.Entry.IsRevisedBeast)
            {
                dungeon.Run.RecordRevisedBeastDeathStatistics(pending.Monster.MonsterId, normal);
                if (dungeon.Run.RevisedBeastTerminal is not null) FreezeRevisedBeastElapsed(dungeon);
            }
            SetState(dungeon.Run.Phase == SinglePlayerDungeonPhase.Settlement ? SessionPhase.Settlement : SessionPhase.Dungeon);
            if (death.ClearFact is not null)
                dungeon.ClearTimeMilliseconds = ElapsedClearMilliseconds(dungeon);
            return AttachBossRushHud(new FormalDungeonDeathResult(DungeonRunOutcome.Accepted, FormalReceipt(), pending.Death.MonsterKey)
                { ReportedTarget = target, ClearFact = death.ClearFact, CulledMonsterKeys = death.CulledMonsterKeys,
                    BossPositionUpdate = death.BossPositionUpdate }, dungeon, target);
        }
        // 首次冻结即携带原攻坚绑定；普通入口不能先把Guide的空来源永久冻结。
        bool useRaidEligibility = raidEligibilityCaptured && dungeon.Entry.RaidEntry is { } entry &&
            raidCombat is { } combat && entry.Kind == combat.Battle.Kind &&
            (combat.Battle.Kind is DfoServer.Game.Raids.RaidKind.Anton or DfoServer.Game.Raids.RaidKind.Luke or DfoServer.Game.Raids.RaidKind.Prey ||
             combat.Battle.Kind == DfoServer.Game.Raids.RaidKind.Fiendwar && combat.Battle.FiendwarDefinition is { Guide: false });
        pending.FreezeBattlePassActivity(dungeon.Run,timeProvider ?? TimeProvider.System,
            raidCombat?.Battle,raidCombat?.Actor,raidEligibility,useRaidEligibility);
        pending.FreezeBattlePassHellCosmoCompletion(dungeon.Run, timeProvider ?? TimeProvider.System);
        // 契约跨到期或提交返回丢失时仍恢复原死亡的奖励与规划时刻，不重算已冻结额度。
        if (dungeon.PendingDeathReward is null)
        {
            var at = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var basis = DungeonKillExperiencePolicy.Plan(dungeon.Run, pending, rewards, Selected.Level);
            var bonuses = PlanExperience(Selected, ExperienceEvent.Kill, basis.Amount, 0, at.ToUnixTimeSeconds(), dungeon.Entry.DungeonId, dungeon.Entry.ExperienceEquipmentModule);
            if (PartyDungeon is { IsExecuting: true } party)
            {
                // 只认本实例当前成员，不用城镇队伍或入场时的人数；随原死亡冻结，重放不重新拆分。
                int members = party.Members.Count(member => member.IsCurrent() && ReferenceEquals(member.Actor.Session.PartyDungeon, party));
                if (members > 1) bonuses = bonuses.SplitPartyDisplay(rewards.GetPartyRate(members));
            }
            dungeon.PendingDeathReward = (pending, basis with
                { BaseAmount = basis.Amount, Amount = bonuses.Total, GrowthContractExperience = bonuses.Amount(ExperienceBonusSource.GrowthContract),
                    PotionExperience = bonuses.Amount(ExperienceBonusSource.Potion), Bonuses = bonuses }, at,
                items is null ? default : EquipmentRarityBonusPolicy.Capture(Selected, items, at.ToUnixTimeSeconds(), dungeon.Entry.ExperienceEquipmentModule),
                epicPieceBonuses is null ? 0 : EpicPieceBonusDropPolicy.Capture(Selected, epicPieceBonuses, at.ToUnixTimeSeconds(), dungeon.Entry.ExperienceEquipmentModule));
        }
        var frozen = dungeon.PendingDeathReward.Value;
        if (!ReferenceEquals(frozen.Death, pending))
            throw new InvalidOperationException("待提交死亡奖励不能借用另一事件的候选");
        var reward = frozen.Reward;
        FrozenDungeonGroundDeath? loot = null;
        int appliedEpicPieceBonus = 0;
        int appliedHellRewardEpicPotionPercent = 0;
        int appliedDungeonEpicPercent = 0;
        ImmutableArray<int> appliedDropBuffIds = [];
        int appliedBossDropPercent = 0;
        if (dungeon.Ground.HasReservation(pending.Death.MonsterKey))
        {
            if (dungeon.DropPlans.TryGetValue(pending.Death.MonsterKey, out var generation))
            {
                if (DisasterDungeonPolicy.IsRewardStone(dungeon.Entry, pending.Monster) &&
                    !DisasterDungeonPolicy.CanRewardStone(dungeon.Run, dungeon.Authority, pending))
                    generation = new(generation.ResourceSource, []);
                if (dungeon.HellRewardPlans.TryGetValue(pending.Death.MonsterKey, out var rewardPlan) &&
                    dungeon.Run.IsLastLivingHellWaveMember(pending.Death.MonsterKey)) generation = rewardPlan;
                appliedEpicPieceBonus = generation.AcceptsEpicPieceBonus ? frozen.EpicPieceBonus : 0;
                if (riftNamedEpics is { } namedEpics && namedEpics.Applies(dungeon.Entry, pending.Monster))
                    generation = namedEpics.Rewrite(generation, dungeon.Entry, pending.Monster,
                        dungeon.Run.ConfirmedDistinctMonsterCount(monster => namedEpics.IsNamedKill(dungeon.Entry, monster)));
                OrdinaryLukeDropClaim? daily = null;
                if (generation.OrdinaryLukeDailySource is { } source && dungeon.Entry.OrdinaryLukeDay is { } day)
                {
                    if (!OrdinaryLukeProgress.Applies(dungeon.Entry) || source != pending.Monster.MonsterId)
                        throw new InvalidDataException("普通卢克每日源怪与原计划不一致");
                    var first = repository.LoadOrdinaryLukeDropEvent(owner, Selected.Id, day, source);
                    // SQL提交返回丢失时，同一event仍恢复原冻结候选；其它Run/房间同源怪不再抽样。
                    daily = new(day, source, first is null || first == pending.Death.EventId);
                }
                loot = dungeon.Ground.GetOrFreezeAssets(pending, () =>
                {
                    var now = frozen.At;
                    // 个人掉落沿用第一档；队内有效成长契约人数对应的其余档位尚未接入。
                    int bonus = GrowthContractPolicy.Active(Selected, contracts?.Growth, now.ToUnixTimeSeconds()) &&
                        !dungeon.Entry.IsTutorial && !dungeon.Entry.IsTrainingRoom ? contracts!.Growth!.IndependentDropPercent[0] : 0;
                    int antoniumBonus = !dungeon.Entry.IsTutorial && !dungeon.Entry.IsTrainingRoom
                        ? DfoServer.Game.Adventure.AdventureBenefitPolicy.AntoniumDropBasisPoints(ReadAdventureLevel(), repository.AdventureCatalog)
                        : 0;
                    int epicBonus = EpicDropPotionBonus(Selected, now);
                    var boosted = generation.WithGrowthContract(bonus).WithAntoniumDropBonus(antoniumBonus).WithEpicDropBonus(epicBonus);
                    int lanternBonus = EpicDropPotionBonus(Selected, now, hellRewardOnly: true);
                    var lanternPlan = boosted.WithEpicDropBonus(lanternBonus, hellRewardOnly: true);
                    if (!ReferenceEquals(lanternPlan, boosted)) appliedHellRewardEpicPotionPercent = lanternBonus;
                    boosted = lanternPlan;
                    if (dungeon.Entry.IsHellLegend)
                        boosted = boosted.WithEpicDropBonus(HellLegendEpicDropPotionBonus(Selected, now),
                            HellLegendEpicDropBuffDefinition.BonusScale);
                    var compositeBuffs = ActiveCompositeDropBuffs(now.ToUnixTimeMilliseconds());
                    appliedDropBuffIds = compositeBuffs.Where(buff => DungeonEpicDropBuffPolicy.Applies(buff, dungeon.Entry))
                        .Select(buff => buff.BuffId).ToImmutableArray();
                    int matchBonus = compositeBuffs.Sum(buff => DungeonEpicDropBuffPolicy.Bonus(buff, dungeon.Entry));
                    var matchPlan = boosted.WithEpicDropBonus(matchBonus, DungeonEpicDropBuffPolicy.BonusScale, includeDirectEpic: true);
                    if (!ReferenceEquals(matchPlan, boosted)) appliedDungeonEpicPercent = matchBonus;
                    boosted = matchPlan;
                    boosted = boosted.WithEquipmentRarityBonus(frozen.RarityBonus);
                    boosted = boosted.WithEpicPieceBonus(frozen.EpicPieceBonus);
                    int bossBonus = compositeBuffs.Sum(buff => DungeonEpicDropBuffPolicy.BossBonus(buff, dungeon.Entry, pending.Monster));
                    var bossPlan = boosted.WithBossDropBonus(bossBonus);
                    if (!ReferenceEquals(bossPlan, boosted)) appliedBossDropPercent = bossBonus;
                    boosted = bossPlan;
                    var usedEffects = compositeBuffs.Where(buff =>
                        appliedDungeonEpicPercent > 0 && DungeonEpicDropBuffPolicy.Bonus(buff, dungeon.Entry) > 0 ||
                        appliedBossDropPercent > 0 && DungeonEpicDropBuffPolicy.BossBonus(buff, dungeon.Entry, pending.Monster) > 0)
                        .Select(buff => buff.BuffId).ToHashSet();
                    dungeon.PendingVariousEffectApplications = LiveVariousBuffs(now.ToUnixTimeMilliseconds())
                        .Where(row => row.Lifetime == VariousBuffLifetime.EffectApplications && usedEffects.Contains(row.BuffId))
                        .Select(row => row.BuffId).ToImmutableArray();
                    bool epicRoadAvailable = dungeon.Entry.DungeonId is not (400000097 or 400000098) ||
                        serverEvents?.Read(Game.Events.ServerEventService.EpicRoadId).Active == true;
                    var ordinary = boosted.Generate(dungeon.Draw, now, epicRoadAvailable);
                    if (springTreasure is null || !SpringTreasureDropPolicy.MayDrop(dungeon.Entry, pending.Monster)) return ordinary;
                    return ordinary.Concat(springTreasure.Generate(Selected, dungeon.Entry, pending.Monster, dungeon.Draw, now,
                        debugSettings?.IgnoreCashShopAbsoluteExpiration == true, debugSettings?.IgnoreCashShopUsablePeriod == true)).ToArray();
                }, generation.ResourceSource + (springTreasure is not null && SpringTreasureDropPolicy.MayDrop(dungeon.Entry, pending.Monster)
                    ? "|" + SpringTreasureDropPolicy.Rule : ""), daily);
            }
            else if (springTreasure is not null && SpringTreasureDropPolicy.MayDrop(dungeon.Entry, pending.Monster))
                loot = dungeon.Ground.GetOrFreezeAssets(pending, () =>
                {
                    var choice = DungeonExplicitDropPolicy.Select(dungeon.Pools[pending.Monster.MonsterId],
                        dungeon.Draw(DungeonExplicitDropPolicy.TriggerDenominator), dungeon.Draw(DungeonExplicitDropPolicy.SelectionDenominator));
                    var ordinary = choice is null ? Array.Empty<DungeonGroundContent>() :
                        new[] { new DungeonGroundContent(InventoryRewardGrantService.Create(choice.Template, choice.Count)) };
                    return ordinary.Concat(springTreasure.Generate(Selected, dungeon.Entry, pending.Monster, dungeon.Draw, frozen.At,
                        debugSettings?.IgnoreCashShopAbsoluteExpiration == true, debugSettings?.IgnoreCashShopUsablePeriod == true)).ToArray();
                }, "explicit|" + SpringTreasureDropPolicy.Rule);
            else loot = dungeon.Ground.GetOrFreeze(pending, () =>
            {
                var choice = DungeonExplicitDropPolicy.Select(dungeon.Pools[pending.Monster.MonsterId],
                    dungeon.Draw(DungeonExplicitDropPolicy.TriggerDenominator), dungeon.Draw(DungeonExplicitDropPolicy.SelectionDenominator));
                return choice is null ? null : InventoryRewardGrantService.Create(choice.Template, choice.Count);
            });
        }
        byte previousLevel = Selected.Level;
        var previousQuests = Selected.ActiveMainQuests;
        if (dungeon.QuestDrops is { } resources)
            dungeon.PendingQuestDrop ??= QuestDropPlan.Create(Selected,dungeon.Run.Entry,resources,pending.Death.EventId,
                pending.Death.Identity,pending.Result.Snapshot.CurrentMap.Id,pending.Monster.MonsterId,pending.Monster.EnemyType,pending.Result.ClearFact is not null,
                dungeon.Draw,frozen.At,consumables?.TreasureHunterPotions);
        if (pending.Result.ClearFact is not null && dungeon.Entry.SpecialClearReward is { } specialClearReward &&
            !dungeon.Entry.IsPractice && !dungeon.Entry.DisableClearReward &&
            (dungeon.RewardItems ?? items) is not null)
            dungeon.PendingSpecialClearReward ??= new(pending, specialClearReward, specialClearReward.Roll(dungeon.Draw));
        var questDrop = dungeon.PendingQuestDrop;
        var specialClear = dungeon.PendingSpecialClearReward;
        if (!dungeon.PendingVariousEffectApplications.IsEmpty) reward = reward with { AppliedVariousBuffs = dungeon.PendingVariousEffectApplications };
        var committed = CommitDungeonGrowth(SelectionEpoch, Selected, dungeon.Run, pending, reward, growth, loot, questDrop, specialClear);
        if (!dungeon.PendingVariousEffectApplications.IsEmpty)
            transientVariousBuffs = VariousBuffPolicy.Consume(transientVariousBuffs, VariousBuffLifetime.EffectApplications,
                dungeon.PendingVariousEffectApplications.ToHashSet());
        dungeon.PendingVariousEffectApplications = [];
        if (committed.Commit.CommittedBonuses is { } actualBonuses)
            reward = reward with { Bonuses = actualBonuses, Amount = actualBonuses.Total };
        dungeon.PendingDeathReward = null;
        dungeon.PendingQuestDrop = null;
        dungeon.PendingSpecialClearReward = null;
        var directPickup = committed.Commit.DirectPickup;
        if (loot is not null && !dungeon.Ground.PublishCommitted(pending, loot, directPickup.GroundKeys))
            throw new InvalidOperationException("已提交掉落的原准备不能发布");
        SetState(dungeon.Run.Phase == SinglePlayerDungeonPhase.Settlement ? SessionPhase.Settlement : SessionPhase.Dungeon);
        // 满级入口线后角色经验到账为 0，击杀累计改用「角色到账 + 熟练度到账」的有效经验。
        uint effective = checked(committed.Commit.GainedExperience + committed.Commit.ProficiencyGained);
        var appliedBonuses = reward.Bonuses?.Applied(effective);
        dungeon.KillExperienceTotal = checked(dungeon.KillExperienceTotal + effective);
        dungeon.KillGrowthContractExperience = checked(dungeon.KillGrowthContractExperience +
            (appliedBonuses?.Amount(ExperienceBonusSource.GrowthContract) ??
            GrowthContractPolicy.AppliedBonus(reward.Amount - reward.GrowthContractExperience,
                reward.GrowthContractExperience, effective)));
        // 结果页杀怪侧装备加成行按每只怪实际到账的分项累计；未冻结分项的历史奖励没有该口径，保持 0。
        dungeon.KillEquipmentExperience = checked(dungeon.KillEquipmentExperience +
            (appliedBonuses?.Amount(ExperienceBonusSource.Equipment) ?? 0));
        dungeon.KillFatigueBurningExperience = checked(dungeon.KillFatigueBurningExperience +
            (appliedBonuses?.Amount(ExperienceBonusSource.FatigueBurning) ?? 0));
        // 只累计提交后实际到账的分项，保留公会资格事务复核和满级熟练度封顶。
        dungeon.KillGuildExperience = checked(dungeon.KillGuildExperience +
            (appliedBonuses?.Amount(ExperienceBonusSource.Guild) ?? 0));
        dungeon.KillFatigueBuffExperience = checked(dungeon.KillFatigueBuffExperience +
            (appliedBonuses?.Amount(ExperienceBonusSource.FatigueBuff) ?? 0));
        dungeon.KillPartyExperience = checked(dungeon.KillPartyExperience +
            (appliedBonuses?.Amount(ExperienceBonusSource.Party) ?? 0));
        dungeon.KillObjectExperience.Add(new(pending.Death.MonsterKey, reward.BaseAmount));
        if (pending.Monster.IsRandomChampion)
            dungeon.KillRandomChampionExperience = checked(dungeon.KillRandomChampionExperience + reward.BaseAmount);
        // 领主行独立于明细列表：客户端用评分段147槽显示，不取该对象在151/155里的条目。
        if (pending.Monster.IsBoss)
            dungeon.KillBossExperience = checked(dungeon.KillBossExperience + reward.BaseAmount);
        if (committed.Death.ClearFact is not null)
            dungeon.ClearTimeMilliseconds = ElapsedClearMilliseconds(dungeon);
        var floorDrops = loot?.Grounds ?? [];
        if (!directPickup.GroundKeys.IsEmpty)
        {
            var directKeys = directPickup.GroundKeys.ToHashSet();
            floorDrops = floorDrops.Where(ground => !directKeys.Contains(ground.Reservation.GroundKey)).ToImmutableArray();
        }
        return AttachBossRushHud(new FormalDungeonDeathResult(DungeonRunOutcome.Accepted, FormalReceipt(), pending.Death.MonsterKey, reward,
            committed.Death.ClearFact, loot?.UsesCollectionLedger == true ? null : floorDrops.FirstOrDefault(), previousLevel)
        {
            Drops = floorDrops,
            EquipmentRarityBonus = frozen.RarityBonus,
            EpicPieceBonus = appliedEpicPieceBonus,
            HellRewardEpicPotionPercent = appliedHellRewardEpicPotionPercent,
            DungeonEpicBuffIds = appliedDropBuffIds,
            DungeonEpicBonusPercent = appliedDungeonEpicPercent,
            BossDropPercent = appliedBossDropPercent,
            DirectPickup = directPickup,
            GainedExperience = committed.Commit.GainedExperience,
            EquipmentChanges = committed.Commit.EquipmentChanges,
            ProficiencyGained = committed.Commit.ProficiencyGained,
            Adventure = committed.Commit.Adventure,
            ReportedTarget = target,
            PreviousQuests = previousQuests,
            BattlePassMissionClock = pending.BattlePassHellCosmoCompletion?.Clock ?? pending.BattlePassActivity?.Clock,
            QuestDropSlots = questDrop?.Inventory.ChangedSlots ?? [],
            SpecialClearRewards = specialClear?.Grants ?? [],
            SpecialClearRewardSlots = committed.Commit.SpecialClearRewardSlots,
            SpecialClearRewardMailOverflow = committed.Commit.SpecialClearRewardMailOverflow,
            RoomClearFact = committed.Death.RoomClearFact,
            BossPositionUpdate = committed.Death.BossPositionUpdate,
            CulledMonsterKeys = committed.Death.CulledMonsterKeys
        }, dungeon, target);
    });

    static FormalDungeonDeathResult AttachBossRushHud(FormalDungeonDeathResult result, FormalDungeon dungeon,
        DungeonPlannedMonster? target)
    {
        if (result.Outcome != DungeonRunOutcome.Accepted || dungeon.BossRush is not { } rush || target is null ||
            !rush.TryScore(target.MonsterId))
            return result;
        return result with { BossRushHud = rush.Hud(dungeon.StartedTimestamp) };
    }

    public FormalDungeonPickupResult PickFormalDungeonItem(uint groundKey, ItemCatalog items, EpicPieceCatalog pieces,
        GoldLimitCatalog? goldLimits = null) => owner.Execute(() =>
    {
        if (!CanMutatePartyDungeon || !Ready || Selected is null || Phase is not (SessionPhase.Dungeon or SessionPhase.Settlement) || formalDungeon is not { } dungeon ||
            dungeon.Run.TagEvildomLife is not null || dungeon.Run.HasPendingSettlement || HasPendingQuestScene)
            return new FormalDungeonPickupResult(DungeonRunOutcome.Rejected);
        var identity = dungeon.Run.Snapshot.Identity;
        var original = dungeon.Ground.FindAvailable(identity, groundKey) ?? dungeon.Ground.Snapshot.Items
            .Where(item => item.Status == DungeonGroundStatus.PickupPending && item.Ground.Reservation.GroundKey == groundKey)
            .Select(item => item.Ground).SingleOrDefault();
        if (original is null) return new FormalDungeonPickupResult(DungeonRunOutcome.Rejected);
        var prepared = dungeon.Ground.PreparePickup(identity, original);
        if (prepared is null) return new FormalDungeonPickupResult(DungeonRunOutcome.Rejected);
        var now = DateTimeOffset.UtcNow;
        InventoryResult plan;
        if (original.InventoryOrigin is not null && goldLimits is not null && original.Core.Kind == ItemKind.CreatureEquipment)
            plan = InventoryRewardGrantService.TryGrantItems(Selected, [new(0, new(InventoryListType.Main, 0), original.Core)],
                items, goldLimits, pieces, now);
        else if (goldLimits is not null && (original.UsesCollectionLedger || !original.IsGold && pieces.ByPiece.ContainsKey(original.Core.ItemId)))
            plan = original.IsGold ? DungeonPickupPlanning.Gold(Selected, original.Content, goldLimits, now) :
                DungeonPickupPlanning.Item(Selected, original.Content, items.Get(original.Core.ItemId), goldLimits, pieces, now);
        else
            plan = original.IsGold ? InventoryResult.Reject() :
                InventoryRewardGrantService.TryGrantCore(Selected, original.Core, items.Get(original.Core.ItemId), pieces, now, usePickupSlotPolicy: true);
        if (!plan.Accepted)
        {
            dungeon.Ground.CancelPickup(prepared);
            return new FormalDungeonPickupResult(DungeonRunOutcome.Rejected) { CapacityRejected = plan.Error == 17 };
        }
        // 存储异常/结果不明保留同一准备；原key重试只读已提交receipt，不重发资产。
        DungeonPickupCommit commit;
        var previousQuests = Selected.ActiveMainQuests;
        try { commit = repository.CommitDungeonPickup(owner, Selected, prepared, plan.Plan!, pieces, items); }
        catch (InventoryQualificationExpiredException)
        {
            dungeon.Ground.CancelPickup(prepared);
            return new FormalDungeonPickupResult(DungeonRunOutcome.Rejected);
        }
        if (!dungeon.Ground.ConfirmPickup(prepared)) throw new InvalidOperationException("已提交拾取不能确认原准备");
        Selected = commit.Character;
        return new FormalDungeonPickupResult(DungeonRunOutcome.Accepted, FormalReceipt(), original, commit)
        { PreviousQuests = previousQuests };
    });

    public TownTravelReceipt? ReturnFromFormalDungeon() => ReturnFromFormalDungeonCore(false);

    TownTravelReceipt? ReturnFromFormalDungeonCore(bool clearedHell) => owner.Execute(() =>
    {
        if ((!CanMutatePartyDungeon && !(AntonRejoinPresentationPending && PartyDungeon is { IsExecuting: true })) ||
            !CheckState(UserStateRequirement.DungeonContext) || Selected is null || formalDungeon is not { } dungeon || dungeon.Ground.HasPendingOperation || HasPendingFormalCard || pendingQuestCompletion is not null || dungeon.HasPendingFatigue || HasPendingQuestScene) return null;
        if (dungeon.Run.HasPendingDeath || dungeon.Run.HasPendingSettlement ||
            dungeon.PendingHopeReward is not null && !dungeon.HopeRewardConfirmed) return null;
        if (dungeon.PendingTutorialClear is not null) return null;
        using var fiendwarReturn = raidCombat is { Battle.Kind: DfoServer.Game.Raids.RaidKind.Fiendwar } raid
            ? raid.Battle.ReserveFiendwarReturn(raid.Actor, dungeon.Run.Snapshot.Identity.InstanceId) : null;
        // 普通挑战沿本次入口安全点返回；先提交位置，失败时保留原实例与完整角色资产。
        if (dungeon.Entry.IsTutorial && Selected.Tutorial is { Completed: false })
            Selected = repository.CommitTutorialCheckpoint(owner, TutorialCheckpoint(Selected, "skip", Guid.NewGuid(), 0, 0,
                dungeon.Run.Snapshot.Identity, dungeon.Run.Snapshot.CurrentMap.Id, true)).Character;
        else
        {
            var before = Selected.Inventory;
            var retreatAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var after = clearedHell ? before : StaminaRecoveryService.ApplyDungeonRetreat(Selected, dungeon.Entry, dungeon.Run.Phase, retreatAt,
                PremiumPcRoom);
            after = ConsumableStatePolicy.CrossBoundary(after, ConsumableMaintenance.Town, retreatAt.ToUnixTimeMilliseconds());
            if ((fiendwarReturn is null ? RaidDungeonExitPosition(dungeon, Selected) :
                FiendwarReturnPosition(fiendwarReturn.Destination)) is not { } back) return null;
            if (dungeon.Run.TagEvildomAdmission is not null && repository is DfoServer.Game.TagEvildom.ITagEvildomConfigurationStore tagStore)
                Selected = tagStore.CommitTagEvildomReturn(owner, Selected, dungeon.Run.Snapshot.Identity.InstanceId,
                    back, Selected.Return, after == before ? null : new InventoryPlan(before, after, "dungeon_retreat_stamina", new(Selected)),
                    DfoServer.Game.TagEvildom.TagEvildomPeriod.At(retreatAt).Day);
            else if (Selected.Position != back || fiendwarReturn?.Defeat == true && Selected.Return != back || after != before)
                Selected = repository.Save(owner, Selected, back, fiendwarReturn?.Defeat == true ? back : Selected.Return,
                    after == before ? null : new InventoryPlan(before, after, "dungeon_retreat_stamina", new(Selected)));
        }
        if (dungeon.Run.HopeCatalog is { } hope && dungeon.Run.HopeBinding is { } binding)
        {
            var active = Selected.ActiveMainQuests.Where(row => row.AcceptanceId == binding.Acceptance.AcceptanceId).ToArray();
            if (active.Length > 0) Selected = repository.ClearOperationHopeAcceptances(owner,Selected,hope,active);
        }
        if (dungeon.Run.Return(dungeon.Run.Snapshot.Identity, Guid.NewGuid()).Outcome != DungeonRunOutcome.Accepted) return null;
        dungeon.Ground.ExpireRun();
        // 原生离图保留双成员并恢复队首；返城提交只更新主角记录，不能据此作废已安装的备用资料。
        var raidChange = ReleaseCurrentRaidDungeon(fiendwarFailure: fiendwarReturn?.Defeat ?? true);
        if (fiendwarReturn is not null) raidChange = fiendwarReturn.Install();
        ReleaseCurrentEvildomWarDungeon();
        formalDungeon = null;
        CrossConsumableCooldownBoundary(ConsumableMaintenance.Town);
        var consumableStates = RestoreAfterFreeConsumables(dungeon);
        ImmutableArray<DungeonEnterCount> exitCounts = dungeon.Entry.Hope is not null ? [.. EnterCountsFor(dungeon.Entry.DungeonId)] : [];
        CancelDungeonContinuation();
        pendingQuestReplay = null;
        SetState(SessionPhase.Town);
        raidChange = RecordPreyTownLocation(raidChange);
        return new TownTravelReceipt(Selected, owner.Generation, SelectionEpoch) { RaidBattleChange = raidChange,
            ConsumableCooldowns = consumableStates.Cooldowns, ConsumableEffects = consumableStates.Effects, EnterCounts = exitCounts };
    });

    public bool CanPublishFormalDungeon(FormalDungeonReceipt receipt) => owner.Execute(() =>
        Ready && owner.Generation == receipt.Generation && SelectionEpoch == receipt.SelectionEpoch &&
        ReferenceEquals(Selected, receipt.Character) && formalDungeon is { } dungeon && dungeon.Run.Snapshot.Identity == receipt.Snapshot.Identity && IsCurrentRaidDungeon(dungeon.Entry) &&
        (receipt.ScriptedReturnId == Guid.Empty || CanUseScriptedReturn(dungeon) && dungeon.Run.MatchesScriptedReturn(receipt.ScriptedReturnId)));

    public (ImmutableArray<BossRushRoomInfo> Rooms, BossRushHud Hud)? FormalBossRushView() =>
        owner.Execute<(ImmutableArray<BossRushRoomInfo> Rooms, BossRushHud Hud)?>(() =>
            formalDungeon is { BossRush: { } rush } dungeon
                ? (rush.RoomInfo(dungeon.Entry.Maze, dungeon.Route), rush.Hud(dungeon.StartedTimestamp)) : null);

    public bool AcceptBossRushReport() => owner.Execute(() => formalDungeon?.BossRush is not null);

    public bool CanPublishFormalDungeonRejection(Character character, long epoch, SessionPhase phase,
        DungeonSelectionContext? selection) => owner.Execute(() =>
    {
        if (!Ready || SelectionEpoch != epoch || Phase != phase || formalDungeon is not null ||
            !ReferenceEquals(CurrentDungeonSelection, selection))
            return false;
        if (!ReferenceEquals(Selected, character))
            throw new InvalidOperationException("副本拒绝发布前角色快照已变化");
        return true;
    });

    FormalDungeonReceipt FormalReceipt()
    {
        var dungeon = formalDungeon ?? throw new InvalidOperationException("无正式副本实例");
        var snapshot = dungeon.Run.Snapshot;
        var original = dungeon.Run.CurrentMonsterPlan;
        var living = snapshot.LivingMonsters.ToHashSet();
        var monsters = original with { Monsters = Array.AsReadOnly(original.Monsters.Where(monster => living.Contains(monster.ObjectKey)).ToArray()) };
        return new(Selected!, owner.Generation, SelectionEpoch, dungeon.Entry with { StartMap = snapshot.CurrentMap }, snapshot, monsters, dungeon.MapSeed)
        {
            RoomLoadingIdentity = snapshot.Phase == SinglePlayerDungeonPhase.Loading
                ? snapshot.Identity : dungeon.Run.LastLoadingFact?.Identity,
            SkillSwitchInput = dungeon.SkillSwitchInput,
            PassiveItems = dungeon.Ground.CurrentPassiveItems(),
            MonsterAi = dungeon.Run.CurrentMonsterAi,
            HelperLanding = dungeon.Run.InitialHelperLanding,
            Practice = dungeon.Practice,
            PartyActors = dungeon.PartyActors,
            GuildMemberships = dungeon.GuildMemberships,
            PartySlot = dungeon.PartySlot,
            SupportPlayerMask = checked((byte)(PartyDungeon?.Members.Aggregate(0, (mask, member) => mask | 1 << member.Slot)
                ?? 1 << dungeon.PartySlot)),
            SupportMembers = DungeonSupportParty.Arrange(
                PartyDungeon?.Members.Select(member => member.Slot) ?? [dungeon.PartySlot],
                dungeon.Run.PartyCompanions()),
            Dazzlement = dungeon.Dazzlement,
            ClearTimeMilliseconds = dungeon.ClearTimeMilliseconds
        };
    }

    static DungeonSkillSwitchInput? CaptureDungeonSkillSwitchInput(Character character, FormalDungeon dungeon, long enteredAt)
    {
        // 职业体验使用临时角色技能与穿戴，不能把本体的登记绑定给体验角色。
        if (dungeon.Entry.IsClassExperience) return null;
        return DungeonSkillSwitchInput.Capture(character, dungeon.Run.Snapshot.Identity.InstanceId, enteredAt);
    }

    uint ElapsedClearMilliseconds(FormalDungeon dungeon) =>
        checked((uint)Math.Max(0, (timeProvider ?? TimeProvider.System).GetElapsedTime(dungeon.ClearClockStartedTimestamp).TotalMilliseconds));
}
