using System.Text.Json;
using System.Diagnostics;

namespace DfoServer.Testing;

internal static class TcpRegressionTests
{
    static readonly (string Name, Func<ServerOptions, string, TcpTestResources, Task> Run)[] Groups =
    [
        ("raid-clear-announcements", async (_, _, _) => { RaidClearAnnouncementTests.RunCore(); await RaidClearAnnouncementTests.RunTransportAsync(); }),
        ("raid-clear-anton", (_, root, resources) => { AntonRaidTimerTests.Run(Path.Combine(root, "raid-clear-anton", "game.db"), resources); return Task.CompletedTask; }),
        ("gm-benefit-partner", async (options, root, resources) =>
        {
            MarriagePersistenceTests.RunReplacementCore();
            MarriagePersistenceTests.RunReplacementResources(new Development.DevelopmentCatalog(resources.Archive, resources.ItemResources, null));
            await GmWebServerTests.RunAsync();
            await GmBenefitsTcpTests.RunAsync(options, root, resources);
        }),
        ("gm-inventory-actions", async (options, root, resources) =>
        {
            await GmWebServerTests.RunAsync();
            await GmInventoryManagementTests.RunAsync();
            await GmInventoryActionsTcpTests.RunAsync(options, root, resources);
        }),
        ("gm-appearance", async (_, _, resources) =>
        {
            GmAppearanceManagementTests.RunResources(resources.Towns, resources.Archive, resources.ItemResources);
            await GmWebServerTests.RunAsync();
        }),
        ("internal-avatar-display", (_, root, resources) => InternalAvatarDisplayTests.RunAsync(root, resources)),
        ("sender-batch", (_, _, _) => GameSenderBudgetTests.RunAsync()),
        ("support-companions", async (_, _, resources) =>
        {
            ServerDefaultsUpgradeTests.RunCore();
            SupportCompanionTests.Run(resources.Archive);
            DungeonMonsterPlanTests.Run(resources.Archive);
            SinglePlayerDungeonRunTests.Run(resources.Archive);
            await GmWebServerTests.RunAsync();
        }),
        ("auction-buy-mail", (_, _, _) =>
        {
            AuctionNoticeTests.Run();
            AuctionReplyTests.Run();
            StackableTradeTests.RunCore();
            return Task.CompletedTask;
        }),
        ("auction-gold-gm", (_, _, resources) =>
        {
            AuctionGoldConsignTests.RunGoldCapGmRegression(new Game.Characters.CharacterProgressReset(
                resources.Characters, resources.Learning, resources.Growth));
            return Task.CompletedTask;
        }),
        ("revised-beast", RevisedBeastTcpTests.RunAsync),
        ("quickslot-equipment", QuickSlotEquipmentTcpTests.RunAsync),
        ("monster-mock-battle", MonsterMockBattleTcpTests.RunAsync),
        ("weekly-attendance", WeeklyAttendanceTcpTests.RunAsync),
        ("knight-shield", KnightShieldTcpTests.RunAsync),
        ("daily-attendance-rules", (_, _, resources) =>
        {
            DailyAttendanceTests.RunCore();
            DungeonSettlementTests.RunDailyAttendanceResources(resources);
            return Task.CompletedTask;
        }),
        ("daily-attendance", DailyAttendanceTcpTests.RunAsync),
        ("default-activities", DefaultActivityTcpTests.RunAsync),
        ("battle-pass-period-manual", BattlePassOnlinePeriodTcpTests.ManualAsync),
        ("battle-pass-period-daily", BattlePassOnlinePeriodTcpTests.DailyAsync),
        ("battle-pass-period-weekly", BattlePassOnlinePeriodTcpTests.WeeklyAsync),
        ("battle-pass-period-utc", BattlePassOnlinePeriodTcpTests.UtcAsync),
        ("fiendwar-raid-flow", FiendwarRaidTcpTests.RunAsync),
        ("fiendwar-board-rules", (_, _, resources) => FiendwarBattlefieldTests.RunBoardProjectionAsync(resources.Archive)),
        ("fiendwar-facility-rules", (_, _, resources) => FiendwarBattlefieldTests.RunFacilitiesAsync(resources.Archive)),
        ("fiendwar-neutral-rules", (_, _, resources) =>
        {
            FiendwarResourceTests.RunCore();
            FiendwarBattlefieldTests.RunNeutralRules(resources.Archive);
            return Task.CompletedTask;
        }),
        ("fiendwar-neutral-entry", FiendwarNeutralTcpTests.RunAsync),
        ("fiendwar-native-area-entry", FiendwarAreaEntryTcpTests.RunAsync),
        ("battle-pass-fiendwar-team-death", FiendwarRaidTcpTests.RunBattlePassTeamDeathAsync),
        ("battle-pass-fiendwar-team-boundary", FiendwarRaidTcpTests.RunBattlePassTeamBoundaryAsync),
        ("fiendwar-guide", async (options, root, resources) =>
        {
            await FiendwarGuideTcpTests.RunAsync(options, root, resources);
            await FiendwarGuideTcpTests.RunBattlePassNoticeAsync(options, Path.Combine(root, "battle-pass-notice"), resources);
        }),
        ("battle-pass-fiendwar-guide-death", FiendwarGuideTcpTests.RunBattlePassDeathAsync),
        ("battle-pass-fiendwar-guide-writer", FiendwarGuideTcpTests.RunBattlePassDeathWriterAsync),
        ("battle-pass-anton-death-1", (options, root, resources) => AntonRaidMapEntryTcpTests.RunBattlePassDeathAsync(options, root, resources, 1)),
        ("battle-pass-anton-death-2", (options, root, resources) => AntonRaidMapEntryTcpTests.RunBattlePassDeathAsync(options, root, resources, 2)),
        ("battle-pass-anton-death-rollback", (options, root, resources) => AntonRaidMapEntryTcpTests.RunBattlePassDeathAsync(options, root, resources, 1, "rollback")),
        ("battle-pass-anton-death-prepare-retry", (options, root, resources) => AntonRaidMapEntryTcpTests.RunBattlePassDeathAsync(options, root, resources, 1, "prepare-retry")),
        ("battle-pass-anton-death-writer", (options, root, resources) => AntonRaidMapEntryTcpTests.RunBattlePassDeathAsync(options, root, resources, 1, "writer")),
        ("fiendwar-recovery", FiendwarRecoveryTests.RunAsync),
        ("fiendwar-recovery-movie", (_, root, resources) =>
        {
            FiendwarRecoveryTests.RunMovieResources(Path.Combine(root, "fiendwar-recovery-movie"), resources);
            return Task.CompletedTask;
        }),
        ("fiendwar-shared-limits", (_, root, resources) =>
        {
            FiendwarSharedLimitTests.Run(Path.Combine(root, "fiendwar-shared-limits"), resources);
            return Task.CompletedTask;
        }),
        ("fiendwar-reward-rules", (_, _, resources) =>
        {
            FiendwarRewardClosureTests.Run(resources);
            return Task.CompletedTask;
        }),
        ("fiendwar-quota-consumption", (_, root, resources) =>
        {
            RaidQuotaConsumptionTests.Run(resources, root);
            return Task.CompletedTask;
        }),
        ("prey-guide", async (options, root, resources) =>
        {
            await PreyGuideTests.RunAsync(options, root, resources);
            await PreyGuideTests.RunBattlePassNoticeAsync(options, Path.Combine(root, "battle-pass-notice"), resources);
        }),
        ("prey-guide-flow", PreyGuideTcpTests.RunAsync),
        ("prey-team-flow", PreyTeamTcpTests.RunAsync),
        ("prey-potion-limit", PreyTeamTcpTests.RunPotionLimitAsync),
        ("prey-team-lobby", PreyTeamTcpTests.RunLobbyAsync),
        ("prey-team-landing", PreyTeamTcpTests.RunLandingAsync),
        ("prey-team-landing-squads", PreyTeamTcpTests.RunTeamLandingAsync),
        ("prey-team-defence-landing", PreyTeamTcpTests.RunDefenceLandingAsync),
        ("prey-team-lobby-squads", PreyTeamTcpTests.RunTeamLobbyAsync),
        ("prey-team-exit", PreyTeamTcpTests.RunExitAsync),
#if DEBUG
        ("debug-dungeon-kill", DebugDungeonKillTcpTests.RunAsync),
#endif
        ("prey-team-rejoin-party", PreyTeamTcpTests.RunRejoinPartyAsync),
        ("prey-team-side-capacity", PreyTeamTcpTests.RunSideCapacityAsync),
        ("prey-normal-party", PartyDungeonTcpTests.RunPreyNormalAsync),
        ("prey-team-squads", PreyTeamTcpTests.RunTeamAsync),
        ("prey-team-phase1", PreyTeamTcpTests.RunPhaseOneAsync),
        ("prey-team-auto-reward", (_, root, resources) => PreyAutomaticRewardTests.RunAsync(root, resources)),
        ("prey-team-phases", PreyTeamTcpTests.RunPhasesAsync),
        ("prey-team-rejoin", (_, root, resources) =>
        {
            PreyTeamRejoinTests.Run(root, resources);
            return Task.CompletedTask;
        }),
        ("prey-team-core", (_, _, _) =>
        {
            PreyTeamResourceTests.RunCore();
            PreyTeamBattleTests.RunCore();
            PreyTeamProtocolTests.RunCore();
            return Task.CompletedTask;
        }),
        ("prey-team-rules", (_, _, resources) =>
        {
            PreyTeamResourceTests.Run(resources.Archive);
            PreyTeamResourceTests.RunRewards(resources.Archive, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("prey-guide-battlepass-death", PreyGuideTcpTests.RunBattlePassDeathAsync),
        ("battle-pass-luke-raid-death", LukeRaidRunTcpTests.RunBattlePassDeathAsync),
        ("anton-symbol-rules", (_, _, _) => AntonSymbolProjectionTests.RunAsync()),
        ("raid-failure-refund", (_, root, resources) => RaidFailureRefundTests.RunAsync(root, resources)),
        ("anton-raid-phase-timer-221-224", AntonRaidGapTcpTests.RunPhaseTimersAsync),
        ("anton-raid-reward-formal", (_, _, resources) =>
        {
            AntonResourceRewardTests.Run(resources);
            return Task.CompletedTask;
        }),
        ("character-copy", (_, _, resources) => { CharacterCopyTests.Run(); CharacterCopyTests.RunResources(resources); return Task.CompletedTask; }),
        ("pcroom-rules", async (options, root, resources) =>
        {
            PcRoomTests.RunCore();
            PcRoomRewardTests.RunCore();
            PcRoomQualificationTests.RunCore();
            FatigueAccelerationTests.RunCore();
            PcRoomRewardTests.RunResources(resources.Archive, resources.ItemResources);
            PcRoomQualificationTests.RunResources(resources.ItemResources.Items);
            await PcRoomTests.RunResourcesAsync(options, root, resources);
        }),
        ("pcroom", PcRoomTcpTests.RunAsync),
        ("fatigue-experience", FormalDungeonTcpTests.RunFatigueAccelerationExperienceAsync),
        ("quest-stage-growth", async (options, root, resources) =>
        {
            QuestStagePolicyTests.RunResources(resources);
            QuestSceneTests.RunStageBudgets(resources);
            QuestStageRepositoryTests.Run(resources);
            await QuestCompletionPublicationTests.RunStageAsync(resources);
            await QuestLifecycleTcpTests.RunStageAsync(options,root,resources);
        }),
        ("quest-catalog-resources", (_, _, resources) => { QuestCatalogTests.Run(resources.Archive); return Task.CompletedTask; }),
        ("quest-live-progress", QuestLifecycleTcpTests.RunLiveProgressAsync),
        ("settings-snapshot-rules", (_, _, _) => { ClientSettingsSnapshotsTests.Run(); return Task.CompletedTask; }),
        ("equipment-power-rules", (_, _, _) => { EquipmentPowerScoreTests.RunCore(); return Task.CompletedTask; }),
        ("frame-crc-rules", (_, _, _) => { FrameCrcTests.Run(); return Task.CompletedTask; }),
        ("chat-rate-rules", (_, _, _) => { ChatServiceTests.RunRateRules(); return Task.CompletedTask; }),
        ("pcroom-timepoint-rules", (_, _, resources) =>
        {
            PcRoomTimePointResourceTests.RunCore();
            PcRoomTimePointResourceTests.Run(resources.Archive, resources.ItemResources.Items);
            PcRoomTimePointStoreTests.Run();
            PcRoomTimePointWireTests.RunCore();
            PcRoomTimePointClockTests.RunCore();
            return Task.CompletedTask;
        }),
        ("pcroom-timepoint", PcRoomTimePointTcpTests.RunAsync),
        ("endless-adventure", async (_, _, resources) =>
        {
            Inventory.AccountMaterialTests.RunCalendarCore();
            DungeonSettlementTests.RunEndlessAdventureCore();
            QuestCycleContinuationTests.RunCore();
            DungeonSettlementTests.RunEndlessAdventureResources(resources);
            await ActivityCalendarItemTests.RunAsync(resources);
        }),
        ("endless-adventure-tcp", FormalDungeonTcpTests.RunEndlessAdventureAsync),
        ("endless-adventure-flow", (options, root, resources) => FormalDungeonTcpTests.RunFatigueAccelerationExperienceAsync(options, root, resources, true)),
        ("commands", (options, root, _) => CommandLineTcpTests.RunAsync(options, root)),
        ("startup", (options, root, _) => StartupTcpTests.RunAsync(options, root)),
        ("packet-capture", async (options, root, _) =>
        {
            await PacketCaptureTests.RunAsync();
            await PacketCaptureTcpTests.RunAsync(options, root);
        }),
        ("packet-http", PacketCaptureTcpTests.RunHttpAsync),
        ("town", TownProtocolTcpTests.RunAsync),
        ("raid-npc-travel", RaidChannelLandingTcpTests.RunNpcTravelAsync),
        ("party-dungeon", PartyDungeonTcpTests.RunAsync),
        ("party-reinvite", PartyDungeonTcpTests.RunReinviteAsync),
        ("helper-hell-rotation", PartyDungeonTcpTests.RunHelperHellAsync),
        ("guild-dungeon-party", PartyDungeonTcpTests.RunGuildPartyBuffAsync),
        ("adventurer-benefits", PartyDungeonTcpTests.RunAdventurerBenefitsAsync),
        ("monster-battle-level", FormalDungeonTcpTests.RunBattleLevelsAsync),
        ("monster-ai", FormalDungeonTcpTests.RunMonsterAiAsync),
        ("dungeon-tournament", FormalDungeonTcpTests.RunTournamentAsync),
        ("party-dungeon-modes", PartyDungeonTcpTests.RunQuestAndHellAsync),
        ("social", SocialTcpTests.RunAsync),
        ("trade", TradeTcpTests.RunAsync),
        ("marriage", MarriageTcpTests.RunAsync),
        ("marriage-wedding", MarriageWeddingTcpTests.RunAsync),
        ("marriage-home", MarriageHomeTcpTests.RunAsync),
        ("marriage-channel", RaidChannelLandingTcpTests.RunMarriageAsync),
        ("marriage-dungeon", PartyDungeonTcpTests.RunMarriageAsync),
        ("tutorial", TutorialTcpTests.RunAsync),
        ("channel-entry", ChannelEntryTcpTests.RunAsync),
        ("strongway2019", Strongway2019TcpTests.RunAsync),
        ("strongway2019-matching", Strongway2019MatchingTcpTests.RunAsync),
        ("strongway2019-npc", Strongway2019NpcTests.RunAsync),
        ("tag-evildom", TagEvildomTcpTests.RunAsync),
        ("imperial-arena", ImperialArenaTcpTests.RunAsync),
        ("evildom-war", EvildomWarTcpTests.RunAsync),
        ("evildom-war-challenge", EvildomWarChallengeTcpTests.RunAsync),
        ("quest-lifecycle", QuestLifecycleTcpTests.RunAsync),
        ("quest-extras", QuestLifecycleTcpTests.RunExtrasAsync),
        ("quest-chains", QuestLifecycleTcpTests.RunChainsAsync),
        ("quest-chain-settlement", QuestLifecycleTcpTests.RunChainSettlementAsync),
        ("quest-metro", QuestLifecycleTcpTests.RunMetroAsync),
        ("quest-auto-daily", MetroQuestEntryTcpTests.RunAutoDailyAsync),
        ("class-change-rules", (_, _, resources) =>
        {
            ClassChangeTests.RunResources(resources);
            return Task.CompletedTask;
        }),
        ("class-change", ClassChangeTcpTests.RunAsync),
        ("growup-change-rules", (_, _, resources) =>
        {
            GrowUpChangeTests.RunResources(resources);
            return Task.CompletedTask;
        }),
        ("growup-change", GrowUpChangeTcpTests.RunAsync),
        ("stadium-quest", MetroQuestEntryTcpTests.RunStadiumAsync),
        ("titles", TitleTcpTests.RunAsync),
        ("collectbox-rules", (_, _, resources) =>
        {
            CollectBoxTests.RunCore();
            CollectBoxTests.RunResources(resources.Towns, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("collectbox", CollectBoxTcpTests.RunAsync),
        ("epic-collection", CollectBoxTests.RunEpicAsync),
        ("epic-production", EpicProductionTcpTests.RunAsync),
        ("epic-production-rules", (_, _, resources) =>
        {
            EpicProductionTests.RunResources(resources.Archive,resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("clear-avatar", ClearAvatarTcpTests.RunAsync),
        ("adventure", AdventureCoreTcpTests.RunAsync),
        ("adventure-gm", AdventureGmTcpTests.RunAsync),
        ("adventure-names", AdventureNameTcpTests.RunAsync),
        ("adventure-representatives", AdventureRepresentativeTcpTests.RunAsync),
        ("adventure-expeditions", AdventureExpeditionTcpTests.RunAsync),
        ("adventure-shop", AdventureShopTcpTests.RunAsync),
        ("adventure-capsules", AdventureCapsuleTcpTests.RunAsync),
        ("adventure-weekly", AdventureWeeklyTcpTests.RunAsync),
        ("selection-contents", SelectionContentsTcpTests.RunAsync),
        ("quest-gold-mail", QuestGoldMailTcpTests.RunAsync),
        ("quest-cash-reward", QuestCashRewardTcpTests.RunAsync),
        ("quest-anton-unlock", QuestAntonUnlockTcpTests.RunAsync),
        ("quest-pet-reward", QuestPetRewardTcpTests.RunAsync),
        ("quest-eligibility-mail", QuestEligibilityMailTcpTests.RunAsync),
        ("quest-account-sync", QuestAccountSynchronizationTcpTests.RunAsync),
        ("quest-hell-challenge", QuestHellChallengeTcpTests.RunAsync),
        ("quest-continuation", QuestLifecycleTcpTests.RunContinuationAsync),
        ("story-digest", StoryDigestTcpTests.RunAsync),
        ("quest-manual-skip", async (_, _, resources) =>
        {
            QuestQuickClearPlanTests.Run(resources.Archive,resources.Quests);
            QuestQuickClearRepositoryTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources);
            await QuestManualSkipTests.RunAsync(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Learning);
        }),
        ("quest-question-state", (_, _, resources) =>
        {
            QuestProtocolTests.Run();
            QuestOrdinaryCompletionTests.RunQuestionState(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Learning);
            QuestFactionSelectionTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Learning);
            return Task.CompletedTask;
        }),
        ("quest-ticket", (_, _, resources) => QuestTicketTests.RunAsync(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Learning)),
        ("levelup-ticket", LevelUpTicketTcpTests.RunAsync),
        ("levelup-ticket-rules", (_, _, resources) =>
        {
            LevelUpTicketTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Learning);
            return Task.CompletedTask;
        }),
        ("levelup-table-rules", (_, _, resources) =>
        {
            LevelUpByTableTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Learning,resources.Quests);
            return Task.CompletedTask;
        }),
        ("experience-consumable", ExperienceConsumableTcpTests.RunAsync),
        ("legacy-status", LegacyStatusConsumableTcpTests.RunAsync),
        ("legacy-status-rules", (_, _, resources) =>
        {
            LegacyStatusConsumableTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Learning);
            return Task.CompletedTask;
        }),
        ("action-consumables", ActionConsumableTcpTests.RunAsync),
        ("dungeon-incount-ticket", DungeonIncountTicketTcpTests.RunAsync),
        ("stackable-actions", (_, _, resources) =>
        {
            StackableActionTests.RunResources(resources.Archive, resources.ItemResources.Items);
            return Task.CompletedTask;
        }),
        ("permanent-growth", PermanentGrowthTcpTests.RunAsync),
        ("experience-consumable-rules", (_, _, resources) =>
        {
            ExperienceConsumableTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Learning);
            return Task.CompletedTask;
        }),
        ("quest-specified-ticket", (_, _, resources) => QuestSpecifiedTicketTests.RunAsync(resources.Towns,resources.Archive,
            resources.Characters,resources.ItemResources,resources.Quests,resources.Learning)),
        ("quest-awakening-ticket", (_, _, resources) => QuestAwakeningTicketTests.RunAsync(resources.Towns,resources.Archive,
            resources.Characters,resources.ItemResources,resources.Quests,resources.Learning)),
        ("quest-play-only", (_, _, resources) => QuestPlayOnlyTests.RunAsync(resources.Towns,resources.Archive,
            resources.Characters,resources.ItemResources,resources.Quests,resources.Learning)),
        ("quest-auto-meet", (_, _, resources) => QuestAutoMeetTests.RunAsync(resources.Towns,resources.Archive,
            resources.Characters,resources.ItemResources,resources.Quests,resources.Learning)),
        ("quest-npc-mapping", (_, _, resources) =>
        {
            QuestNpcMappingTests.RunCore();
            QuestNpcMappingTests.RunResources(resources.Towns,resources.Quests);
            return Task.CompletedTask;
        }),
        ("quest-range-recovery", async (options, root, resources) =>
        {
            QuestTownSceneTests.RunSmanyRangeRecovery(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            await QuestRangeRecoveryTcpTests.RunAsync(options,root,resources);
        }),
        ("quest-hidden", (_, _, resources) => QuestHiddenEntryTests.RunAsync(resources.Towns,resources.Archive,
            resources.Characters,resources.ItemResources,resources.Quests,resources.Learning)),
        ("quest-replay", (_, _, resources) => QuestReplayPublicationTests.RunAsync(resources.Archive,
            resources.Characters,resources.ItemResources,resources.Learning)),
        ("quest-initialization", (_, _, resources) =>
        {
            QuestDungeonClearProgressTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources);
            QuestDungeonClearProgressTests.RunInitialization(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources);
            return Task.CompletedTask;
        }),
        // 原 dungeon-story-events 拆为互不共享状态的四段，可并行；旧名保留为别名。
        ("story-cinematic", async (options, root, resources) =>
        {
            QuestCinematicSettlementTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            QuestAdventureSettlementTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            await FormalDungeonTcpTests.RunTrainQuestAsync(options,root,resources);
        }),
        ("quest-mainline", (_, _, resources) =>
        {
            QuestMainlineTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            return Task.CompletedTask;
        }),
        ("story-scenes", (_, _, resources) =>
        {
            QuestSceneTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            return Task.CompletedTask;
        }),
        ("story-quest-entry", (_, _, resources) =>
        {
            MiddleQuestEntryTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            MetroQuestEntryCoverageTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            HarlemQuestEntryTests.Run(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources,resources.Quests,resources.Learning);
            return Task.CompletedTask;
        }),
        ("story-publication", (_, _, resources) => DungeonStoryEventPublicationTests.RunAsync(resources.Towns,resources.Archive,
            resources.Characters,resources.ItemResources,resources.Learning)),
        ("quest-core-rewards", async (_, _, resources) =>
        {
            await QuestCompletionPublicationTests.RunRewardSlotsAsync(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            ImageCommunicationTests.RunResources(resources.Towns, resources.Archive, resources.Characters,
                resources.ItemResources, resources.Quests, resources.Learning);
            QuestLifecycleTests.Run(resources.Towns, resources.ItemResources);
            QuestOrdinaryCompletionTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Quests);
            QuestCascadeCompletionTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            QuestCharacterRewardTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            QuestTpRewardTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Quests, resources.Learning);
            QuestThresholdRelationTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            await QuestCorePublicationTests.RunAsync(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Quests, resources.Learning);
        }),
        ("retired-dungeon-entry", (_, _, resources) => DungeonRetiredEntryTests.RunAsync(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources)),
        ("dungeon-probe", DungeonProbeTcpTests.RunAsync),
        ("experience-bonuses", FormalDungeonTcpTests.RunExperienceBonusesAsync),
        ("hosted-dungeon-eligibility", HostedDungeonEligibilityTcpTests.RunAsync),
        ("formal-dungeon", FormalDungeonTcpTests.RunAsync),
        ("dungeon-equipment-moves", FormalDungeonTcpTests.RunEquipmentMovesAsync),
        ("contaminated-timegate", FormalDungeonTcpTests.RunContaminatedTimegateAsync),
        ("dungeon-growth", async (_, _, resources) =>
        {
            DungeonGrowthRepositoryTests.Run(resources.Towns, resources.Archive, resources.Characters);
            await FormalDungeonSessionTests.RunAsync(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
        }),
        ("grief-tower", FormalDungeonTcpTests.RunGriefAsync),
        ("durability", FormalDungeonTcpTests.RunDurabilityAsync),
        ("dungeon-training", FormalDungeonTcpTests.RunTrainingAsync),
        ("class-experience", FormalDungeonTcpTests.RunClassExperienceAsync),
        ("dungeon-practice", FormalDungeonTcpTests.RunPracticeAsync),
        ("dungeon-revive", FormalDungeonTcpTests.RunReviveAsync),
        ("dungeon-altars", FormalDungeonTcpTests.RunAltarsAsync),
        ("altar-seeking-entry", FormalDungeonTcpTests.RunAltarSeekingEntryAsync),
        ("lost-land", async (options, root, resources) =>
        {
            LostLandCrystalDropTests.RunResources(resources.ItemResources.Items);
            await FormalDungeonTcpTests.RunLostLandAsync(options, root, resources);
        }),
        ("dungeon-enter-count", FormalDungeonTcpTests.RunEnterCountsAsync),
        ("dungeon-incount-retry", FormalDungeonTcpTests.RunIncountRetryAsync),
        ("daybreak-entry", FormalDungeonTcpTests.RunDaybreakAsync),
        ("dungeon-despair", FormalDungeonTcpTests.RunDespairAsync),
        ("dungeon-dazzlement", FormalDungeonTcpTests.RunDazzlementAsync),
        ("dungeon-card-delay", FormalDungeonTcpTests.RunDelayedCardDeliveryAsync),
        ("hero-tomb-entry", FormalDungeonTcpTests.RunHeroTombAsync),
        ("assault-result-menu", FormalDungeonTcpTests.RunAssaultResultMenuAsync),
        ("assault-hunt-quest", (_, _, resources) =>
        {
            AssaultHuntQuestTests.RunResources(resources.Archive, resources.Quests);
            AssaultHuntQuestTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources,
                resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("operation-hope", FormalDungeonTcpTests.RunOperationHopeAsync),
        ("otherverse-drop-rules", (_, _, resources) => { OtherverseAncientTests.RunDropRegression(resources.Archive, resources.ItemResources); return Task.CompletedTask; }),
        ("otherverse-ancient", FormalDungeonTcpTests.RunOtherverseAncientAsync),
        ("party-otherverse-ancient", PartyDungeonTcpTests.RunOtherverseAncientAsync),
        ("special-normal-entry", FormalDungeonTcpTests.RunSpecialNormalAsync),
        ("dungeon-entry-plan", (_, _, resources) =>
        {
            QuestReplayTests.RunCore();
            DungeonEntryPlanTests.Run(resources.Archive);
            DisasterDungeonTests.RunCore();
            DisasterDungeonTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources,
                resources.Quests, resources.Learning);
            DungeonEntryCostTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources,
                resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("dungeon-entry-cost", (_, _, resources) =>
        {
            DungeonEntryCostTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources,
                resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("rift-daily-rules", (_, _, _) =>
        {
            RiftDailyPacketTests.Run();
            ParticularHellPartyTests.Run();
            WorldMapHoverTests.Run();
            return Task.CompletedTask;
        }),
        ("particular-hell-entry", (_, _, resources) =>
        {
            RiftDailyPacketTests.RunResources(resources.Archive);
            ParticularHellEntryTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources,
                resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("particular-hell-socket", FormalDungeonTcpTests.RunParticularHellAsync),
        ("alternative-hell-tickets", (_, _, resources) =>
        {
            HellPartyEntryTests.RunCore();
            DungeonEntryCostTests.RunCore();
            HellPartyEntryTests.RunOrdinaryPass(resources.Towns, resources.Archive, resources.Characters,
                resources.ItemResources, resources.Quests, resources.Learning);
            ParticularHellEntryTests.Run(resources.Towns, resources.Archive, resources.Characters,
                resources.ItemResources, resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("alternative-hell-socket", FormalDungeonTcpTests.RunScopedHellPassAsync),
        ("sleepy-hollow-socket", FormalDungeonTcpTests.RunSleepyHollowAsync),
        ("week-dungeon-rewards", (_, _, resources) =>
        {
            WeekDungeonRewardTests.Run(resources);
            return Task.CompletedTask;
        }),
        ("pandemonium-regional-drops", FormalDungeonTcpTests.RunRegionalDropsAsync),
        ("sleepy-hollow-materials", (_, _, resources) =>
        {
            SleepyHollowMaterialDropTests.RunCore();
            SleepyHollowMaterialDropTests.RunResources(resources.Towns, resources.Archive, resources.Characters,
                resources.ItemResources, resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("ekern-cycle", EkernCycleTcpTests.RunAsync),
        ("tayberrs-cards", (_, _, resources) =>
        {
            TayberrsCardRewardTests.RunCore();
            TayberrsCardRewardTests.RunResources(resources.Archive, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("tayberrs-settlement", (_, _, resources) =>
        {
            DungeonSpecificCardRewardsTests.RunTayberrsResources(resources.Towns, resources.Archive, resources.Characters,
                resources.ItemResources, resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("champion-policy", (_, _, resources) =>
        {
            DungeonChampionPolicyTests.RunResources(resources.Archive);
            return Task.CompletedTask;
        }),
        ("epic-road-admission", (_, _, resources) =>
        {
            EpicRoadAdmissionSessionTests.RunResources(resources.Archive, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("dungeon-clear-battle-pass", (_, _, resources) =>
        {
            DungeonSettlementTests.RunBattlePassTayberrsCore();
            DungeonSettlementTests.RunBattlePassFormalClearCore();
            DungeonSettlementTests.RunBattlePassDazzlementClearCore();
            DungeonSettlementTests.RunBattlePassBossRushRewardCore();
            DungeonSettlementTests.RunBattlePassDungeonActivityCore();
            DungeonSettlementTests.RunBattlePassHellCosmoCompletionCore();
            DungeonBattlePassRegression.RunResources(resources);
            HellPartyEntryTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Quests, resources.Learning);
            RiftMaterialDropTests.RunResources(resources);
            DungeonSpecificCardRewardsTests.RunCosmoResources(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Quests, resources.Learning);
            DungeonSpecificCardRewardsTests.RunOrdinarySelectionResources(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Quests, resources.Learning);
            DungeonSpecificCardRewardsTests.RunTayberrsResources(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources, resources.Quests, resources.Learning);
            return Task.CompletedTask;
        }),
        ("dungeon-settlement", async (_, _, resources) =>
        {
            DungeonItemDropCatalogTests.RunCore();
            DungeonDropRuleCatalogTests.RunCore();
            DungeonDropGenerationPlanTests.RunCore();
            DungeonRoomCatalogTests.Run(resources.Archive);
            DungeonMonsterPlanTests.Run(resources.Archive);
            SinglePlayerDungeonRunTests.Run(resources.Archive);
            DungeonSettlementTests.RunResources(resources.Archive);
            TournamentSettlementTests.RunResources(resources.Towns,resources.Archive,resources.Characters,resources.ItemResources);
            GriefTowerClearTests.RunResources(resources.Archive,resources.ItemResources.Items,resources.ItemResources.EpicPieces);
            DungeonSettlementTests.RunAdventureResources(resources.Archive);
            DungeonSettlementTests.RunProficiencyResources(resources.Archive);
            DungeonSettlementSessionTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            HarlemMaterialDropTests.RunResources(resources.Towns, resources.Archive, resources.Characters,
                resources.ItemResources, resources.Quests, resources.Learning);
            await FormalDungeonPublicationTests.RunAsync(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
        }),
        ("dungeon-settlement-session", (_, _, resources) =>
        {
            DungeonSettlementSessionTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("dungeon-best-clear-time", async (options, root, resources) =>
        {
            DungeonBestClearTimeTests.RunCore();
            SessionPlanningTests.Deletion();
            DungeonBestClearTimeTests.RunSessionAndStorage(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            await DungeonBestClearTimeTests.RunSoloTcpAsync(options, root, resources);
            await DungeonBestClearTimeTests.RunPartyTcpAsync(options, root, resources);
        }),
        ("dungeon-drop-storage", (_, _, resources) =>
        {
            EquipmentAmplificationDropTests.RunResources(resources.ItemResources);
            DungeonDropCollectionRepositoryTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("dungeon-passive-items", FormalDungeonTcpTests.RunPassiveAsync),
        ("dungeon-pickup-slots", FormalDungeonTcpTests.RunPickupSlotsAsync),
        ("jobs", TownProtocolTcpTests.JobsAsync),
        ("inventory", async (options, root, resources) =>
        {
            Inventory.InventorySelfTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            await InventoryTcpTests.RunAsync(options, root, resources);
        }),
        ("talisman", TalismanTcpTests.RunAsync),
        ("consumable-use", ConsumableUseTcpTests.RunAsync),
        ("consumable-effects", ConsumableUseTcpTests.RunEffectsAsync),
        ("treasure-hunter-potions", ConsumableUseTcpTests.RunTreasureHunterAsync),
        ("consumable-disguise", ConsumableUseTcpTests.RunDisguiseAsync),
        ("consumable-random-disguise", ConsumableUseTcpTests.RunRandomDisguiseAsync),
        ("teleport", TeleportTcpTests.RunAsync),
        ("teleport-privilege", PrivilegeTeleportTcpTests.RunAsync),
        ("solo-party", SoloPartyTcpTests.RunAsync),
        ("pvp-training", PvpTrainingTcpTests.RunAsync),
        ("steel-learning", SteelLearningTcpTests.RunAsync),
        ("pvp-arena", PvpArenaTcpTests.RunAsync),
        ("pvp-private-character", PvpPrivateCharacterTcpTests.RunAsync),
        ("consumable-use-rules", (_, _, resources) =>
        {
            ConsumableUseTests.RunResources(resources.ItemResources);
            ConsumableUseSessionTests.Run(resources.Towns, resources.Characters, resources.Archive);
            ConsumableUseSessionTests.RunPortableCargo(resources.Towns, resources.Characters, resources.Archive, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("various-buff-rules", (_, root, resources) =>
        {
            VariousBuffAssociationTests.RunCore();
            VariousBuffAssociationTests.RunResources(resources.ItemResources);
            DungeonEpicDropBuffTests.RunCore();
            DungeonDropGenerationPlanTests.RunCore();
            DungeonDropControlTests.RunCore();
            DatabaseSchemaTests.VariousBuffUpgrade(root);
            return Task.CompletedTask;
        }),
        ("inventory-persistence", (_, _, resources) =>
        {
            Inventory.InventoryCommitTests.Run(resources.Towns, resources.Characters, resources.ItemResources);
            DungeonDropCollectionRepositoryTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            DatabaseSchemaTests.Run();
            return Task.CompletedTask;
        }),
        ("resource-survey", (_, _, resources) =>
        {
            DungeonResourceSurveyTests.RunResources(resources.Archive);
            return Task.CompletedTask;
        }),
        ("skills", async (options, root, resources) =>
        {
            SkillPointLedgerTests.Run(resources.Towns, resources.Archive, resources.Characters);
            await SkillProtocolTcpTests.RunAsync(options, root, resources);
            await SkillExtendedTcpTests.RunAsync(options, root, resources);
        }),
        ("skill-switch-inventory", SkillSwitchInventoryTcpTests.RunAsync),
        ("skill-slots", SkillQuickSlotsTcpTests.RunAsync),
        ("skill-material", SkillMaterialTcpTests.RunAsync),
        ("gm-progress", CharacterProgressTcpTests.RunAsync),
        ("gm-debug", FormalDungeonTcpTests.RunDebugAsync),
        ("gm-fatigue-global", FormalDungeonTcpTests.RunFatigueScopeAsync),
        ("special-containers", SpecialContainerTcpTests.RunAsync),
        ("guild-medals", GuildMedalTcpTests.RunAsync),
        ("guild-directory", GuildDirectoryTcpTests.RunAsync),
        ("guild-panel", GuildPanelTcpTests.RunAsync),
        ("guild-management", GuildManagementTcpTests.RunAsync),
        ("guild-applications", GuildApplicationTcpTests.RunAsync),
        ("guild-governance", GuildGovernanceTcpTests.RunAsync),
        ("guild-cargo", GuildCargoTcpTests.RunAsync),
        ("guild-economy", GuildEconomyTcpTests.RunAsync),
        ("guild-appearance", GuildAppearanceTcpTests.RunAsync),
        ("guild-npc-benefits", GuildNpcBenefitTcpTests.RunAsync),
        ("guild-contribution", GuildContributionTcpTests.RunAsync),
        ("guild-teleport", GuildTeleportTcpTests.RunAsync),
        ("guild-permit", GuildPermitTcpTests.RunAsync),
        ("guild-permit-sequential", GuildPermitSequentialTcpTests.RunAsync),
        ("currency", CurrencyTcpTests.RunAsync),
        ("currency-rules", (_, _, resources) =>
        {
            Inventory.CurrencyTests.Run(resources.Towns, resources.Characters, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("mileage", MileageTcpTests.RunAsync),
        ("mileage-shop", MileageShopTcpTests.RunAsync),
        ("token-cera", MailboxTcpTests.RunTokenCeraAsync),
        ("cargo", CargoTcpTests.RunAsync),
        ("cargo-purchase", CargoPurchaseTcpTests.RunAsync),
        ("shop", ShopTcpTests.RunAsync),
        ("common-exchange-vouchers", ShopTcpTests.RunCommonExchangeVouchersAsync),
        ("anton-entry-material", ShopTcpTests.RunAntonEntryMaterialAsync),
        ("cash-shop", CashShopTcpTests.RunAsync),
        ("privilege-service", CashShopTcpTests.PrivilegeAsync),
        ("battle-pass-skill-material", async (_, _, resources) =>
        {
            global::DfoServer.BattlePassSkillMaterialTests.Run(resources);
            await global::DfoServer.BattlePassSkillMaterialHandlerTests.RunAsync(resources);
        }),
        ("battle-pass", async (_, _, resources) =>
        {
            await global::DfoServer.TownTravelPublicationTests.RunServerEventPublicationAsync(resources);
            await global::DfoServer.BattlePassRewardTests.RunRewardSuccessPublicationAsync(resources);
            await global::DfoServer.BattlePassRewardTests.RunClaimAllOverflowPublicationAsync(resources);
            await global::DfoServer.BattlePassRewardTests.RunMissionSuccessPublicationAsync(resources);
            await global::DfoServer.BattlePassRewardTests.RunMissionPublicationBusyAsync(resources);
            await global::DfoServer.BattlePassRaidRecipientFailureTests.RunAsync(resources);
            await global::DfoServer.BattlePassNpcMaterialBusyBoundary.RunAsync(resources);
            await global::DfoServer.BattlePassMailBusyBoundary.RunAsync(resources);
            global::DfoServer.BattlePassUndefeatedSongMailResourceTests.Run(resources);
            global::DfoServer.BattlePassUndefeatedSongRaidResourceTests.Run(resources);
            global::DfoServer.BattlePassUndefeatedSongBoosterResourceTests.Run(resources);
            global::DfoServer.BattlePassSongRaidRecoveryTransactionTests.Run(resources);
            await global::DfoServer.BattlePassMissionGuildPublicationRace.RunCandidateAsync(resources);
            await global::DfoServer.BattlePassMissionGuildPublicationRace.RunReadyCandidateAsync(resources);
            await global::DfoServer.BattlePassMissionGuildPublicationRace.RunCertificateCandidateAsync(resources);
            await global::DfoServer.BattlePassMissionGuildPublicationRace.RunRewardCandidateAsync(resources);
            await global::DfoServer.BattlePassGuildPostOrderingRace.RunCandidateAsync(resources);
            await global::DfoServer.BattlePassGuildPostOrderingRace.RunNextDayCandidateAsync(resources);
        }),
        ("cash-shop-promotions", CashShopTcpTests.PromotionsAsync),
        ("cash-shop-promotion-mail-rules", (_, _, _) =>
        {
            Inventory.CashShopPromotionSessionTests.RunCore();
              Inventory.CashShopPromotionPersistenceTests.RunCore();
              Inventory.CashShopPromotionPersistenceTests.RunPageCore();
            return Task.CompletedTask;
        }),
        ("cash-shop-promotion-mail", CashShopPromotionMailTests.RunAsync),
        ("name-tag", NameTagTcpTests.RunAsync),
        ("character-slots", CharacterSlotsTcpTests.RunAsync),
        ("character-rename-card", CharacterRenameCardTcpTests.RunAsync),
        ("devil-contract", DevilContractTcpTests.RunAsync),
        ("devil-quest", (_, _, resources) =>
        {
            QuestDropTests.RunCore();
            QuestDropTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("clear-reward-storage", (_, _, resources) =>
        {
            Strongway2019RewardTests.RunCore();
            Strongway2019RewardTests.RunFullInventoryResources(resources.ItemResources);
            ImperialArenaPersistenceTests.RunResources(resources.Archive);
            DungeonSettlementTests.RunGuildDungeonStorage(resources.Archive);
            return Task.CompletedTask;
        }),
        ("strongway2019-event", (_, _, resources) => { Strongway2019RewardTests.EventClaims(); Strongway2019RewardTests.EventResources(resources.Archive, resources.ItemResources); return Task.CompletedTask; }),
        ("database-schema", (_, _, _) => { DatabaseSchemaTests.Run(); return Task.CompletedTask; }),
        ("notice-storage", (_, _, _) => { ClientSettingsStoreTests.SeenNoticeStorage(); return Task.CompletedTask; }),
        ("notice", SeenNoticeTcpTests.RunAsync),
        ("settings-storage", (_, _, _) => { ClientSettingsStoreTests.Run(); return Task.CompletedTask; }),
        ("epic-wish-storage", (_, _, _) => { EpicWishTests.RunCore(); return Task.CompletedTask; }),
        ("epic-wish", EpicWishTcpTests.RunAsync),
        ("cera-package", CeraPackageTcpTests.RunAsync),
        ("premium-contract", PremiumContractTcpTests.RunAsync),
        ("premium-login", PremiumContractTcpTests.RunLoginBannersAsync),
        ("premium-contract-rules", (_, _, _) =>
        {
            PremiumContractTests.RunCore();
            DungeonSettlementProtocolTests.MembershipPackets();
            return Task.CompletedTask;
        }),
        ("growth-cube-contract", GrowthCubeContractTcpTests.RunAsync),
        ("enchantment", EnchantmentTcpTests.RunAsync),
        ("enhancement", EnhancementTcpTests.RunAsync),
        ("equipment-upgrade-announcements", EquipmentUpgradeAnnouncementTcpTests.RunAsync),
        ("amplification-options", AmplificationTcpTests.RunAsync),
        ("amplification-upgrade", AmplifyUpgradeTcpTests.RunAsync),
        ("pumpkinball-amplifier", PumpkinballAmplifierTcpTests.RunAsync),
        ("creature-egg", CreatureEggTcpTests.RunAsync),
        ("creature-seal", CreatureSealTcpTests.RunAsync),
        ("creature-skin", CreatureSkinTcpTests.RunAsync),
        ("aura-skin", AuraSkinTcpTests.RunAsync),
        ("inventory-expansion", InventoryExpansionTcpTests.RunAsync),
        ("aura-action", AuraActionTcpTests.RunAsync),
        ("avatar-capacity", AvatarCapacityTcpTests.RunAsync),
        // 此专项也由avatar-package调用；独立工作目录避免同次全组选中时重用角色/数据库。
        ("gift-selection-tcp", (options, root, resources) =>
            AvatarPackageTcpTests.RunObservedSelectionsAsync(options, Path.Combine(root, "gift-selection-tcp"), resources)),
        ("sea-rage-weapon-gift", (options, root, resources) =>
            AvatarPackageTcpTests.RunSeaRageWeaponSelectionAsync(options, Path.Combine(root, "sea-rage-weapon-gift"), resources)),
        ("similar-gift-type", (options, root, resources) =>
            AvatarPackageTcpTests.RunSimilarGiftTypeAsync(options, Path.Combine(root, "similar-gift-type"), resources)),
        ("gift-selection-resources", (options, root, resources) =>
        {
            Inventory.AvatarPackageTests.RunResources(resources.Towns, resources.ItemResources, resources.ItemResources.AvatarPackages);
            Inventory.BoosterSelectionTests.Run(resources.Towns, resources.Characters, resources.ItemResources);
            Inventory.BoosterCreatureTests.RunResources(resources.Towns, resources.ItemResources);
            return Task.CompletedTask;
        }),
        ("creature-system", CreatureSystemTcpTests.RunAsync),
        ("creature-transport", CreatureTransportTcpTests.RunAsync),
        ("equipment-transfer-seal", EquipmentTransferSealTcpTests.RunAsync),
        ("creature-change", CreatureChangeTcpTests.RunAsync),
        ("item-change", ItemChangeTcpTests.RunAsync),
        ("creature-group", CreatureGroupTcpTests.RunAsync),
        ("creature-dungeon", FormalDungeonTcpTests.RunCreatureAsync),
        ("avatar-package", (options, root, resources) => AvatarPackageTcpTests.RunAsync(options, root, resources, resources.ItemResources.AvatarPackages)),
        ("battle-outfits", AvatarPackageTcpTests.RunBattleOutfitsAsync),
        ("emblem-compound", EmblemCompoundTcpTests.RunAsync),
        ("monster-card-bind", MonsterCardBindTcpTests.RunAsync),
        ("monster-card-upgrade", MonsterCardUpgradeTcpTests.RunAsync),
        ("guild-compound", GuildCompoundTcpTests.RunAsync),
        ("equipment-emblem", EquipmentEmblemTcpTests.RunAsync),
        ("avatar-compound", AvatarCompoundTcpTests.RunAsync),
        ("avatar-dye", AvatarDyeTcpTests.RunAsync),
        ("avatar-ability-change", AvatarAbilityChangeTcpTests.RunAsync),
        ("avatar-socket", AvatarSocketTcpTests.RunAsync),
        ("avatar-emblem", AvatarEmblemTcpTests.RunAsync),
        ("mailbox", MailboxTcpTests.RunAsync),
        ("gm-assets", DevelopmentAssetTcpTests.RunAsync),
        ("recharge-web", RechargeWebTcpTests.RunAsync),
        ("repair", RepairTcpTests.RunAsync),
        ("random-option", RandomOptionTcpTests.RunAsync),
        ("equipment-quality", EquipmentQualityTcpTests.RunAsync),
        ("texture-change", TextureChangeTcpTests.RunAsync),
        ("equipment-upgrade", EquipmentUpgradeTcpTests.RunAsync),
        ("echon-equipment", EchonEquipmentTcpTests.RunAsync),
        ("equipment-transmission", EquipmentTransmissionTcpTests.RunAsync),
        ("equipment-effect", EquipmentEffectTcpTests.RunAsync),
        ("weapon-skin", WeaponSkinTcpTests.RunAsync),
        ("emoticon", EmoticonTcpTests.RunAsync),
        ("skin-recent", SkinRecentTcpTests.RunAsync),
        ("refinement", RefinementTcpTests.RunAsync),
        ("refinement-tickets", RefinementTicketTcpTests.RunAsync),
        ("disjoint", DisjointTcpTests.RunAsync),
        ("expert-job-learning", ExpertJobLearningTcpTests.RunAsync),
        ("expert-job-actions", ExpertJobActionTcpTests.RunAsync),
        ("expert-job-trade", ExpertJobTradeTcpTests.RunAsync),
        ("avatar-disjoint", AvatarDisjointTcpTests.RunAsync),
        ("avatar-preset", AvatarPresetTcpTests.RunAsync),
        ("npc-favor", NpcFavorTcpTests.RunAsync),
        ("fatigue-daily", FatigueDailyResetTcpTests.RunAsync),
        ("item-daily-expire", ItemDailyExpireTcpTests.RunAsync),
        ("epic-book", EpicBookTcpTests.RunAsync),
        ("epic-piece-drops", FormalDungeonTcpTests.RunEpicPiecesAsync),
        ("secret-shop", FormalDungeonTcpTests.RunSecretShopAsync),
        ("material-exchange", MaterialExchangeTcpTests.RunAsync),
        ("reward-epic-exchange", RewardEpicExchangeTcpTests.RunAsync),
        ("recipe-craft", RecipeCraftTcpTests.RunAsync),
        ("upgrade-chronicle", UpgradeChronicleTcpTests.RunAsync),
        ("chronicle-enchant", ChronicleEnchantTcpTests.RunAsync),
        ("daily-retained-booster", DailyRetainedBoosterTcpTests.RunAsync),
        ("booster", BoosterTcpTests.RunAsync),
        ("magic-box", MagicBoxTcpTests.RunAsync),
        ("lottery", LotteryTcpTests.RunAsync),
        ("vending", VendingTcpTests.RunAsync),
        ("rune-box", RuneBoxTcpTests.RunAsync),
        ("limit-cube", LimitCubeTcpTests.RunAsync),
        ("independent-attribute-pairs", (_, _, resources) =>
        {
            Inventory.IndependentAttributePairTests.RunCore();
            Inventory.IndependentAttributePairTests.RunResources(resources.ItemResources);
            return Task.CompletedTask;
        }),
        // 无资源解析规则独立检查；完整礼包资源用例仍由gift-selection-resources负责。
        ("booster-selection-rules", (_, _, _) =>
        {
            Inventory.BoosterSelectionTests.RunCore();
            return Task.CompletedTask;
        }),
        ("booster-selection", BoosterSelectionTcpTests.RunAsync),
        ("returning-adventurer-items", ReturningAdventurerItemTcpTests.RunAsync),
        ("booster-equipment", BoosterEquipmentTcpTests.RunAsync),
        ("authentication", AuthenticationTcpTests.RunAsync),
        ("native-login", NativeLoginTcpTests.RunAsync),
        ("native-channel", NativeChannelTcpTests.RunAsync),
        ("native-transport-rules", async (_, _, _) =>
        {
            await NativeFrameTests.RunAsync();
            await NativeChannelTests.RunAsync();
        }),
        ("settings", ClientSettingsTcpTests.RunAsync),
        ("keepalive", KeepaliveTcpTests.RunAsync),
        ("emotion", EmotionTcpTests.RunAsync),
        ("chat", ChatTcpTests.RunAsync),
        ("chat-emoticon", ChatEmoticonTcpTests.RunAsync),
        ("packet-compatibility", (_, _, resources) => { PacketCompatibilityTests.Run(resources.Characters); return Task.CompletedTask; }),
        ("luke-scene-namespace", LukeSceneNamespaceTcpTests.RunAsync),
        ("raid-create", RaidCreateTcpTests.RunAsync),
        ("anton-raid", AntonRaidTcpTests.RunAsync),
        ("anton-raid-rejoin", AntonRaidRejoinTcpTests.RunAsync),
        ("anton-raid-rejoin-recover", AntonRaidRejoinTcpTests.RunRecoverAsync),
        ("anton-raid-rejoin-client-notify", AntonRaidRejoinTcpTests.RunClientNotifyGapAsync),
        ("anton-tcp-probe", AntonRaidTcpTests.RunProbeAsync),
        ("anton-raid-gap", AntonRaidGapTcpTests.RunAsync),
        ("anton-raid-phase1", AntonRaidGapTcpTests.RunPhaseOneAsync),
        ("anton-raid-card600-601", AntonRaidGapTcpTests.RunCard600601Async),
        ("anton-raid-reward-timeout", AntonRaidGapTcpTests.RunRewardTimeoutAsync),
        ("raid-start-minimum", AntonRaidTcpTests.RunMinimumAsync),
        ("luke-raid", LukeRaidTcpTests.RunAsync),
        ("luke-symbol103-handler", LukeSymbol103HandlerTests.RunAsync),
        ("luke-raid-original-gate", LukeRaidTcpTests.RunOriginalRuleGateAsync),
        ("luke-raid-start", LukeRaidStartTcpTests.RunAsync),
        ("luke-raid-run", LukeRaidStartTcpTests.RunDungeonsAsync),
        ("luke-raid-energy-objects", LukeRaidStartTcpTests.RunEnergyObjectsAsync),
        ("luke-raid-disconnect-candidates", LukeRaidStartTcpTests.RunDisconnectCandidatesAsync),
        ("luke-raid-facilities", LukeRaidStartTcpTests.RunFacilitiesAsync),
        ("luke-raid-fixed-route", LukeRaidStartTcpTests.RunFixedRouteAsync),
        ("luke-reward-restart", LukeRaidStartTcpTests.RunRewardRestartAsync),
        ("luke-raid-phases", LukeRaidStartTcpTests.RunPhasesAsync),
        ("luke-raid-production", LukeRaidRunTcpTests.ProductionAsync),
        ("luke-raid-recovery", LukeRaidRunTcpTests.RecoveryAsync),
        ("luke-raid-result600", LukeRaidStartTcpTests.RunResourceCompletionAsync),
        ("luke-raid-timers", LukeRaidStartTcpTests.RunTimersAsync),
        ("luke-raid-phase-timeout", LukeRaidStartTcpTests.RunPhaseTimeoutAsync),
        ("raid-channel-type", RaidChannelTypeTcpTests.RunAsync),
        ("raid-channel-landing", RaidChannelLandingTcpTests.RunAsync),
        ("raid-channel-relogin", RaidChannelLandingTcpTests.RunReloginAsync),
        ("raid-channel-events", RaidChannelLandingTcpTests.RunEventsAsync),
        ("special-channel-landing", RaidChannelLandingTcpTests.RunSpecialAsync),
        ("xian-village-door", RaidChannelLandingTcpTests.RunXianDoorAsync),
        ("presence", async (options, root, resources) =>
        {
            await TownPresenceTests.Run(resources.Towns);
            await TownPresenceIndexTests.RunAsync(resources.Towns);
            await TownPresenceTcpTests.RunAsync(options, root, resources);
        }),
        ("gm-events", GmEventTcpTests.RunAsync),
        ("server-event-publication", (_, _, resources) => global::DfoServer.TownTravelPublicationTests.RunServerEventPublicationAsync(resources)),
        ("gm-web-accept", GmWebAcceptTcpTests.RunAsync)
    ];

    // 拆分后的旧组名作为别名，展开为原有全部内容，保持既有命令可用。
    static readonly Dictionary<string, string[]> Aliases = new(StringComparer.Ordinal)
    {
        ["dungeon-story-events"] = ["story-cinematic", "story-scenes", "story-quest-entry", "story-publication"],
        ["quests"] = ["quest-lifecycle", "quest-extras", "quest-chains", "quest-chain-settlement", "quest-metro"]
    };

    public static IEnumerable<string> GroupNames => Groups.Select(group => group.Name).Concat(Aliases.Keys);
    // 自测已有的定向入口和全量普查按需运行，完整 TCP 只执行网络集成。
    static readonly HashSet<string> TargetedOnly = new(StringComparer.Ordinal)
    {
        "independent-attribute-pairs",
        "native-transport-rules",
        "raid-clear-announcements",
        "raid-clear-anton",
        "internal-avatar-display",
        "battle-outfits",
        "sender-batch",
        "premium-contract-rules",
        "premium-login",
        "support-companions",
        "auction-buy-mail",
        "auction-gold-gm",
        "otherverse-drop-rules",
        "week-dungeon-rewards",
        "rift-daily-rules", "particular-hell-entry", "alternative-hell-tickets",
        "tayberrs-settlement",
        "champion-policy",
        "fiendwar-reward-rules",
        "fiendwar-board-rules",
        "fiendwar-facility-rules",
        "fiendwar-neutral-rules",
        "fiendwar-recovery-movie",
        "fiendwar-shared-limits",
        "fiendwar-quota-consumption",
        "settings-snapshot-rules",
        "equipment-power-rules",
        "frame-crc-rules",
        "chat-rate-rules",
        "luke-scene-namespace",
        "luke-symbol103-handler",
        "luke-reward-restart",
        "pcroom-timepoint-rules",
        "class-change-rules",
        "levelup-ticket-rules",
        "levelup-table-rules",
        "experience-consumable-rules",
        "returning-adventurer-items",
        "legacy-status-rules",
        "stackable-actions",
        "item-change",
        "gift-selection-tcp", "gift-selection-resources", "sea-rage-weapon-gift", "similar-gift-type", "dungeon-entry-plan", "assault-hunt-quest", "hosted-dungeon-eligibility", "quest-continuation", "quest-manual-skip", "quest-ticket", "quest-specified-ticket", "quest-awakening-ticket",
        "quest-play-only", "quest-auto-meet", "quest-npc-mapping", "quest-range-recovery", "quest-hidden", "quest-replay", "quest-initialization",
        "story-cinematic", "story-scenes", "story-quest-entry", "story-publication", "quest-core-rewards", "dungeon-settlement",
        "dungeon-best-clear-time",
        "dungeon-drop-storage", "inventory-persistence", "resource-survey", "consumable-use-rules", "various-buff-rules", "dungeon-entry-cost", "dungeon-incount-retry",
        "item-daily-expire", "battle-pass-skill-material", "reward-epic-exchange", "epic-collection"
    };
    internal static IEnumerable<string> DefaultGroupNames => Groups.Select(group => group.Name).Where(name => !TargetedOnly.Contains(name));
    // 同一注册表供执行和机器可读清单使用；不是外部手填组表或覆盖证明。
    internal static string RegistryJson() => JsonSerializer.Serialize(new
    {
        SchemaVersion = 1,
        Purpose = "registration-only",
        Execution = "not-run",
        Runner = TcpTestReceipts.CaptureIdentity().Runner,
        Groups = Groups.Select(group => new
        {
            group.Name,
            Kind = group.Name == "resource-survey" ? "survey" : TargetedOnly.Contains(group.Name) ? "targeted" : "default"
        }).ToArray(),
        DefaultGroups = DefaultGroupNames.ToArray(),
        TargetedGroups = Groups.Where(group => TargetedOnly.Contains(group.Name) && group.Name != "resource-survey").Select(group => group.Name).ToArray(),
        SurveyGroups = Groups.Where(group => group.Name == "resource-survey").Select(group => group.Name).ToArray(),
        Aliases = Aliases.ToDictionary(alias => alias.Key, alias => alias.Value.ToArray(), StringComparer.Ordinal)
    });

    public static bool IsValidSelection(string selection)
    {
        string[] names = selection.Split(',');
        return names.Distinct(StringComparer.Ordinal).Count() == names.Length && names.All(GroupNames.Contains);
    }

    internal static string[] Expand(IEnumerable<string> names) =>
        names.SelectMany(name => Aliases.TryGetValue(name, out var members) ? members : [name]).Distinct(StringComparer.Ordinal).ToArray();

    public static async Task RunAsync(ServerOptions options, string? selection = null)
    {
        if (selection is not null && !IsValidSelection(selection))
            throw new InvalidDataException("未知或重复的 TCP 测试组");
        string[] selected = Expand(selection?.Split(',') ?? DefaultGroupNames);
        // 并行分片子进程：直接写入父轮次分配的目录，由父驱动统一汇总与清理。
        string? shardRoot = Environment.GetEnvironmentVariable(TcpTestShards.ShardRootVariable);
        if (!string.IsNullOrEmpty(shardRoot))
        {
            Environment.SetEnvironmentVariable(TcpTestShards.ShardRootVariable, null);
            string root = Path.GetFullPath(shardRoot);
            Directory.CreateDirectory(root);
            await RunGroupsAsync(options, root, selected);
            return;
        }
        int parallel = Math.Min(TcpTestShards.Parallelism(), selected.Length);
        await TcpTestArtifacts.RunAsync(async root =>
        {
            if (parallel > 1)
                await TcpTestShards.RunAsync(root, selected, parallel, TcpTestTimings.Load(TcpTestArtifacts.Parent));
            else
                await RunGroupsAsync(options, root, selected);
        });
    }

    static async Task RunGroupsAsync(ServerOptions options, string root, string[] selected)
    {
        using var resources = new TcpTestResources(options);
        string runId = Guid.NewGuid().ToString("N");
        var identity = TcpTestReceipts.CaptureIdentity();
        string durable = TcpTestReceipts.DurableDirectory(runId);
        var ordered = Groups.Where(group => selected.Contains(group.Name, StringComparer.Ordinal)).ToArray();
        string[] selection = ordered.Select(group => group.Name).ToArray();
        foreach (var group in ordered)
        {
            int before = TestCheck.Count;
            long loadBefore = resources.LoadMs;
            var startupBefore = TcpTestFixture.StartupTotals;
            long allocated = GC.GetTotalAllocatedBytes();
            var watch = Stopwatch.StartNew();
            using var coverage = new TcpTestReceipts.Group(group.Name, runId, identity, selection: selection);
            string localReceipt = Path.Combine(root, group.Name + ".result.json");
            string durableReceipt = Path.Combine(durable, group.Name + ".json");
            void Save(TcpTestReceipts.Receipt receipt)
            {
                // 完整本地记录写好后才发布独立小收据；成功现场回收不删除独立收据。
                TcpTestReceipts.WriteAtomic(localReceipt, receipt);
                TcpTestReceipts.WriteAtomic(durableReceipt, receipt);
            }
            Save(coverage.Snapshot("running"));
            try
            {
                await group.Run(options, root, resources);
                using var process = Process.GetCurrentProcess();
                Save(coverage.Snapshot("passed") with
                {
                    Assertions = TestCheck.Count - before, ElapsedMs = watch.ElapsedMilliseconds,
                    DriverPrivateBytes = process.PrivateMemorySize64, DriverWorkingSetBytes = process.WorkingSet64,
                    AllocatedBytes = GC.GetTotalAllocatedBytes() - allocated, SharedResourcesLoaded = resources.IsLoaded,
                    ResourceLoadMs = resources.LoadMs - loadBefore, FixtureStartMs = TcpTestFixture.StartupTotals.Milliseconds - startupBefore.Milliseconds,
                    FixtureStarts = TcpTestFixture.StartupTotals.Count - startupBefore.Count
                });
            }
            catch (Exception error)
            {
                try
                {
                    Save(coverage.Snapshot(error is OperationCanceledException ? "interrupted" : "failed", error.GetType().FullName) with
                    { Assertions = TestCheck.Count - before, ElapsedMs = watch.ElapsedMilliseconds });
                }
                catch (Exception saveError)
                { Console.Error.WriteLine("WARN test receipt write failed: " + saveError.GetType().Name); }
                throw;
            }
            Console.WriteLine($"PASS TCP {group.Name}: {TestCheck.Count - before} assertions, {watch.Elapsed.TotalSeconds:F1}s " +
                $"(resources {(resources.LoadMs - loadBefore) / 1000.0:F1}s, fixture starts {TcpTestFixture.StartupTotals.Count - startupBefore.Count} " +
                $"in {(TcpTestFixture.StartupTotals.Milliseconds - startupBefore.Milliseconds) / 1000.0:F1}s)");
        }
        File.WriteAllText(Path.Combine(root, "result.json"), JsonSerializer.Serialize(new { Passed = true, Assertions = TestCheck.Count, Groups = selected, Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString() }));
        Console.WriteLine($"PASS {TestCheck.Count} C# TCP assertions; {root}");
    }
}
