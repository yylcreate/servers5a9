using System.Collections.Immutable;
using System.Security.Cryptography;
using DfoServer.Game.Session;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed class DungeonSettlementHandler(ServerLog log, DungeonCatalog dungeons,
    DungeonClearExperienceCatalog rewards, CharacterGrowthCatalog growth, TownProjection town,
    DungeonRoomCatalog rooms, DungeonMonsterDropCatalog drops, ItemCatalog items,
    CharacterLevelProjection levelProjection, EpicPieceCatalog? pieces = null,
    DungeonCardRewardPolicy? cards = null, InventoryProjection? inventoryProjection = null,
    RentalCatalog? rental = null, Game.Events.ServerEventService? events = null,
    GameWorld.Adventure.AdventureCatalog? adventure = null, PartyDungeonService? partyDungeons = null,
    Game.Guild.GuildEconomyService? guildEconomy = null,
    Game.Guild.GuildContributionService? guildContribution = null, GoldLimitCatalog? goldLimits = null,
    ImperialArenaProjection? imperialArena = null, Game.Party.PartyService? parties = null,
    Game.Raids.LukeRaidDungeonService? lukeRaid = null,
    Game.Raids.AntonRaidDungeonService? antonRaid = null, Game.Raids.AntonRaidDungeonService? preyRaid = null,
    QuestCompletionHandler? hopeCompletion = null, Func<Exception,bool>? cardProjectionBusy = null) : IGameCommandModule
{
    internal void PreparePartyContext(GameConnectionContext context)
    {
        context.Session.PartyResultPreparing = async report =>
        {
            var epoch = context.Session.SelectionEpoch;
            using var publication = context.Sender.QueuePublication(() =>
                context.Owner.IsCurrent && !context.Stop.IsCancellationRequested && context.Session.SelectionEpoch == epoch);
            return await CommitResultAsync(context, report);
        };
        context.Session.PartyResultPublishing = async (result, initialCards, partyRecords) =>
        {
            var receipt = result.Receipt!;
            using var publication = context.Sender.QueuePublication(() =>
                context.Owner.IsCurrent && !context.Stop.IsCancellationRequested && context.Session.SelectionEpoch == receipt.SelectionEpoch);
            await PublishResultAsync(context, result, initialCards, partyRecords);
            return () => PublishGuildSettlement(context, result, receipt);
        };
    }

    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.BOSS_DIE_CHECK, BossAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.SET_PLAY_RESULT, ResultAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.SCORE_SCROLL_STATE, ScrollAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.CARD_SELECT_RIGHT_STATE, CardsAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.SELECT_CARD, SelectCardAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.EPLP_COMMAND, ResultCommandAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.TOURNAMENT_REWARD_SELECT_STATE, TournamentStateAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.TOURNAMENT_REWARD_SELECT, TournamentSelectAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
        commands.Register(CmdPacketType.BOSS_RUSH_REPORT, ReportBossRushAsync, nameof(DungeonSettlementHandler), UserStateRequirement.DungeonContext);
    }

    Task<CommandResult> ReportBossRushAsync(GameConnectionContext context, Packet request)
    {
        if (!DungeonSettlementRequests.TryParseBossRushReport(request.Body, out _, out _) ||
            !context.Session.AcceptBossRushReport())
            return Task.FromResult(CommandResult.Unhandled);
        return Task.FromResult(CommandResult.Handled);
    }

    async Task<CommandResult> BossAsync(GameConnectionContext context, Packet request)
    {
        if (!DungeonSettlementRequests.TryParseBossCheck(request.Body, out var parsed)) return CommandResult.Unhandled;
        var receipt = context.Session.ConfirmFormalDungeonBoss(parsed!.ActorId, parsed.BossKey, parsed.SpawnLevel, parsed.SpawnHp)
            ?? context.Session.ConfirmTutorialCinematic(parsed.ActorId, parsed.BossKey);
        if (receipt is null) return CommandResult.Unhandled;
        if (context.Session.RaidCombatView() is not null)
        {
            bool phaseProgress = context.Session.RaidPhaseProgress;
            bool formalRaid = context.Session.IsFormalRaidDungeon;
            var change = formalRaid ? await DungeonSettlementProjection.EnableAsync(context, parsed.BossKey)
                : context.Session.CompleteRaidCombatDungeon(receipt);
            if (change is not null)
            {
                if (!formalRaid) context.Session.PublishRaidCombat();
                if (phaseProgress)
                {
                    int phaseSuccess = change.After.Symbols.TryGetValue("[1phase success]", out int success) ? success : -1;
                    var raidDungeon = context.Session.FormalEnteredDungeonId;
                    string hpSymbol = $"[{raidDungeon} dgn hp]";
                    log.Write("anton_phase_progress", new { Connection = context.Id, change.After.Phase,
                        State = change.After.State.ToString(), PhaseSuccess = phaseSuccess, Dungeon = raidDungeon,
                        HpBefore = change.Before.Symbols.GetValueOrDefault(hpSymbol, -1), HpAfter = change.After.Symbols.GetValueOrDefault(hpSymbol, -1),
                        Timers = change.After.Timers.Count,
                        Deferred = change.After.Deferred.Count, TimerUnit = "local-seconds" });
                }
            }
            if (!formalRaid)
                await context.Notify(NotiPacketType.BOSS_DIE_CHECK, DungeonSettlementPackets.BossAccepted(parsed.BossKey),
                    "raid_boss_confirmed", () => context.Session.CanPublishDungeonSettlement(receipt));
            return CommandResult.Handled;
        }
        await DungeonSettlementProjection.EnableAsync(context, parsed.BossKey);
        return CommandResult.Handled;
    }

    async Task<CommandResult> ResultAsync(GameConnectionContext context, Packet request)
    {
        if (!DungeonSettlementRequests.TryParsePlayResult(request.Body, out var parsed)) return CommandResult.Unhandled;
        var participant = parsed!.Participants.SingleOrDefault(member => member.ActorId == context.Session.Selected?.Id);
        if (participant is null) return CommandResult.Unhandled;
        if (context.Session.ClearedPreyTeamResultRun() is { } preyRun && partyDungeons is not null &&
            context.Session.PartyDungeon is { } preyInstance)
        {
            using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, preyInstance.Members);
            if (!ReferenceEquals(context.Session.PartyDungeon, preyInstance) ||
                context.Session.ClearedPreyTeamResultRun() != preyRun) return CommandResult.Handled;
            var departure = partyDungeons.Depart(context.Session);
            log.Write("prey_dungeon_result_return", new { Connection = context.Id, Run = preyRun,
                Accepted = departure.Error == 0, departure.Error, Reason = "cleared-run-result" });
            if (departure.Error == 0) await PartyDungeonProjection.PublishAsync(departure.DungeonNotices);
            return CommandResult.Handled;
        }
        var reportMembers = parsed.Participants.Select(member => member.ActorId).ToArray();
        if (context.Session.AcceptAntonPlayResult(participant.ActorId, participant.RankPoint,
            parsed.MaximumRankPoint, reportMembers) is { Entry.RaidEntry: { } anton } reportedAnton)
        {
            log.Write("raid_dungeon_play_result_received", new { Connection = context.Id, Character = participant.ActorId,
                reportedAnton.Snapshot.Identity, RaidInstance = anton.InstanceId, reportedAnton.Entry.DungeonId,
                RaidKind = anton.Kind.ToString(), Members = reportMembers.Length, participant.RankPoint,
                parsed.MaximumRankPoint, parsed.ClearTime });
            return CommandResult.Handled;
        }
        if (context.Session.AcceptFiendwarPlayResult(participant.ActorId, participant.RankPoint,
            parsed.MaximumRankPoint, reportMembers) is { Entry.RaidEntry: { } raid } reported)
        {
            log.Write("raid_dungeon_play_result_received", new { Connection = context.Id, Character = participant.ActorId,
                reported.Snapshot.Identity, RaidInstance = raid.InstanceId, reported.Entry.DungeonId,
                Members = reportMembers.Length, participant.RankPoint, parsed.MaximumRankPoint, parsed.ClearTime });
            return CommandResult.Handled;
        }
        var report = new DungeonPlayReport(participant.ActorId, participant.RankPoint, parsed.MaximumRankPoint,
            reportMembers.ToImmutableArray(), request.Body);
        if (context.Session.PartyDungeon is { } instance && context.Session.UsesPartyResult())
        {
            using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, instance.Members);
            if (!ReferenceEquals(context.Session.PartyDungeon, instance) || !context.Session.UsesPartyResult())
                return CommandResult.Unhandled;
            if (!instance.RecordSettlementReport(context.Session, report)) return CommandResult.Unhandled;
            await PartyDungeonProjection.TryReleaseSettlementAsync(instance);
            return CommandResult.Handled;
        }
        var result = await CommitResultAsync(context, report);
        if (result is null) return CommandResult.Unhandled;
        await PublishResultAsync(context, result);
        return CommandResult.Handled;
    }

    async Task<FormalDungeonSettlementResult?> CommitResultAsync(GameConnectionContext context, DungeonPlayReport report)
    {
        if (context.Strongway2019 is { } strongway) await strongway.BeforeSettlementAsync(context);
        // 活动查询不占用账号锁；同一份结算准备冻结资格与倍率。
        var goldCardEvent = events?.Read(Game.Events.ServerEventService.DoubleGoldCardId);
        var result = context.Session.SettleFormalDungeon(report.Actor, report.Rank, report.MaximumRank,
            report.Body, dungeons, rewards, growth, cards, rental?.LuckyStarStackLimit ?? 0, goldCardEvent, adventure,items,pieces,
            report.Members, goldLimits);
        log.Write("formal_dungeon_settlement", new { Connection = context.Id, result.Outcome, RankPoint = report.Rank,
            MaximumRankPoint = report.MaximumRank, Members = report.Members.Length, result.EndlessAdventureAmount,
            result.Reward, result.GainedExperience, result.ProficiencyGained, result.Card, result.GriefReward, result.MailId,
            result.DailyAttendanceMailId, result.Receipt?.Snapshot.Identity,
            Adventure = result.Adventure is { } progression
                ? new { progression.State.Level, progression.State.Experience, progression.MaximumLevelExperience,
                    progression.State.CapsuleExperience, BravePoints = progression.State.Points[0] }
                : null });
        return result.Outcome is DungeonRunOutcome.Accepted or DungeonRunOutcome.Duplicate && result.Receipt is not null
            ? result : null;
    }

    async Task PublishResultAsync(GameConnectionContext context, FormalDungeonSettlementResult result,
        DungeonCardView?[]? initialCards = null, IReadOnlyDictionary<ushort, DungeonPlayResultMember>? partyRecords = null)
    {
        var receipt = result.Receipt ?? throw new InvalidOperationException("结果投影缺少结算回执");
        var state = receipt.Character.DungeonState ?? throw new InvalidOperationException("结算角色缺成长附属owner");
        var reward = result.Reward ?? throw new InvalidOperationException("已提交结算缺少经验奖励");
        var auxiliary = new CharacterGrowthAuxiliaryState(checked((uint)receipt.Character.Inventory.WinPoints),
            state.GrowthCapsuleExperience, state.ProficiencyLevel, state.ProficiencyExperience);
        // NOTI37普通余项包含冒险团到账；NOTI35另用41槽单列，不能将其并入结果页基础或倍率基数。
        // 满级入口线后角色经验到账为0，结算面板、大会奖励与掉落卡都按「角色到账 + 熟练度到账」的有效经验展示。
        uint effective = checked(result.GainedExperience + result.ProficiencyGained);
        uint plainClear = reward.TotalExperience - reward.GrowthContractExperience - reward.PotionExperience - reward.AdventureExperience;
        var display = ExperienceBonuses.FromClearReward(reward)?.Display(effective) ?? CharacterExperienceDisplay.Ordinary with
        { GrowthContractExperience = GrowthContractPolicy.AppliedBonus(plainClear, reward.GrowthContractExperience, effective),
            PotionExperience = ExpBonusPolicy.Shown(plainClear, reward.GrowthContractExperience, reward.PotionExperience, effective) };
        bool Guard() => context.Session.CanPublishDungeonSettlement(receipt);
        if (OrdinaryLukeProgress.Applies(receipt.Entry)) await OrdinaryLukeSequenceProjection.RefreshAsync(context, Guard);
        if (PreyNormalProgress.Applies(receipt.Entry)) await PreyNormalSequenceProjection.RefreshAsync(context, Guard);
        if (AntonNormalProgress.Applies(receipt.Entry)) await AntonNormalSequenceProjection.RefreshAsync(context, Guard);
        if (receipt.Entry.DungeonId is 5097 or 5098) await EkernCycleProjection.RefreshAsync(context,Guard);
        // 大会副本没有普通结算页：不发 34/35，改发 NOTI388（见 TournamentReward 注释）。
        bool tournament = receipt.Entry.IsTournament;
        // 超星空保留真实通关经验提交，但不发布普通结果页或翻牌奖励。
        bool cosmo = receipt.Entry.IsCosmo;
        bool grief = receipt.Entry.Maze.IsGriefTower;
        bool dazzlement = receipt.Entry.IsDazzlementTower;
        // 魔界大战小图只发结果页（34）：没有普通白图的翻牌会员刷新与 35 通关奖励，否则翻牌层压住结算阶段。
        bool war = result.EvildomWarClear;
        bool bossRush = receipt.Entry.IsBossRush;
        if (receipt.Entry.DungeonId == 316)
            await RiftDailyProjection.RefreshParticularHellAsync(context, Guard);
        if (receipt.Entry.DungeonId == 530)
            await RiftDailyProjection.RefreshAsync(context, Guard, force: true);
        if (!tournament && !cosmo && !grief && !dazzlement && !bossRush)
        {
            byte[] playResult = partyRecords is { Count: > 0 } && !receipt.PartyActors.IsDefaultOrEmpty
                ? DungeonSettlementPackets.PlayResult(result.Presentation!,
                    receipt.PartyActors.Select(actorId => partyRecords.TryGetValue(actorId, out var memberRecord)
                        ? memberRecord
                        : new DungeonPlayResultMember(actorId, result.Presentation!.ClearTimeMilliseconds, false)).ToArray())
                : DungeonSettlementPackets.PlayResult(receipt.Character.Id, result.Presentation!, receipt.PartyActors);
            await context.Notify(NotiPacketType.PLAY_RESULT, playResult, "formal_play_result", Guard);
        }
        var previous = result.PreviousCharacter ?? throw new InvalidOperationException("通关结算缺少真实提交前角色");
        if (CharacterExperienceNotice.ShouldPublish(previous.Level))
            await context.Notify(NotiPacketType.EXP, GrowthPackets.Experience(receipt.Character.Level, receipt.Character.Learning, auxiliary, display), "formal_clear_experience", Guard);
        if (!previous.ActiveMainQuests.SequenceEqual(receipt.Character.ActiveMainQuests))
            await QuestProjection.ProgressAsync(context,previous.ActiveMainQuests,receipt.Character,Guard,"formal_clear_quest_conditions");
        if (previous.Level == receipt.Character.Level && SkillPackets.BindingsChanged(previous.Learning, receipt.Character.Learning))
            await SkillProjection.PublishAsync(context, receipt.Character, "formal_clear_skills", "formal_clear_combo", Guard);
        if (result.Inventory is null)
            await SkillSwitchInventoryProjection.RefreshStateAsync(
                context,
                previous.SkillSwitchInventory,
                previous.Inventory,
                receipt.Character,
                Guard,
                "formal_clear_skill_switch_inventory");
        await levelProjection.RefreshAsync(context, receipt.Character, previous.Level, "formal_clear_level_committed", Guard,
            previousLearning: previous.Learning, adventureProgress: result.Adventure);
        if (!tournament && !receipt.Entry.IsTutorial && !cosmo && !grief && !dazzlement && !war && !bossRush)
            await DungeonCardMembershipProjection.RefreshAsync(context);
        if (tournament)
        {
            var tournamentState = context.Session.TournamentRewardState()
                ?? throw new InvalidOperationException("大会结算缺少本实例冻结牌面");
            await context.Notify(NotiPacketType.TOURNAMENT_CLEAR_REWARD,
                DungeonSettlementPackets.TournamentReward(DungeonTournamentPlan.RoundCount, effective, tournamentState.Reward), "formal_tournament_clear_reward", Guard);
        }
        else if (grief)
            await context.Notify(NotiPacketType.TOG_CLEAR_REWARD,GriefTowerPackets.ClearReward(receipt.ClearTimeMilliseconds,
                result.Receipt.Entry.GriefLayer ?? throw new InvalidOperationException("悲叹通关缺少已冻结楼层"),
                result.GriefReward ?? throw new InvalidOperationException("悲叹通关缺少已提交奖励")),"formal_grief_clear_reward",Guard);
        else if (dazzlement)
        {
            var dazzlementClear = result.DazzlementClear ?? throw new InvalidOperationException("眩惑通关缺少已提交奖励");
            await context.Notify(NotiPacketType.TOWER_OF_DAZZLEMENT_CLEAR_REWARD,
                DazzlementTowerPackets.ClearReward(receipt.ClearTimeMilliseconds, dazzlementClear.ClearedFloor, dazzlementClear.DisplayItems),
                "formal_dazzlement_clear_reward", Guard);
        }
        else if (bossRush)
        {
            var rush = result.BossRushReward ?? throw new InvalidOperationException("BossRush 通关缺少已提交奖励");
            await context.Notify(NotiPacketType.BOSS_RUSH_DUNGEON_RESULT, BossRushPackets.Result(rush.Rank, rush.Score,
                rush.Item?.ItemId ?? 0, rush.Item?.Count ?? 0), "formal_boss_rush_result", Guard);
        }
        else if (!cosmo && !war)
        {
            var cardBody = ExclusiveDropPackets.ClearCard(reward.Applied(effective),
                result.Presentation!.MonsterExperience, result.Card, checked((int)receipt.Entry.DungeonId), result.Options, result.BlackDiamond,
                result.Presentation.MonsterGrowthContractExperience, result.Presentation.MonsterEquipmentExperience,
                result.Presentation.MonsterExperienceEntries, result.Presentation.MonsterBossExperience, receipt.PartySlot,
                result.Presentation.MonsterFatigueBurningExperience, result.Presentation.MonsterGuildExperience,
                result.Presentation.MonsterFatigueBuffExperience, result.Presentation.MonsterPartyExperience);
            if (context.Session.PartyDungeon is { } instance)
            {
                instance.StartCards(context.Session);
                context.PartyCardScene = new(instance, receipt);
                if (initialCards is not null)
                    cardBody = DungeonSettlementPackets.PartyCardReward(cardBody, receipt.PartySlot, initialCards);
            }
            await context.Notify(NotiPacketType.CLEAR_DUNGEON_REWARD, cardBody, "formal_clear_reward", Guard);
            if (result.ClearPartyBuffId > 0)
            {
                await context.Notify(NotiPacketType.CLEAR_PARTY_BUFF_CARD,
                    DungeonSettlementPackets.ClearPartyBuffCard(result.ClearPartyBuffId),
                    "formal_clear_party_buff_card", Guard);
                await context.Notify(NotiPacketType.CHARACTER_ADD_BUFF,
                    GuildEconomyPackets.AddedBuffs([new(Type: 0, Value: checked((uint)result.ClearPartyBuffId), ExpiresUnix: 0)], 0),
                    "formal_clear_party_buff_added", Guard);
            }
        }
        // 安徒恩等团本使用独立的 Raid DungeonId（例如 210），不一定存在于普通 dungeon.lst。
        // 眩惑之塔资格在入场回执中已冻结，结算阶段不能再把团本编号当普通副本索引解析。
        if (receipt.Dazzlement is not null)
            await DazzlementTowerProjection.StateAsync(context, Guard, catalog: dungeons.DazzlementTower);
        if (result.Outcome == DungeonRunOutcome.Accepted && result.LuckyStarEligible)
            await context.Reply(CmdPacketType.CHARGE_RENTPOINT,
                RentalPackets.ChargeSuccess(1, result.LuckyStarTotal),
                "formal_clear_lucky_star_charge", Guard);
        if (result.LuckyStarEligible || result.LuckyStarGained)
            await context.Notify(NotiPacketType.EQUIPMENT_RENTAL_LIST,
                RentalPackets.State(receipt.Character.Inventory, DateTimeOffset.UtcNow),
                "formal_clear_lucky_star", Guard);
        if (result.Inventory is { } inventory)
            await (inventoryProjection ?? throw new InvalidOperationException("免费牌缺少库存投影")).RefreshAsync(context, inventory);
        await EndlessAdventureProjection.PublishAsync(context, force: result.Inventory?.Plan?.AccountMaterialsChanged == true);
        if (receipt.Entry.DungeonId is >= 7101 and <= 7107 && !receipt.Entry.IsPractice)
            await DimensionEntranceProjection.AncientAsync(context, Guard, entranceOnly: false);
        if (result.AssaultClear is { } assaultClear)
        {
            log.Write("assault_mode_clear_committed", new { Connection = context.Id, assaultClear.Counts.Clears, assaultClear.Counts.Hidden,
                RewardItem = assaultClear.Reward?.ItemId, RewardCount = assaultClear.Reward?.Count, assaultClear.RewardIssue });
            if (assaultClear.Inventory is { } assaultInventory)
                await (inventoryProjection ?? throw new InvalidOperationException("assault reward projection unavailable")).RefreshAsync(context, assaultInventory);
            await context.Notify(NotiPacketType.ASSAULT_MODE_DAILY_INFO, AssaultModePackets.Today(TimeProvider.System, assaultClear.Counts),
                "assault_mode_daily_info", Guard);
        }
        if (result.CrackClear is { } crackClear)
        {
            log.Write("crack_dimension_clear_committed", new { Connection = context.Id, crackClear.State.Clears,
                crackClear.State.DailyGranted, Granted = crackClear.Granted.Count, crackClear.Issue });
            if (crackClear.Inventory is { } crackInventory)
                await (inventoryProjection ?? throw new InvalidOperationException("次元裂缝奖励缺少库存投影")).RefreshAsync(context, crackInventory);
        }
        if (result.MailId is not null) context.Session.NotifyMailbox(receipt.Character.Id);
        if (context.MonsterMockBattle is { } mockBattle) await mockBattle.BattleInfoAsync(receipt, spawn: false);
        if (cosmo) await DungeonSettlementProjection.RefreshCosmoRetryAsync(context);
        if (initialCards is null) PublishGuildSettlement(context, result, receipt);
        if (result.BattlePassMissionClock is { } battlePassClock)
            await BattlePassMissionProjection.RefreshAsync(context, battlePassClock.GetUtcNow());
    }

    void PublishGuildSettlement(GameConnectionContext context, FormalDungeonSettlementResult result, FormalDungeonReceipt receipt)
    {
        guildEconomy?.PublishDungeonMileage(context.Session, result.GuildMileageGuildId != 0
            ? result.GuildMileageGuildId : result.GuildDungeon?.GuildId ?? 0);
        if (result.GuildDungeon is { } guildDungeon)
        {
            log.Write("guild_dungeon_clear_committed", new { Connection = context.Id, Guild = guildDungeon.GuildId,
                receipt.Entry.DungeonId, receipt.Snapshot.Identity.InstanceId, Counts = guildDungeon.Counts });
        }
        if (result.GuildContribution is { } contribution) guildContribution?.Publish(contribution);
    }

    async Task<CommandResult> TournamentStateAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 0 || context.Session.OpenTournamentCards() is not { } current)
            return CommandResult.Unhandled;
        await context.Reply(CmdPacketType.TOURNAMENT_REWARD_SELECT_STATE, DungeonSettlementPackets.TournamentSelectState(current.Receipt.PartySlot),
            "formal_tournament_reward_state", () => context.Session.CanPublishTournamentCards(current));
        context.Cards ??= new DungeonCardProjection(context, log, inventoryProjection, partyDungeons, hopeCompletion, cardProjectionBusy);
        await context.Cards.StartAsync(current.Receipt);
        return CommandResult.Handled;
    }

    async Task<CommandResult> TournamentSelectAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 2 || context.Session.SelectTournamentCard(request.Body[0], request.Body[1]) is not { } selected)
            return CommandResult.Unhandled;
        await DungeonCardProjection.PublishTournamentAsync(context, selected, inventoryProjection, "formal_tournament_reward_selected");
        log.Write("formal_tournament_reward_selected", new { Connection = context.Id, selected.Receipt.Snapshot.Identity,
            selected.Choices, selected.Complete, selected.Duplicate, selected.MailId });
        return CommandResult.Handled;
    }

    async Task<CommandResult> ScrollAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 0 || context.Session.AdvanceFormalDungeonCards(false) is not { } receipt)
            return CommandResult.Unhandled;
        await context.Reply(CmdPacketType.SCORE_SCROLL_STATE, [1], "formal_score_scroll", () => context.Session.CanPublishDungeonSettlement(receipt));
        return CommandResult.Handled;
    }

    async Task<CommandResult> CardsAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 0 || context.Session.AdvanceFormalDungeonCards(true) is not { } receipt)
            return CommandResult.Unhandled;
        var view = context.Session.FormalCardState(receipt) ?? throw new InvalidOperationException("翻牌展示失效");
        var fatigue = receipt.Character.Fatigue ?? throw new InvalidOperationException("翻牌角色缺少疲劳owner");
        await context.Reply(CmdPacketType.CARD_SELECT_RIGHT_STATE, DungeonSettlementPackets.CardRights(checked((short)fatigue.Remaining), receipt.PartySlot), "formal_card_rights", () => context.Session.CanPublishDungeonSettlement(receipt));
        if (context.Session.PartyDungeon is { } party && party.CardSnapshot() is { } snapshot &&
            snapshot.Any(card => card?.FreeSelected == true || card?.Paid is not null))
            await DungeonCardProjection.PublishSelectionAsync(context, receipt, view, snapshot, "party_card_sync");
        context.Cards ??= new DungeonCardProjection(context, log, inventoryProjection, partyDungeons, hopeCompletion, cardProjectionBusy);
        await context.Cards.StartAsync(receipt);
        return CommandResult.Handled;
    }

    async Task<CommandResult> SelectCardAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 2)
            return CommandResult.Unhandled;
        FormalDungeonReceipt? receipt;
        FormalFreeCardResult? free = null;
        if (request.Body[0] == 0)
        {
            free = context.Session.SelectFormalDungeonFreeCard(0,request.Body[1]);
            receipt = free?.Receipt;
        }
        else if (cards is not null)
        {
            var selected = context.Session.SelectFormalDungeonPaidCard(request.Body[0],request.Body[1],cards);
            if (selected is null)
            {
                await DungeonCardMembershipProjection.RefreshAsync(context);
                return await RejectCardAsync(context, request);
            }
            receipt = selected.Receipt;
            var paidView = context.Session.FormalCardState(receipt) ?? throw new InvalidOperationException("付费牌展示失效");
            var paidInstance = context.Session.PartyDungeon;
            var paidSnapshot = paidInstance?.RecordCard(context.Session, paidView);
            await DungeonCardProjection.PublishSelectionAsync(context, receipt, paidView, paidSnapshot, "formal_paid_card_selected");
            if (paidInstance is not null && paidSnapshot is not null)
                partyDungeons?.PublishSettlementCard(paidInstance, context.Session, paidSnapshot);
            await DungeonCardMembershipProjection.RefreshAsync(context);
            if (selected.Inventory is { } inventory)
                await (inventoryProjection ?? throw new InvalidOperationException("付费牌缺少库存投影")).RefreshAsync(context,inventory);
            if (selected.MailId is not null) context.Session.NotifyMailbox(receipt.Character.Id);
            DfoServer.Game.Session.BattlePassMissionSessionState? state;
            try { state = context.Session.ReadBattlePassMissionState((receipt.BattlePassMissionClock ?? TimeProvider.System).GetUtcNow()); }
            catch (System.Data.Common.DbException error)
            {
                // 已提交付费牌，不能重派原请求并再次发布牌面。
                throw new IOException("Committed paid card mission publication failed", error);
            }
            if (state is { State.Active:true })
                await context.Notify(NotiPacketType.BATTLE_PASS_INFO_MISSION,state.State.ToPayload(),"battle_pass_golden_paid_card",
                    () => context.Session.CanPublishDungeonSettlement(receipt) && context.Session.CanPublishInventory(state.Receipt));
            return CommandResult.Handled;
        }
        else return CommandResult.Unhandled;
        if (receipt is null) return await RejectCardAsync(context, request);
        var view = context.Session.FormalCardState(receipt) ?? throw new InvalidOperationException("免费牌展示失效");
        var instance = context.Session.PartyDungeon;
        var cardSnapshot = instance?.RecordCard(context.Session, view);
        await DungeonCardProjection.PublishSelectionAsync(context, receipt, view, cardSnapshot, "formal_free_card_selected");
        if (instance is not null && cardSnapshot is not null)
            partyDungeons?.PublishSettlementCard(instance, context.Session, cardSnapshot);
        if (free?.Inventory is { } freeInventory)
            await (inventoryProjection ?? throw new InvalidOperationException("免费牌缺少库存投影")).RefreshAsync(context, freeInventory);
        if (free?.MailId is not null) context.Session.NotifyMailbox(receipt.Character.Id);
        log.Write("formal_free_card_claimed", new { Connection = context.Id, receipt.Snapshot.Identity,
            free?.Duplicate, free?.MailId, Revision = receipt.Character.Revision });
        // 翻牌提交完成后复用普通34交付；未完成任务或无牌可领时不写入、不自动发奖。
        if (hopeCompletion is not null)
            await hopeCompletion.CompleteHopeAfterCardAsync(context);
        return CommandResult.Handled;
    }

    async Task<CommandResult> RejectCardAsync(GameConnectionContext context, Packet request)
    {
        if (context.Session.FormalDungeonResultFocus() is not { } receipt || context.Session.FormalCardState(receipt) is not { } view)
            return CommandResult.Unhandled;
        var party = context.Session.PartyDungeon;
        bool Current() => context.Session.CanPublishCardView(receipt, view);
        log.Write("formal_card_rejected", new { Connection = context.Id, Row = request.Body[0], Choice = request.Body[1],
            Reason = "card-selection-unavailable" });
        await context.Reply(CmdPacketType.SELECT_CARD, DungeonSettlementPackets.CardRejected(), "formal_card_rejected", Current);
        if (party is not null)
            await DungeonCardProjection.PublishSelectionAsync(context, receipt, view, party.CardSnapshot(), "party_card_resynchronized");
        return CommandResult.Handled;
    }

    PartyDungeonNotice[] RetryRaidDungeon(GameConnectionContext context, FormalDungeonReceipt previous,
        PartyDungeonNotice[] selectionFallback)
    {
        var party = parties?.Current(context.Session);
        if (partyDungeons is null || party is null || previous.Entry.RaidEntry is not { } raid ||
            previous.Entry.DungeonId > int.MaxValue || context.DispatchGates?.Holds(context, party.Commands) != true)
            return selectionFallback;
        int dungeon = checked((int)previous.Entry.DungeonId);
        string? rejection = null;
        var selected = raid.Kind switch
        {
            Game.Raids.RaidKind.Luke => lukeRaid?.Select(context.Session, dungeon, party) ?? [],
            Game.Raids.RaidKind.Anton => antonRaid?.Select(context.Session, dungeon, party, out rejection) ?? [],
            Game.Raids.RaidKind.Prey => preyRaid?.Select(context.Session, dungeon, party, out rejection) ?? [],
            _ => []
        };
        if (selected.Length == 0) return selectionFallback;
        PartyDungeonNotice[] entered = [];
        try
        {
            // 原Run已提交退场，但尚未发送72成功。重新捕获当前路线、资源与占用，不能沿用旧迷宫序号。
            entered = partyDungeons.Enter(context.Session, previous.Entry.DungeonId, previous.Entry.Difficulty,
                dungeons, rooms, null, null, null, null, onRejected: (reason, _) => rejection = reason);
        }
        finally
        {
            if (entered.Length == 0) context.Session.CancelRaidDungeonSelection(selected);
        }
        log.Write("formal_dungeon_entry", new { Connection = context.Id, Reason = "raid-result-retry", Dungeon = dungeon,
            RaidType = (byte)raid.Kind, Accepted = entered.Length > 0, Party = party.Id,
            Members = entered.Count(notice => notice.Kind == PartyDungeonNoticeKind.Entry),
            RaidInstance = raid.InstanceId,
            Runs = entered.Where(notice => notice.Scene is not null).Select(notice => notice.Scene!.Snapshot.Identity.InstanceId).Distinct().ToArray(),
            RejectReason = entered.Length == 0 ? rejection ?? context.Session.LastFormalDungeonRejection ?? "raid-retry-entry-unavailable" : null });
        // 失败保留已提交的选图身份，按option1结束客户端等待；绝不发送没有新Run的option0。
        return entered.Length > 0
            ? entered.Select(notice => notice.Kind == PartyDungeonNoticeKind.Entry ? notice with { State = 1 } : notice).ToArray()
            : selected.Select(notice => notice with { Kind = PartyDungeonNoticeKind.ResultSelection, SceneTransition = true, Option = 1 }).ToArray();
    }

    async Task<CommandResult> ResultCommandAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 2 || request.Body[0] is not (1 or 2) || request.Body[1] > 3)
            return CommandResult.Unhandled;
        byte state = request.Body[0], option = request.Body[1];
        // 魔兽使用专用终局与奖励凭据，不经过普通翻牌结算；原生菜单仍发送命令72。
        if (option is 1 or (byte)DungeonResultOption.ReturnTown &&
            context.Session.CurrentRevisedBeastSettlement() is { } beastResult)
        {
            if (state == 2)
            {
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "revised_beast_result_focus", () => context.Session.CanUseRevisedBeastResult(beastResult));
                return CommandResult.Handled;
            }
            if (context.Session.PartyDungeon is { } beastParty)
            {
                using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, beastParty.Members);
                var notices = option == 1 ? beastParty.ResultSelection(context.Session) : beastParty.ResultReturn(context.Session);
                if (notices.Length == 0) return CommandResult.Unhandled;
                await PartyDungeonProjection.PublishAsync(notices);
                return CommandResult.Handled;
            }
            if (option == 1)
            {
                var selection = context.Session.OpenRevisedBeastOtherSelection(beastResult);
                if (selection is null) return CommandResult.Unhandled;
                if (context.Death is not null) await context.Death.StopAsync();
                if (!await town.DetachForDungeonSelectionAsync(context, selection)) return CommandResult.Handled;
                bool SelectionGuard() => context.Session.CanPublishDungeonSelection(selection);
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "revised_beast_other_selection", SelectionGuard);
                await context.Reply(CmdPacketType.ENTER_SELECT_DUNGEON, DungeonPackets.SelectionOpened(),
                    "revised_beast_selection_opened", SelectionGuard);
                await context.Notify(NotiPacketType.USER_STATE, DungeonPackets.DungeonPlayerState(selection.Character.Id),
                    "revised_beast_selection_state", SelectionGuard);
                await town.RefreshRevisedBeastCountsAsync(context, SelectionGuard);
                await context.Notify(NotiPacketType.ENTER_SELECT_DUNGEON,
                    DungeonPackets.RevisedBeastSelectNotice([RevisedBeastSelection.DailyDungeon(context.Session.DungeonBusinessNow)]),
                    "revised_beast_selection_notice", SelectionGuard);
                log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "revised_beast_other_selection",
                    selection.Character.Id, selection.SelectionId });
                return CommandResult.Handled;
            }
            var travel = context.Session.ReturnFromRevisedBeastResult(beastResult);
            if (travel is null)
            {
                log.Write("revised_beast_result_return_pending", new { Connection=context.Id, beastResult.Terminal.Identity });
                return CommandResult.Unhandled;
            }
            if (context.Death is not null) await context.Death.StopAsync();
            await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                "revised_beast_result_return", () => context.Session.CanPublishTravel(travel));
            await town.ReturnFromFormalDungeonAsync(context, travel, "revised_beast_result_town");
            log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "revised_beast_result",
                travel.Character.Id, travel.Character.Position });
            return CommandResult.Handled;
        }
        // 魔界Ins战况表在未通关时也发送72{1,2}，不能要求先产生结算菜单资格。
        if (state == 1 && option == (byte)DungeonResultOption.ReturnTown && context.Session.CanRetreatEvildomWar() &&
            context.Session.PartyDungeon is { } warParty)
        {
            using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, warParty.Members);
            var notices = warParty.RetreatEvildomWar(context.Session);
            log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "evildom-war-retreat", option,
                Accepted = notices.Length > 0, Party = warParty.Id });
            await PartyDungeonProjection.PublishAsync(notices);
            return CommandResult.Handled;
        }
        // 帝国末轮已提交专用奖励，不创建普通经验/翻牌结算；原生结果菜单仍发送72。
        if (option == 2 && imperialArena is not null && context.Session.CurrentImperialArenaResult() is { } imperialResult)
        {
            if (state == 2)
            {
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "imperial_arena_result_focus", () => context.Session.CanPublishFormalDungeon(imperialResult));
                return CommandResult.Handled;
            }
            if (context.Session.ReturnFromImperialArenaResult(imperialResult) is not { } travel) return CommandResult.Unhandled;
            await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                "imperial_arena_result_return", () => context.Session.CanPublishTravel(travel));
            await town.ReturnFromFormalDungeonAsync(context, travel, "imperial_arena_result_town");
            await imperialArena.ReturnAsync(context, travel);
            log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "imperial_arena_result", travel.Character.Id, travel.Character.Position });
            return CommandResult.Handled;
        }
        if (state == 1 && option == 3 && context.Session.HasFormalDungeonContinuation())
        {
            log.Write("formal_quest_continuation_tail",new { Connection = context.Id, state, option });
            return CommandResult.Handled;
        }
        if (context.Altar is { } altar &&
            context.Session.CurrentDungeonAltarResult() is { } altarResult)
        {
            if (state == 2 && altarResult.Result is { Stage: < 2 })
            {
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "formal_altar_result_focus", () => context.Session.CanPublishDungeonAltar(altarResult));
                return CommandResult.Handled;
            }
            if (state == 1 && option <= 2)
            {
                // 跳过等待但不跳过已提交的奖励和资产投影。
                for (int stage = 0; stage < 2 && altarResult.Result is { Stage: < 2 }; stage++)
                {
                    var next = context.Session.AdvanceDungeonAltarResult(altarResult);
                    if (next is null) return CommandResult.Handled;
                    await altar.WakeAsync(next);
                    altarResult = next;
                }
                if (altarResult.Result is not { Stage: 2 }) return CommandResult.Handled;
            }
        }
        if (context.Session.FormalDungeonResultFocus() is not { } current)
        {
            if (state == 1 && option == (byte)DungeonResultOption.ReturnTown && context.Session.PartyDungeon is { } boardSquad &&
                context.Session.CanReturnFromRaidDungeonBoard())
            {
                // 图内安徒恩战况表「回到城镇」：沿已证42/结算回城的分队退场提交，提交后回ACK72原state/option。
                using var boardPeers = await PartyDungeonProjection.AcquirePeersAsync(context, boardSquad.Members);
                return await PartyDungeonProjection.DepartAsync(context, partyDungeons, parties,
                    () => context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                        "anton_board_return_town"));
            }
            if (context.Session.RaidDungeonResultFocus() is not { } anton || context.Session.PartyDungeon is not { } squad)
                return CommandResult.Unhandled;
            if (state == 2)
            {
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "formal_anton_result_focus", () => context.Session.CanPublishDungeonSettlement(anton));
                return CommandResult.Handled;
            }
            using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, squad.Members);
            if (option <= 1)
            {
                var notices = squad.RaidResultCommand(context.Session, option);
                if (option == 0 && notices.Length > 0 && notices.All(notice => notice.Kind == PartyDungeonNoticeKind.ResultSelection))
                    notices = RetryRaidDungeon(context, anton, notices);
                string eventName = notices.Length == 0 ? "unimplemented" :
                    notices[0].Kind is PartyDungeonNoticeKind.Entry or PartyDungeonNoticeKind.ResultSelection ? "dungeon_entry" : "formal_dungeon_return";
                log.Write(eventName, new { Connection = context.Id, Reason = "anton-result-command", Dungeon = anton.Entry.DungeonId, option,
                    Accepted = notices.Length > 0, Party = squad.Id,
                    Action = notices.FirstOrDefault()?.Kind.ToString() ?? "unimplemented-open-retry-or-invalid-cohort" });
                await PartyDungeonProjection.PublishAsync(notices);
                return notices.Length > 0 ? CommandResult.Handled : CommandResult.Unhandled;
            }
            if (option != (byte)DungeonResultOption.ReturnTown) return CommandResult.Unhandled;
            return await PartyDungeonProjection.DepartAsync(context, partyDungeons, parties,
                () => context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "formal_anton_result_return"));
        }
        if (state == 2)
        {
            await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option), "formal_result_focus", () => context.Session.CanPublishDungeonSettlement(current));
            return CommandResult.Handled;
        }
        // 客户端若在4秒自动翻牌前直接点结果，先按已选牌补交希望任务，避免离场后留下不可完成任务。
        if (hopeCompletion is not null && await hopeCompletion.CompleteHopeAfterCardAsync(context))
        {
            if (context.Session.FormalDungeonResultFocus() is not { } refreshed)
                return CommandResult.Unhandled;
            current = refreshed;
        }
        bool ordinaryRetry = current.Entry.IsOrdinary && !current.Entry.IsPractice && !current.Entry.IsTrainingRoom &&
            !current.Entry.IsClassExperience && !current.Entry.IsAltar && !current.Entry.IsDespair &&
            !current.Entry.IsCosmo && !current.Entry.IsInfernoParty && !current.Entry.IsBossRush &&
            current.Entry.HellParty is null && current.Entry.RaidEntry is null && current.Entry.Hope is null;
        // 普通普雷终末没有后继选图；沿既有单人/组队回城提交释放实例与结算占用。
        if (option == 1 && current.Entry.IsOrdinaryPrey && current.Entry.DungeonId == 400000046)
            option = (byte)DungeonResultOption.ReturnTown;
        // 希望的1598抽签许可已被上次入场消费，但再次挑战仍应原地重进：session按原准入重新抽取新任务与迷宫，
        // 走同一入场事务提交；准入失败（次数、疲劳或任务残留）沿下方既有回城兜底，绝不能静默不回ACK。
        // 异界再次挑战从当前档位五张图中重新等概率抽取；随机池包含当前图。
        uint? retryTarget = option == 0
            ? current.Entry.Dimension is { } dimension
                ? checked((uint)dimension.Catalog.RetryTarget(dimension.DungeonId, RandomNumberGenerator.GetInt32))
                : OrdinaryDungeonContinuation.Target(current.Entry, dungeons)
            : current.Entry.DungeonId;
        if (option == 0 && retryTarget is null) option = (byte)DungeonResultOption.ReturnTown;
        if (context.Session.PartyDungeon is { } party)
        {
            using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, party.Members);
            (string Reason, byte MemberSlot)? rejectedRetry = null;
            PartyDungeonNotice[] notices = option switch
            {
                0 when partyDungeons is not null && retryTarget is { } target => partyDungeons.Enter(context.Session, target,
                    current.Entry.Difficulty, dungeons, rooms, drops, items, pieces, null,
                    onRejected: (reason, slot) => rejectedRetry = (reason, slot), allowDimensionHidden: false)
                    .Select(n => n with { State = 1 }).ToArray(),
                1 => party.ResultSelection(context.Session),
                2 => party.ResultReturn(context.Session),
                _ => []
            };
            if (option == 1 && notices.Length > 0)
            {
                int target = context.Session.PrepareLegendDungeonSelection(dungeons);
                notices = notices.Select(n => n with { LegendDungeon = target }).ToArray();
            }
            if (option == 0 && notices.Length == 0 && current.Entry.IsCosmo)
                await PartyDungeonProjection.PublishAsync(party.Members.Select(m =>
                    new PartyDungeonNotice(PartyDungeonNoticeKind.RetryEligibility,m,party.Members,m.Actor.Session.CurrentFormalDungeonScene())));
            bool retryReturned = option == 0 && notices.Length == 0 && (ordinaryRetry || current.Entry.Hope is not null);
            if (retryReturned) notices = party.ResultReturn(context.Session);
            log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "party-result-command", option,
                Accepted = notices.Length > 0, Party = party.Id, RetryReturned = retryReturned && notices.Length > 0,
                RejectReason = rejectedRetry?.Reason, RejectMemberSlot = rejectedRetry?.MemberSlot });
            await PartyDungeonProjection.PublishAsync(notices);
            return CommandResult.Handled;
        }
        if (option == 0)
        {
            // 强袭不能原地重开：PrepareFormalDungeon 对 retry 直接拒绝（assault-retry-or-class-experience），
            // 无 ACK 会让结算页停住，后面的回城/选图点击也不再发出。按 1/1 无后继的同一做法，回 ACK option 2 并回城。
            if (context.Session.IsFormalDungeonAssault())
            {
                var assaultRetry = context.Session.RetryFormalDungeon(current, dungeons, rooms, drops, items, pieces);
                if (assaultRetry is not null)
                    return await ContinueAssaultAsync(context, assaultRetry, state, 0);
                var assaultNext = context.Session.RetryFormalDungeon(current, dungeons, rooms, drops, items, pieces,
                    assaultNextHidden: true);
                if (assaultNext is not null)
                    return await ContinueAssaultAsync(context, assaultNext, state, 0);
                return await ReturnAssaultAsync(context, state, 0, "assault-retry");
            }
            var retry = context.Session.RetryFormalDungeon(current, dungeons, rooms, drops, items,pieces);
            if (retry is null)
            {
                if (current.Entry.IsAltar)
                {
                    log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "altar-retry-rejected",
                        RejectReason = context.Session.LastFormalDungeonRejection });
                    var returning = context.Session.ReturnFromFormalDungeon();
                    if (returning is null) return CommandResult.Handled;
                    if (context.Altar is { } altarTimer) await altarTimer.StopAsync();
                    await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, 2),
                        "formal_altar_retry_return", () => context.Session.CanPublishTravel(returning));
                    await town.ReturnFromFormalDungeonAsync(context, returning, "formal_altar_retry_town");
                    return CommandResult.Handled;
                }
                if (ordinaryRetry || current.Entry.IsPractice || current.Entry.Hope is not null)
                {
                    // 练习额度耗尽沿已证的结果页回城ACK释放等待，不向CMD72塞入CMD16错误布局。
                    log.Write("formal_dungeon_return", new { Connection = context.Id,
                        Reason = current.Entry.IsPractice ? "practice-retry-rejected" :
                            current.Entry.Hope is not null ? "hope-retry-rejected" : "ordinary-retry-rejected",
                        current.Snapshot.Identity, RejectReason = context.Session.LastFormalDungeonRejection });
                    var returning = context.Session.ReturnFromFormalDungeon();
                    if (returning is null) return CommandResult.Unhandled;
                    bool RejectedGuard() => context.Session.CanPublishTravel(returning);
                    await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, (byte)DungeonResultOption.ReturnTown),
                        "formal_ordinary_retry_return", RejectedGuard);
                    await town.ReturnFromFormalDungeonAsync(context, returning, "formal_result_town");
                    // F10 用尽时客户端仍可能亮着（上次成功没收到 550）；回城前补发当前剩余，含 0。
                    if (!current.Entry.IsPractice)
                        await PublishRetryEnterCountsAsync(context, current.Entry.DungeonId, null, RejectedGuard);
                    return CommandResult.Handled;
                }
                if (current.Entry.HellParty is null && !current.Entry.IsCosmo && !current.Entry.IsInfernoParty) return CommandResult.Unhandled;
                if (current.Entry.IsCosmo)
                {
                    log.Write("formal_cosmo_retry_rejected", new { Connection = context.Id, current.Snapshot.Identity,
                        Reason = context.Session.LastFormalDungeonRejection });
                    await DungeonSettlementProjection.RefreshCosmoRetryAsync(context);
                    return CommandResult.Handled;
                }
                // 深渊派对与时空裂缝：票或疲劳不够时仍须回包，否则结算页停在等ACK、后面的选图和回城也不再发送。
                // 按强袭同一做法回ACK option 2 并回城，结算事实已提交，不退还也不重扣。
                if (current.Entry.IsInfernoParty) log.Write("formal_inferno_retry_rejected", new { Connection = context.Id, current.Snapshot.Identity,
                    Reason = context.Session.LastFormalDungeonRejection });
                var hellReturn = context.Session.ReturnFromFormalDungeon();
                if (hellReturn is null) return CommandResult.Unhandled;
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, 2), "formal_result_hell_retry_return",
                    () => context.Session.CanPublishTravel(hellReturn));
                await town.ReturnFromFormalDungeonAsync(context, hellReturn, "formal_result_town");
                log.Write("formal_dungeon_return", new { Connection = context.Id, current.Snapshot.Identity,
                    Reason = current.Entry.IsInfernoParty ? "inferno-retry" : "hell-party-retry",
                    RejectReason = context.Session.LastFormalDungeonRejection, hellReturn.Character.Id, hellReturn.Character.Position });
                return CommandResult.Handled;
            }
            if (current.Entry.IsAltar && context.Altar is { } retryAltar) await retryAltar.StopAsync();
            bool RetryGuard() => context.Session.CanPublishDungeonSettlement(retry);
            await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option), "formal_result_retry", RetryGuard);
            // 261只更新结算页的再挑战资格，不能结束旧Scene；27沿已核验入口切换场景并清理旧结算层。
            // 希望再次挑战的任务31必须晚于27送达：27切场景会调用OperationHopeManager::Clear([esi+4]=-1并移除旧任务)，先发31会被清空。
            await context.Notify(NotiPacketType.ENTER_SELECT_DUNGEON, DungeonPackets.SelectionNotice(0, despairLayer: context.Session.DespairSelectionLayer()), "formal_retry_scene_transition", RetryGuard);
            if (retry.Entry.Hope is { } retryHope)
                await context.Reply(CmdPacketType.ACCEPT_QUEST, QuestPackets.Accepted(retryHope.Acceptance.QuestId,1,[]),
                    "operation_hope_retry_quest_assigned", RetryGuard);
            if (retry.Monsters.Altar is not null)
            {
                await context.Notify(NotiPacketType.BLOOD_INFO, DungeonAltarPackets.Information(retry.Entry), "formal_altar_retry_information", RetryGuard);
                await MonsterAiProjection.SendAsync(context, retry, "formal_altar_retry_monster_ai", RetryGuard);
                await context.Notify(NotiPacketType.START_BLOOD_MAP, DungeonAltarPackets.StartMap(retry.Entry), "formal_altar_retry_map", RetryGuard);
                if (retry.SpecialEntry is { Gold: > 0 })
                    await context.Notify(NotiPacketType.UPDATE_ITEM_LIST, InventoryPackets.Delta(retry.Character.Inventory,
                        InventoryListType.Main, [new(InventoryListType.Main, 0)]), "formal_altar_retry_gold", RetryGuard);
                await DungeonEnterCountProjection.RefreshAsync(context, dungeons, RetryGuard);
            }
            else
            {
                if (retry.Practice is not null) await town.PracticeEntryAsync(context, retry, beforeInformation: true);
                await context.Notify(NotiPacketType.DUNGEON_INFO, DungeonPackets.Information(retry.Entry, retry.Snapshot.BossPosition), "formal_retry_information", RetryGuard);
                if (OrdinaryLukeProgress.Applies(retry.Entry)) await OrdinaryLukeSequenceProjection.RefreshAsync(context, RetryGuard);
                if (PreyNormalProgress.Applies(retry.Entry)) await PreyNormalSequenceProjection.RefreshAsync(context, RetryGuard);
                if (AntonNormalProgress.Applies(retry.Entry)) await AntonNormalSequenceProjection.RefreshAsync(context, RetryGuard);
                await MonsterAiProjection.SendAsync(context, retry, "formal_retry_monster_ai", RetryGuard);
                await context.Notify(NotiPacketType.START_MAP, DungeonPackets.StartMap(retry.Entry, retry.Monsters, retry.MapSeed,
                    passiveItems: retry.PassiveItems), "formal_retry_start_map", RetryGuard);
                // 普通限次图 F10 与首次 16 入场一样：扣票后发 14，扣次后发 550，并刷新每周面板 719。
                // 祭坛分支已走 DungeonEnterCountProjection，不在这里重复。安图恩团本不进入本分支。
                await PublishRetryEnterCountsAsync(context, retry.Entry.DungeonId, retry, RetryGuard);
            }
            if (!retry.HellConsumedSlots.IsDefaultOrEmpty)
            {
                await context.Notify(NotiPacketType.UPDATE_ITEM_LIST, InventoryPackets.Delta(retry.Character.Inventory,
                    InventoryListType.Main, [.. retry.HellConsumedSlots]), "formal_retry_hell_items", RetryGuard);
                log.Write("hell_party_entry_ticket_consumed", new { Connection = context.Id, retry.Entry.DungeonId,
                    retry.HellTicket, retry.LegendTicket, retry.EntryFatigueCharged, retry.Snapshot.Identity });
            }
            await QuestProjection.DungeonTerrainBypassAsync(context, retry.Entry, RetryGuard);
            return CommandResult.Handled;
        }
        if (option == 1)
        {
            if (context.Session.AssaultNextHiddenExpected())
            {
                var assaultNext = context.Session.RetryFormalDungeon(current, dungeons, rooms, drops, items, pieces,
                    assaultNextHidden: true);
                if (assaultNext is not null)
                    return await ContinueAssaultAsync(context, assaultNext, state, 1);
                return await ReturnAssaultAsync(context, state, 1, "assault-next");
            }
            if (current.Entry.IsCosmo)
            {
                // 实机菜单只发送72{1,1}，不会续发15；在此完成原子退场和完整选图。
                var selection = context.Session.BeginClearedHellSelection(current.Entry.DungeonId);
                if (selection is null) return CommandResult.Unhandled;
                int target = context.Session.PrepareLegendDungeonSelection(dungeons);
                if (!await town.DetachForDungeonSelectionAsync(context, selection)) return CommandResult.Handled;
                bool SelectionGuard() => context.Session.CanPublishDungeonSelection(selection);
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "formal_cosmo_other_selection", SelectionGuard);
                await context.Reply(CmdPacketType.ENTER_SELECT_DUNGEON, DungeonPackets.SelectionOpened(), "formal_cosmo_selection_opened", SelectionGuard);
                await context.Notify(NotiPacketType.USER_STATE, DungeonPackets.DungeonPlayerState(selection.Character.Id), "formal_cosmo_selection_state", SelectionGuard);
                await GriefTowerProjection.SelectionAsync(context,dungeons,target,"formal_cosmo_selection_notice",SelectionGuard);
                log.Write("formal_hell_selection", new { Connection = context.Id, selection.Character.Id, selection.SelectionId,
                    current.Entry.DungeonId, LegendDungeon = target });
                return CommandResult.Handled;
            }
            // 强袭没有主线后继。续图失败且原因不是 no-accepted-successor 时不回 ACK，结算页会停住。
            if (!context.Session.IsFormalDungeonAssault() && current.Entry.RouteQuestId > 0)
            {
                var continuation = context.Session.BeginFormalDungeonQuestContinuation(current,dungeons,rooms,drops,items,pieces,
                    out bool returnToTown,out string reason);
                if (continuation is not null)
                {
                    log.Write("formal_quest_continuation",new { Connection = context.Id, Accepted = true, Reason = reason, current.Entry.RouteQuestId });
                    var returning = returnToTown ? context.Session.ReturnFromFormalDungeon() : context.Session.LeaveFormalDungeonForContinuation();
                    if (returning is null) return CommandResult.Handled;
                    // 无后继必须确认回城选项，不能让客户端继续执行下一任务的15入场链。
                    await context.Reply(CmdPacketType.EPLP_COMMAND,DungeonSettlementPackets.ResultCommand(state,returnToTown ? (byte)2 : option),
                        "formal_result_next_quest",() => context.Session.CanPublishTravel(returning));
                    await town.ReturnFromFormalDungeonAsync(context,returning,"formal_next_quest_town_boundary");
                    log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "next-quest", returnToTown,
                        returning.Character.Id, returning.Character.Position });
                    return CommandResult.Handled;
                }
                if (reason != "no-accepted-successor")
                {
                    log.Write("formal_quest_continuation",new { Connection = context.Id, Accepted = false, Reason = reason, current.Entry.RouteQuestId });
                    return CommandResult.Handled;
                }
            }
            var opening = context.Session.OpenFormalDungeonOtherSelection();
            if (opening is null) return CommandResult.Unhandled;
            if (current.Entry.IsAltar && context.Altar is { } selectionAltar) await selectionAltar.StopAsync();
            int legendTarget = context.Session.PrepareLegendDungeonSelection(dungeons);
            if (!await town.DetachForDungeonSelectionAsync(context, opening)) return CommandResult.Handled;
            bool OpeningGuard() => context.Session.CanPublishDungeonSelection(opening);
            await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option), "formal_result_other_selection", OpeningGuard);
            // 普通地图实机同样不续发15；确认后发送完整选图，后续选中副本的15仍沿正常入口。
            await context.Reply(CmdPacketType.ENTER_SELECT_DUNGEON, DungeonPackets.SelectionOpened(), "formal_result_selector_wake", OpeningGuard);
            await context.Notify(NotiPacketType.USER_STATE, DungeonPackets.DungeonPlayerState(opening.Character.Id), "formal_result_selection_state", OpeningGuard);
            await TownProjection.PublishExitEnterCountsAsync(context, opening.EnterCounts, OpeningGuard);
            await GriefTowerProjection.SelectionAsync(context,dungeons,legendTarget,"formal_result_selection_notice",OpeningGuard);
            await TownProjection.RestoreFreeConsumablesAsync(context, opening.ConsumableCooldowns, opening.ConsumableEffects, OpeningGuard);
            log.Write("formal_dungeon_other_selection", new { Connection = context.Id, current.Entry.DungeonId,
                opening.Character.Id, opening.SelectionId, LegendDungeon = legendTarget });
            return CommandResult.Handled;
        }
        if (option == 3)
        {
            if (current.Entry.IsCosmo)
            {
                // 未确认选项1前的尾包不能退场；选图完成后旧菜单包由阶段与实例守卫拒绝。
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "formal_cosmo_selector_confirm", () => context.Session.CanPublishDungeonSettlement(current));
                return CommandResult.Handled;
            }
            // 选项1已完成退场，未确认前到达的旧尾包不能单独释放当前实例。
            return CommandResult.Handled;
        }
        var receipt = context.Session.ReturnFromFormalDungeon();
        if (receipt is null) return CommandResult.Unhandled;
        if (current.Entry.IsAltar && context.Altar is { } returnAltar) await returnAltar.StopAsync();
        bool Guard() => context.Session.CanPublishTravel(receipt);
        await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option), "formal_result_return", Guard);
        await town.ReturnFromFormalDungeonAsync(context, receipt, "formal_result_town");
        log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = "settlement", receipt.Character.Id, receipt.Character.Position });
        return CommandResult.Handled;
    }
    async Task<CommandResult> ContinueAssaultAsync(GameConnectionContext context, FormalDungeonReceipt retry,
        byte state, byte option)
    {
        bool Guard() => context.Session.CanPublishDungeonSettlement(retry);
        await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
            "formal_assault_retry", Guard);
        await context.Notify(NotiPacketType.ENTER_SELECT_DUNGEON,
            DungeonPackets.SelectionNotice(0, despairLayer: context.Session.DespairSelectionLayer()),
            "formal_assault_retry_scene", Guard);
        await context.Notify(NotiPacketType.DUNGEON_INFO,
            DungeonPackets.Information(retry.Entry, retry.Snapshot.BossPosition),
            "formal_assault_retry_information", Guard);
        await MonsterAiProjection.SendAsync(context, retry, "formal_assault_retry_monster_ai", Guard);
        await context.Notify(NotiPacketType.START_MAP,
            DungeonPackets.StartMap(retry.Entry, retry.Monsters, retry.MapSeed, passiveItems: retry.PassiveItems),
            "formal_assault_retry_start_map", Guard);
        if (!retry.AssaultConsumedSlots.IsDefaultOrEmpty)
            await context.Notify(NotiPacketType.UPDATE_ITEM_LIST,
                InventoryPackets.Delta(retry.Character.Inventory, InventoryListType.Main, [.. retry.AssaultConsumedSlots]),
                "assault_mode_retry_items", Guard);
        await QuestProjection.DungeonTerrainBypassAsync(context, retry.Entry, Guard);
        log.Write("formal_assault_continuation", new { Connection = context.Id, Option = option,
            Dungeon = retry.Entry.DungeonId, Identity = retry.Snapshot.Identity });
        return CommandResult.Handled;
    }

    async Task<CommandResult> ReturnAssaultAsync(GameConnectionContext context, byte state, byte option, string reason)
    {
        var returning = context.Session.ReturnFromFormalDungeon();
        if (returning is null)
        {
            log.Write("formal_result_assault_retry_rejected", new { Connection = context.Id, Option = option, Reason = reason });
            return CommandResult.Unhandled;
        }
        await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, 2),
            "formal_result_assault_retry_return", () => context.Session.CanPublishTravel(returning));
        await town.ReturnFromFormalDungeonAsync(context, returning, "formal_result_town");
        log.Write("formal_dungeon_return", new { Connection = context.Id, Reason = reason,
            returning.Character.Id, returning.Character.Position });
        return CommandResult.Handled;
    }

    // 普通限次图 F10：成功用入场回执的票/次数；拒绝用当前账本。719 只在有通用 550 时发，不碰祭坛专用投影。
    async Task PublishRetryEnterCountsAsync(GameConnectionContext context, uint dungeon, FormalDungeonReceipt? retry,
        Func<bool> guard)
    {
        if (dungeon == 316)
        {
            if (retry is { ChannelConsumedSlots.IsDefaultOrEmpty: false })
                await context.Notify(NotiPacketType.UPDATE_ITEM_LIST, InventoryPackets.Delta(retry.Character.Inventory,
                    InventoryListType.Main, [.. retry.ChannelConsumedSlots]), "particular_hell_retry_items", guard);
            await RiftDailyProjection.RefreshParticularHellAsync(context, guard);
        }
        if (retry is not null && !retry.EntryItemConsumedSlots.IsDefaultOrEmpty)
            await context.Notify(NotiPacketType.UPDATE_ITEM_LIST, InventoryPackets.Delta(retry.Character.Inventory,
                InventoryListType.Main, [.. retry.EntryItemConsumedSlots]), "formal_retry_entry_items", guard);
        DungeonEnterCount[] counts = retry is { EnterCounts.IsDefaultOrEmpty: false }
            ? [.. retry.EnterCounts]
            : [.. context.Session.EnterCountsFor(dungeon)];
        foreach (var count in counts)
            await context.Notify(NotiPacketType.DUNGEON_ENTER_COUNT_INFO,
                DungeonEnterCountPackets.Info(count.Dungeon, count.Daily, count.Weekly),
                retry is null ? "dungeon_enter_count_after_retry_rejected" : "dungeon_enter_count_after_retry", guard);
        if (counts.Length == 0) return;
        try
        {
            var rows = context.Session.ReadAdventureWeeklyRoster(town.RaidClearLukeCycle);
            await context.Notify(NotiPacketType.WEEKLY_DUNGEON_INFO,
                AdventurePackets.WeeklyDungeonInfo(context.Channel.ServerIndex, rows),
                retry is null ? "adventure_weekly_info_after_retry_rejected" : "adventure_weekly_info_after_retry", guard);
        }
        catch (Exception error)
        {
            log.Write("adventure_weekly_roster_read_failed", new { Connection = context.Id, Error = error.GetType().Name });
        }
    }
}
