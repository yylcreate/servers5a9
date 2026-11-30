using DfoServer.Game.Dungeons;
using DfoServer.Game.Strongway2019;
using DfoServer.Game.Characters;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Quests;
using DfoServer.Game.Guild;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    sealed class FormalSettlement(PreparedDungeonSettlement pending, DungeonSettlementPresentation presentation, Character expected)
    {
        public PreparedDungeonSettlement Pending { get; } = pending;
        public DungeonSettlementPresentation Presentation { get; set; } = presentation;
        public Character Expected { get; } = expected;
        public DungeonBestClearTimeRecord BestClearTime { get; set; } = new(presentation.ClearTimeMilliseconds, false);
        public bool Committed { get; set; }
        public bool AssaultSettled { get; set; }
        public bool CrackSettled { get; set; }
        public bool IncountSettled { get; set; }
        public bool ScoreScrolled { get; set; }
        public bool CardsShown { get; set; }
        public byte? SelectedCard { get; set; }
        public DungeonCardReward? Card { get; set; }
        public GriefTowerReward? GriefReward { get; set; }
        public DazzlementFloorClear? DazzlementClear { get; set; }
        public BossRushClearReward? BossRushReward { get; set; }
        public uint? MailId { get; set; }
        public GuildDungeonProgress? GuildDungeon { get; set; }
        public bool AutoRevealScheduled { get; set; }
        public long? CardWindowOpenedAt { get; set; }
        public TimeSpan CardWindowDuration { get; set; }
        public bool CardChoicesLocked { get; set; }
        public DungeonCardReward? BlackDiamond { get; set; }
        public DungeonCardReward? Paid { get; set; }
        public byte? PaidCard { get; set; }
        public uint GainedExperience { get; set; }
        public uint ProficiencyGained { get; set; }
        public bool LuckyStarEligible { get; set; }
        public bool LuckyStarGained { get; set; }
        public int LuckyStarTotal { get; set; }
        public int ClearPartyBuffId { get; init; }
        public DungeonCardRewardPolicy? CardPolicy { get; init; }
        public DungeonCardClaimPreparation? Claim { get; set; }
        public DungeonTournamentReward? Tournament => Pending.Tournament;
        public byte[] TournamentChoices { get; } = [255, 255];
        public TournamentCardClaim? TournamentClaim { get; set; }
        public bool TournamentClaimed { get; set; }
        public uint? TournamentMail { get; set; }
    }

    public (FormalDungeonReceipt Receipt, ushort? BossKey)? EnableFormalDungeonSettlement(ushort? reportedBossKey = null) => owner.Execute(() =>
    {
        if (!Ready || Phase != SessionPhase.Settlement || formalDungeon is not { } dungeon ||
            dungeon.SettlementEnabled || dungeon.Run.ClearFact is null || dungeon.Run.CurrentAltar is not null || dungeon.Entry.IsDespair)
            return ((FormalDungeonReceipt, ushort?)?)null;
        // 团本每场Run也需115/31完成演出与结果菜单；许可必须来自全分队已提交的清图，不能借累计圣所Clear。
        if (dungeon.Entry.RaidEntry is not null && (RaidDungeonResultFocus() is null || raidCombat is not { } raid ||
            !raid.Battle.HasDungeonContribution(raid.Actor, dungeon.Run.Snapshot.Identity.InstanceId)))
            return ((FormalDungeonReceipt, ushort?)?)null;
        var snapshot = dungeon.Run.Snapshot;
        if (!dungeon.Entry.IsTerminalMap(snapshot.CurrentMap)) return ((FormalDungeonReceipt, ushort?)?)null;
        if (dungeon.Entry.IsTutorial && dungeon.TutorialClearTarget is { } tutorialTarget)
            return (FormalReceipt(), tutorialTarget);
        // 剧情终点可以只有普通敌对APC；115引用真实死亡key，不将清场移除或友方NPC当成Boss死亡。
        var terminal = dungeon.Run.CurrentMonsterPlan.Monsters
            .Where(monster => monster.CanReportDeath &&
                !snapshot.LivingMonsters.Contains(monster.ObjectKey) && !dungeon.Run.IsCulledMonster(monster.ObjectKey)).ToArray();
        var boss = terminal.FirstOrDefault(monster => monster.ObjectKey == reportedBossKey) ??
            terminal.FirstOrDefault(monster => monster.IsBoss) ?? terminal.FirstOrDefault();
        bool cinematic = NonCombatCinematicTerminal(dungeon) is { } movie &&
            dungeon.Run.ClearFact.ConfirmedDeathEvents.Count > 0 && (PartyDungeon?.HasCompletedCinematic((uint)movie.Id,snapshot.CurrentMap) == true ||
                Selected!.ActiveMainQuests.Any(active => active.QuestId == movie.Id && active.ConditionState == 0 && QuestHuntProgress.Bound(active,dungeon.Entry)));
        if (boss is null) return dungeon.Run.HasCommittedPassiveClearCondition || dungeon.Run.HasCommittedAntonTremorClear || cinematic
            ? (FormalReceipt(), (ushort?)null) : ((FormalDungeonReceipt, ushort?)?)null;
        return (FormalReceipt(), boss.ObjectKey);
    });

    // 原Run先在真实战斗层产生ClearFact，再返回全非战斗演出终点；不从演出或友方退场创建清图。
    StoryQuest? NonCombatCinematicTerminal(FormalDungeon dungeon)
    {
        var snapshot = dungeon.Run.Snapshot;
        if (dungeon.Entry.IsTutorial || dungeon.Entry.IsClassExperience || dungeon.Entry.IsQuestReplay || dungeon.Run.HasCommittedPassiveClearCondition ||
            dungeon.Entry.RouteQuestId is 0 or >= 30000 || questCatalog is null ||
            !questCatalog.TryGet((int)dungeon.Entry.RouteQuestId,out var quest) || !QuestClientSceneProgress.DungeonCinematic(quest) ||
            quest.CinematicMapId != snapshot.CurrentMap.Id || !dungeon.Entry.IsTerminalMap(snapshot.CurrentMap) ||
            !quest.Definition!.Dungeons.Any(row => row.DungeonId == dungeon.Entry.DungeonId) ||
            !dungeon.Run.CurrentMonsterPlan.Monsters.All(monster => !monster.CanReportDeath))
            return null;
        return quest;
    }

    public void ConfirmFormalDungeonSettlementEnabled(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (Ready && receipt.Generation == owner.Generation && receipt.SelectionEpoch == SelectionEpoch &&
            formalDungeon?.Run.Snapshot.Identity == receipt.Snapshot.Identity)
            formalDungeon.SettlementEnabled = true;
        return true;
    });

    public bool CanPublishDungeonSettlement(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (!Ready || receipt.Generation != owner.Generation || receipt.SelectionEpoch != SelectionEpoch ||
            formalDungeon?.Run.Snapshot.Identity != receipt.Snapshot.Identity)
            return false;
        if (!ReferenceEquals(Selected, receipt.Character))
            throw new InvalidOperationException("结算通知发布前角色快照已变化");
        return true;
    });

    // 117只是已清图实例的协调请求，不能用它创建死亡事实或发放经验。
    public FormalDungeonReceipt? ConfirmFormalDungeonBoss(ushort actorId, ushort bossKey, uint spawnLevel, ulong spawnHp) => owner.Execute(() =>
    {
        if (!Ready || Selected?.Id != actorId || Phase != SessionPhase.Settlement || formalDungeon is not { } dungeon ||
            dungeon.Run.ClearFact is null || dungeon.Run.HasPendingSettlement || !dungeon.Entry.IsTerminalMap(dungeon.Run.Snapshot.CurrentMap))
            return null;
        var boss = dungeon.Run.CurrentMonsterPlan.Monsters
            .SingleOrDefault(monster => monster.IsBoss && monster.ObjectKey == bossKey);
        return boss is not null &&
            dungeon.Authority.MatchesIssuedSpawn(dungeon.Run, bossKey, spawnLevel, spawnHp) &&
            !dungeon.Run.Snapshot.LivingMonsters.Contains(bossKey) ? FormalReceipt() : null;
    });

    public FormalDungeonSettlementResult SettleFormalDungeon(ushort actorId, byte rankPoint, byte maximumRankPoint,
        byte[] reportBody, DungeonCatalog dungeons, DungeonClearExperienceCatalog rewards, CharacterGrowthCatalog growth,
        DungeonCardRewardPolicy? cards = null, int luckyStarLimit = 0,
        Events.ServerEventState? goldCardEvent = null, AdventureCatalog? adventure = null,
        ItemCatalog? griefItems = null, EpicPieceCatalog? griefPieces = null, IReadOnlyList<ushort>? reportMembers = null,
        GoldLimitCatalog? goldLimits = null)
    {
        var capture = owner.Execute(() => (Character: Ready && Phase == SessionPhase.Settlement ? Selected : null,
            Dungeon: formalDungeon, Points: formalDungeon?.Run.CreatureExperiencePoints ?? 0,
            Prepared: formalDungeon?.Settlement is not null,
            ValidReport: formalDungeon is { } current && ValidSettlementReport(current, actorId, rankPoint, maximumRankPoint, reportMembers)));
        // 无普通结果页的资源仍保留清图事实；不由迟到或越界报告启动经验、宠物或翻牌准备。
        if (capture.Dungeon?.Entry.SuppressOrdinaryResultBoard == true)
            return new(DungeonRunOutcome.Rejected);
        Events.DailyAttendancePlan? attendance = null;
        DfoServer.Game.MonsterMockBattle.MockBattleVictory? mockVictory = null;
        if (!capture.Prepared && capture.ValidReport && capture.Character is { } mockCharacter &&
            capture.Dungeon is { Entry.MockBattle: { } mockAdmission, Run.ClearFact: not null } mockDungeon && monsterMockBattle is not null)
            mockVictory = monsterMockBattle.PrepareVictory(owner, mockCharacter, mockDungeon.Run.Snapshot.Identity, mockAdmission);
        uint attendanceMailId = 0;
        if (!capture.Prepared && capture.ValidReport && capture.Character is { } attendee && capture.Dungeon is { } attendanceDungeon &&
            attendanceDungeon.Entry.RaidEntry is null && dailyAttendance is not null && Events.DailyAttendanceService.IsRecommended(attendanceDungeon.Entry,
                dungeons.Get(checked((int)attendanceDungeon.Entry.DungeonId)), attendee.Level))
            attendance = dailyAttendance.Prepare(owner, claim: false);
        // 宠物资源与纯成长规划在账号锁外完成；结算事务只保存冻结结果，不重新读CRE或抽取进化目标。
        InventoryPlan? creatureInventory = null;
        if (!capture.Prepared && capture.Character is { } character && capture.Points > 0 && creatures is not null &&
            capture.Dungeon?.Entry.IsTutorial != true && capture.ValidReport)
        {
            var grown = creatures.Experience(character, capture.Points, creatures.Clock.GetUtcNow().ToUnixTimeSeconds());
            if (grown.Plan is { Changed: true } changed) creatureInventory = changed;
        }
        GriefTowerClearReward? griefReward = null;
        if (!capture.Prepared && capture.Character is { } griefCharacter &&
            capture.Dungeon is { Entry.Maze.IsGriefTower: true, Run.ClearFact: not null } griefDungeon &&
            maximumRankPoint == rankPoint)
        {
            if (griefItems is null || griefPieces is null) return new(DungeonRunOutcome.Rejected);
            var progress = repository.ReadGriefTower(owner,griefCharacter.Id);
            griefReward = GriefTowerClearReward.Prepare(dungeons.GriefTower,progress,checked((int)griefDungeon.Entry.DungeonId),
                griefCharacter with { Inventory = creatureInventory?.After ?? griefCharacter.Inventory },griefItems,griefPieces,
                griefDungeon.Draw,(timeProvider ?? TimeProvider.System).GetUtcNow());
        }
        DazzlementFloorClear? dazzlementClear = null;
        if (!capture.Prepared && capture.Character is { } dazzlementCharacter &&
            capture.Dungeon is { Entry.IsDazzlementTower: true, Dazzlement: { } dazzlementAdmission, Run.ClearFact: not null } dazzlementDungeon &&
            maximumRankPoint == rankPoint)
        {
            var dazzlementCatalog = dungeons.DazzlementTower;
            int clearedDungeonId = checked((int)dazzlementDungeon.Entry.DungeonId);
            if (!dazzlementCatalog.DungeonsById.TryGetValue(clearedDungeonId, out var dungeonEntry))
                return new(DungeonRunOutcome.Rejected);
            var beforeProgress = repository.LoadDazzlementTowerProgress(owner, dazzlementCharacter.Id)
                .ForPeriod(dazzlementAdmission.Week);
            if (beforeProgress.EntryRejection(dazzlementAdmission, dazzlementCatalog) is not null)
                return new(DungeonRunOutcome.Rejected);
            int basicCount = dazzlementCatalog.RollBasicRewardCount(dazzlementDungeon.Draw);
            var stashDrops = dazzlementCatalog.RollStashDrops(dungeonEntry.Grade, dazzlementDungeon.Draw);
            var afterProgress = beforeProgress.AdvanceFloor(dazzlementCatalog, basicCount, stashDrops, out int? unlockedSlot);
            var displayItems = System.Collections.Immutable.ImmutableArray.CreateBuilder<(int ItemId, int Count)>(1 + stashDrops.Length + (unlockedSlot.HasValue ? 1 : 0));
            displayItems.Add((dazzlementCatalog.BasicRewardItemId, basicCount));
            displayItems.AddRange(stashDrops);
            if (unlockedSlot.HasValue)
                displayItems.Add((dazzlementCatalog.OpenSlotKeyItemId, 1));
            dazzlementClear = new DazzlementFloorClear(
                dazzlementAdmission, clearedDungeonId, dungeonEntry.Grade, afterProgress.ClearedFloors,
                basicCount, unlockedSlot, stashDrops, displayItems.MoveToImmutable(), beforeProgress, afterProgress);
        }
        GuildDungeonClearReward? guildReward = null;
        if (!capture.Prepared && capture.ValidReport && capture.Character is not null &&
            capture.Dungeon is { Run.ClearFact: not null } guildDungeon &&
            guildDungeons?.Find(guildDungeon.Entry.DungeonId) is { } guildDefinition)
        {
            if (griefItems is null) return new(DungeonRunOutcome.Rejected);
            guildReward = GuildDungeonClearReward.Prepare(guildDefinition, griefItems,
                (timeProvider ?? TimeProvider.System).GetUtcNow(), guildDungeons!);
        }
        BossRushClearReward? bossRushReward = null;
        if (!capture.Prepared && capture.Character is { } rushCharacter &&
            capture.Dungeon is { Entry.IsBossRush: true, BossRush: { } rush, Run.ClearFact: not null } &&
            maximumRankPoint == rankPoint)
        {
            if (griefItems is null || griefPieces is null) return new(DungeonRunOutcome.Rejected);
            bossRushReward = BossRushClearReward.Prepare(rush,
                rushCharacter with { Inventory = creatureInventory?.After ?? rushCharacter.Inventory },griefItems,griefPieces,
                capture.Dungeon.Draw,(timeProvider ?? TimeProvider.System).GetUtcNow());
        }
        DungeonTournamentReward? tournament = null;
        if (!capture.Prepared && capture.ValidReport && capture.Character is not null &&
            capture.Dungeon is { Entry.IsTournament: true, Run.ClearFact: not null } tournamentDungeon)
        {
            if (cards is null) return new(DungeonRunOutcome.Rejected);
            tournament = cards.PrepareTournament(dungeons.Get(checked((int)tournamentDungeon.Entry.DungeonId)),
                tournamentDungeon.Entry.Difficulty, tournamentDungeon.Draw,
                (timeProvider ?? TimeProvider.System).GetUtcNow());
        }
        return owner.Execute(() =>
    {
        if (!Ready || Selected?.Id != actorId || Phase != SessionPhase.Settlement || formalDungeon is not { } dungeon || dungeon.Entry.IsPractice || dungeon.Entry.RaidEntry is not null || dungeon.Entry.SuppressOrdinaryResultBoard ||
            dungeon.Run.ClearFact is not { } fact || dungeon.Run.CurrentAltar is not null || dungeon.Ground.HasPendingOperation || pendingQuestCompletion is not null || HasPendingQuestScene ||
            !ValidSettlementReport(dungeon, actorId, rankPoint, maximumRankPoint, reportMembers))
            return new FormalDungeonSettlementResult(DungeonRunOutcome.Rejected);
        if (!capture.Prepared && (!ReferenceEquals(Selected, capture.Character) || !ReferenceEquals(dungeon, capture.Dungeon)))
            return new FormalDungeonSettlementResult(DungeonRunOutcome.Rejected);
        // 这一演出类别须先成功发布空31；其后34清槽不撤销许可，SQL结果不明仍按原冻结结算恢复。
        if (dungeon.Settlement is null && !dungeon.SettlementEnabled && NonCombatCinematicTerminal(dungeon) is not null)
            return new FormalDungeonSettlementResult(DungeonRunOutcome.Rejected);
        var previous = Selected!;
        var definitionForReward = dungeons.Get(checked((int)dungeon.Entry.DungeonId));
        bool strongwayNormal = dungeon.Strongway2019Admission is { Mode: Strongway2019Mode.Simple or Strongway2019Mode.Hero };
        var tournamentRules = definitionForReward.TournamentRewards;
        var reward = dungeon.Settlement?.Pending.Reward ?? (dungeon.Entry.IsTournament
            ? new DungeonClearExperienceReward(tournamentRules!.Experience[DungeonTournamentPlan.RoundCount], 0,
                tournamentRules.Experience[DungeonTournamentPlan.RoundCount], -1, DungeonTournamentRewards.Rule, definitionForReward.Path)
            : strongwayNormal && dungeon.Entry.DisableMonsterAndClearExperience
                ? new DungeonClearExperienceReward(0, 0, 0, -1, DungeonClearExperienceCatalog.RuleId, definitionForReward.Path)
                : rewards.Calculate(definitionForReward, dungeon.Entry.Difficulty, rankPoint));
        if (dungeon.Settlement is null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // 冒险团独立计算，不进入网吧、燃烧等其它加成的基数；新手教程不参与。
            uint adventureBonus = adventure is null || dungeon.Entry.IsTutorial ? 0 :
                AdventureBenefitPolicy.ClearExperienceBonus(reward.BaseExperience, repository.ReadAdventureLevel(owner), adventure);
            var bonuses = PlanExperience(Selected!, ExperienceEvent.Clear, reward.BaseExperience, reward.RankExperience, now,
                dungeon.Entry.DungeonId, dungeon.Entry.ExperienceEquipmentModule);
            // 没有分项时保留 default，避免“空数组”和“未记录分项”在 record 相等比较中被当成两份不同奖励。
            reward = reward with { TotalExperience = checked(bonuses.Total + adventureBonus),
                BonusParts = bonuses.Parts.IsDefaultOrEmpty ? default : bonuses.Parts,
                GrowthContractExperience = bonuses.Amount(ExperienceBonusSource.GrowthContract),
                PotionExperience = bonuses.Amount(ExperienceBonusSource.Potion), AdventureExperience = adventureBonus };
        }
        if (dungeon.Settlement is null && !(dungeon.Entry.AllowsZeroClearExperience && reward.TotalExperience == 0) &&
            !CharacterGrowthPlan.AddExperience(Selected!, reward.TotalExperience, growth).Success)
            return new FormalDungeonSettlementResult(DungeonRunOutcome.Rejected);
        var ancientGate = dungeon.Settlement?.Pending.AncientGate ?? (dungeon.Entry.DungeonId is >= 7101 and <= 7107 && !dungeon.Entry.IsPractice
            ? AncientGateProgression.Prepare(Selected!.Inventory, IncountNow()) : null);
        // 魔界大战的小图与超星空、悲叹之塔同一口径：没有普通白图的通关翻牌，结果页只留“重选地图/返回城镇”。
        // 翻牌层会一直占着结算阶段（客户端跳过翻牌的 1434 本服未实现），撤退与再选图都被阶段门挡住。
        bool noClearCards = dungeon.Entry.MockBattle is not null || dungeon.Entry.IsTutorial || dungeon.Entry.IsCosmo || dungeon.Entry.IsTournament || dungeon.Entry.Maze.IsGriefTower ||
            dungeon.Entry.IsDazzlementTower || dungeon.Entry.IsBossRush || dungeon.EvildomWarEntry is not null || dungeon.Entry.DisableClearReward;
        DungeonCardReward? normalCard = null;
        var settlementNow = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var rarityItems = items ?? griefItems;
        var rarityBonus = dungeon.Settlement is null && !noClearCards && cards is not null && rarityItems is not null
            ? EquipmentRarityBonusPolicy.Capture(Selected!, rarityItems, settlementNow.ToUnixTimeSeconds(), dungeon.Entry.ExperienceEquipmentModule)
            : default;
        DungeonIncountUsage? clearRewardUsage = null;
        DungeonIncountUsage? itemRewardUsage = null;
        if (dungeon.Settlement is null && !noClearCards && cards is not null)
        {
            if (cards.ClearRewardLimits?.FindDungeon(checked((int)dungeon.Entry.DungeonId)) is { } rewardLimit)
            {
                clearRewardUsage = repository.LoadClearRewardLimitUsage(owner, Selected!.Id, rewardLimit, ClearRewardLimitPolicy.Period(settlementNow));
                if (cards.LimitedContainer(checked((int)dungeon.Entry.DungeonId)) is { } container)
                    itemRewardUsage = repository.LoadClearRewardLimitUsage(owner, Selected!.Id, rewardLimit,
                        ClearRewardLimitPolicy.Period(settlementNow), container);
            }
            normalCard = cards.Prepare(dungeons.Get(checked((int)dungeon.Entry.DungeonId)), dungeon.Entry.Difficulty,
                fact.ConfirmedDeathEvents.Count, utcNow: settlementNow, job: Selected!.Job, grow: Selected.GrowType,
                ancientBonus: ancientGate?.Bonus == true, clearRewardUsage: clearRewardUsage, itemRewardUsage: itemRewardUsage, equipmentRarityBonus: rarityBonus, dropMultipliers: dungeon.Entry.DropMultipliers);
        }
        var card = dungeon.Settlement?.Pending.Card ?? (dungeon.Assault is not null && normalCard is not null
            ? cards!.PrepareAssault(normalCard.Gold, settlementNow)
            : normalCard);
        var options = dungeon.Settlement?.Pending.Options;
        if (dungeon.Settlement is null && !noClearCards && cards is not null)
        {
            var membership = repository.LoadCardMembership(owner,Selected!.Id,settlementNow);
            options = cards.PrepareOptions(dungeons.Get(checked((int)dungeon.Entry.DungeonId)),dungeon.Entry.Difficulty,
                fact.ConfirmedDeathEvents.Count,membership,settlementNow,goldCardEvent,Selected.Job,Selected.GrowType,
                clearRewardUsage: clearRewardUsage, itemRewardUsage: itemRewardUsage, equipmentRarityBonus: rarityBonus, dropMultipliers: dungeon.Entry.DropMultipliers);
        }
        var prepared = dungeon.Run.PrepareSettlement(fact, reportBody, reward, card,options,creatureInventory,
            dungeon.Settlement?.Pending.Grief ?? griefReward, dungeon.Settlement?.Pending.BossRush ?? bossRushReward);
        if (prepared.Pending is null || prepared.Outcome is not (DungeonRunOutcome.Accepted or DungeonRunOutcome.Duplicate))
            return new FormalDungeonSettlementResult(DungeonRunOutcome.Rejected);
        prepared.Pending.FreezeAncientGate(ancientGate);
        prepared.Pending.FreezeTournament(tournament);
        prepared.Pending.FreezeDazzlement(dungeon.Settlement?.Pending.Dazzlement ?? dazzlementClear);
        if (dungeon.Entry.DungeonId is 5097 or 5098 && !dungeon.Entry.IsPractice && dungeon.Entry.IsOrdinary)
            prepared.Pending.FreezeEkernDay(ShopPurchaseCount.Today((timeProvider ?? TimeProvider.System).GetUtcNow()));
        var contributionDefinition = dungeons.Get(checked((int)dungeon.Entry.DungeonId));
        // 入场扣费重基及剧情终点调整会替换Run的不可变计划；战令来源须绑定签发清图事实的当前计划。
        var completionEntry = dungeon.Run.Entry;
        prepared.Pending.FreezeEndlessAdventure(endlessAdventure?.Prepare(dungeon.Run,
            completionEntry.RecommendedQuestItems, EndlessAdventureActive));
        prepared.Pending.FreezeBattlePassTayberrsClear(contributionDefinition, completionEntry, timeProvider ?? TimeProvider.System);
        byte finalRankGrade = dungeon.Settlement?.Presentation.RankGrade ?? rewards.GradeForPoint(rankPoint);
        prepared.Pending.FreezeBattlePassFormalClear(contributionDefinition, completionEntry, dungeon.ReviveCoinsSpent, timeProvider ?? TimeProvider.System,
            finalRankGrade, rewards.MinimumSRankGrade);
        prepared.Pending.FreezeBattlePassDazzlementClear(contributionDefinition, completionEntry, dungeon.Dazzlement, timeProvider ?? TimeProvider.System);
        prepared.Pending.FreezeBattlePassBossRushReward(contributionDefinition, completionEntry, dungeon.BossRush, timeProvider ?? TimeProvider.System);
        GuildContributionSource? contributionSource = null;
        if (dungeon.Entry.IsOrdinary && !dungeon.Entry.IsPractice && !dungeon.Entry.DisableClearReward)
        {
            if (contributionDefinition.RawSections.Any(row => row.Tag == "guild dungeon") &&
                dungeon.Entry.DungeonId is 8500 or 8503 or 8504 or 8505 or 8507 or 8508)
                contributionSource = GuildContributionSource.GuildDungeon;
            else if (contributionDefinition.WarriorsDungeon is "Tayberrs" or "normalfiend")
                contributionSource = GuildContributionSource.SpecialDungeon;
            else if (dungeon.Entry.GuildMileageEligible)
                contributionSource = GuildContributionSource.RecommendedDungeon;
        }
        prepared.Pending.FreezeGuildContribution(dungeon.GuildMemberships, contributionSource, guildDungeons, guildReward);
        prepared.Pending.FreezeDailyAttendance(attendance);
        prepared.Pending.FreezeMockBattle(mockVictory);
        prepared.Pending.FreezeBestClearTime(dungeon.ClearTimeMilliseconds, completionEntry.Difficulty,
            DungeonBestClearTimePolicy.Applies(completionEntry,
                evildomWar: dungeon.EvildomWarEntry is not null,
                strongway2019: dungeon.Strongway2019Admission is not null));
        var settlement = dungeon.Settlement ??= new(prepared.Pending,
            new(dungeon.ClearTimeMilliseconds, rankPoint, finalRankGrade, dungeon.KillExperienceTotal)
            {
                MonsterGrowthContractExperience = dungeon.KillGrowthContractExperience,
                MonsterEquipmentExperience = dungeon.KillEquipmentExperience,
                MonsterFatigueBurningExperience = dungeon.KillFatigueBurningExperience,
                MonsterGuildExperience = dungeon.KillGuildExperience,
                MonsterFatigueBuffExperience = dungeon.KillFatigueBuffExperience,
                MonsterPartyExperience = dungeon.KillPartyExperience,
                MonsterRandomChampionExperience = dungeon.KillRandomChampionExperience,
                MonsterBossExperience = dungeon.KillBossExperience,
                MonsterExperienceEntries = [.. dungeon.KillObjectExperience]
            }, Selected!)
            {
                CardPolicy = dungeon.Entry.IsTournament || !noClearCards ? cards : null,
                ClearPartyBuffId = !noClearCards
                    ? DungeonMazeConditions.RollClearPartyBuffCard(dungeon.Entry.Maze.ClearPartyBuffCards, dungeon.Draw)
                    : 0
            };
        if (!ReferenceEquals(settlement.Pending, prepared.Pending))
            throw new InvalidOperationException("结算准备与本实例冻结报告不同");
        InventoryResult? inventory = null;
        AdventureProgressionCommit? adventureCommit = null;
        int endlessAdventureAmount = 0;
        uint guildMileageGuildId = 0;
        GuildContributionCommit? guildContribution = null;
        if (!settlement.Committed)
        {
            // 原owner内校验、提交并安装实际结果；异常时保留同一准备供持久receipt查询。
            var expected = settlement.Expected;
            if (!ReferenceEquals(Selected, expected) || !ReferenceEquals(formalDungeon, dungeon) || fact.Identity.CharacterId != expected.Id ||
                !dungeon.Run.IsPendingSettlement(prepared.Pending))
                throw new InvalidOperationException("通关结算owner或待提交实例已失效");
            DungeonSettlementCommit commit;
            if (dungeon.Entry.IsTutorial)
            {
                var checkpoint = TutorialCheckpoint(expected, "settlement", prepared.Pending.EventId, 0,
                    reward.TotalExperience, fact.Identity, prepared.Pending.MapId, true, growth);
                var saved = repository.CommitTutorialCheckpoint(owner, checkpoint);
                commit = new(saved.Character, saved.Duplicate, reward)
                {
                    Adventure = saved.Adventure,
                    GainedExperience = checked((uint)(saved.Character.Learning.Experience - expected.Learning.Experience))
                };
            }
            else
            {
                // 幸运星只按 ±5 等级区间；冒险团「推荐地下城通关」另按 95 规则加入剧情路线、地轨中心与哈林全图，团本排除。
                var definition = dungeons.Get(checked((int)dungeon.Entry.DungeonId));
                bool luckyStar = dungeon.Entry.MockBattle is null && DungeonLuckyStarPolicy.IsRecommendedLevel(definition, expected.Level);
                settlement.LuckyStarEligible = luckyStar && luckyStarLimit > 0;
                bool recommendedClear = dungeon.Entry.MockBattle is null && DungeonLuckyStarPolicy.IsRecommendedClear(
                    definition, dungeon.Entry.QuestId, dungeon.Entry.RouteQuestId, expected.Level);
                commit = repository.CommitDungeonSettlement(owner, expected, dungeon.Run, prepared.Pending, growth,
                    grantLuckyStar: luckyStar, luckyStarLimit: luckyStarLimit, recommendedClear: recommendedClear);
            }
            if (commit.Character.Id != expected.Id || commit.Character.Revision < expected.Revision ||
                dungeon.Run.ConfirmCommittedSettlement(prepared.Pending) != DungeonRunOutcome.Accepted)
                throw new InvalidOperationException("已提交通关结算不能确认原准备");
            Selected = commit.Character;
            attendanceMailId = commit.DailyAttendanceMailId;
            if (prepared.Pending.DailyAttendance is not null)
            {
                DailyAttendanceVersion++;
                if (commit.DailyAttendanceMailId > 0) NotifyMailbox(Selected.Id, restoreOnTown: true);
            }
            settlement.Card = commit.Card;
            settlement.GriefReward = commit.GriefReward;
            settlement.DazzlementClear = commit.DazzlementClear;
            settlement.BossRushReward = commit.BossRushReward;
            settlement.MailId = commit.MailId;
            settlement.BlackDiamond = commit.BlackDiamond ?? prepared.Pending.Options?.BlackDiamond;
            settlement.GainedExperience = commit.GainedExperience;
            settlement.ProficiencyGained = commit.ProficiencyGained;
            settlement.LuckyStarGained = commit.LuckyStarGained;
            settlement.LuckyStarTotal = commit.LuckyStarTotal;
            settlement.BestClearTime = commit.BestClearTime ?? new(settlement.Presentation.ClearTimeMilliseconds, false);
            settlement.Presentation = settlement.Presentation with
            {
                BestClearTimeMilliseconds = settlement.BestClearTime.BestClearTimeMilliseconds,
                IsNewRecord = settlement.BestClearTime.IsNewRecord
            };
            adventureCommit = commit.Adventure;
            endlessAdventureAmount = commit.EndlessAdventureAmount;
            guildMileageGuildId = commit.GuildMileageGuildId;
            guildContribution = commit.GuildContribution;
            settlement.GuildDungeon = commit.GuildDungeon;
            if (commit.Inventory is { } plan)
                inventory = new InventoryResult(true, 0, plan)
                {
                    Receipt = new(Selected, owner.Generation, SelectionEpoch)
                    {
                        Phase = Phase,
                        DungeonIdentity = dungeon.Run.Snapshot.Identity,
                        PreviousSkillSwitchInventory = expected.SkillSwitchInventory
                    }
                };
            settlement.Committed = true;
        }
        AssaultClearResult? assaultClear = null;
        if (settlement.Committed && !settlement.AssaultSettled && !dungeon.Entry.IsTutorial &&
            dungeon.Assault is { } assault && dungeon.AssaultRewards is { } assaultServices)
        {
            // 先置位：提交异常时宁可丢失本次强袭计数/奖励也不重复发放。
            settlement.AssaultSettled = true;
            assaultClear = CommitAssaultClear(assault, assaultServices);
        }
        CrackClearResult? crackClear = null;
        if (settlement.Committed && !settlement.CrackSettled && dungeon.CrackRewards is { } crackRewards &&
            !dungeon.Entry.IsTutorial && !dungeon.Entry.IsPractice && !dungeon.Entry.IsClassExperience &&
            !dungeon.Entry.DisableClearReward &&
            dungeons.Get(checked((int)dungeon.Entry.DungeonId)).IsCrackOfDimension)
        {
            settlement.CrackSettled = true;
            crackClear = CommitCrackClear(crackRewards);
        }
        // [sub incount on clear dungeon]：入场只核对，通关结算提交后记次（95 PVF 仅 7184，且不在 dungeon.lst）。
        if (settlement.Committed && !settlement.IncountSettled && dungeon.ChannelCost is { ChargeOnClear: true } clearCost)
        {
            settlement.IncountSettled = true;
            ChargeIncountOnClear(clearCost);
        }
        return new FormalDungeonSettlementResult(prepared.Outcome, FormalReceipt(), settlement.Pending.Reward,
            settlement.Presentation, previous) { Card = settlement.Card, Inventory = inventory, MailId = settlement.MailId,
                DailyAttendanceMailId = attendanceMailId,
                AssaultClear = assaultClear, CrackClear = crackClear,
                GainedExperience = settlement.GainedExperience,
                ProficiencyGained = settlement.ProficiencyGained,
                LuckyStarEligible = settlement.LuckyStarEligible,
                LuckyStarGained = settlement.LuckyStarGained,
                LuckyStarTotal = settlement.LuckyStarTotal,
                ClearPartyBuffId = settlement.ClearPartyBuffId,
                Adventure = adventureCommit,
                EndlessAdventureAmount = endlessAdventureAmount,
                GuildMileageGuildId = guildMileageGuildId,
                GuildContribution = guildContribution,
                GuildDungeon = settlement.GuildDungeon,
                Options = settlement.Pending.Options,BlackDiamond = settlement.BlackDiamond,GriefReward = settlement.GriefReward,
                DazzlementClear = settlement.DazzlementClear ?? settlement.Pending.Dazzlement,
                BossRushReward = settlement.BossRushReward ?? settlement.Pending.BossRush,
                EvildomWarClear = dungeon.EvildomWarEntry is not null,
                BattlePassMissionClock = settlement.Pending.BattlePassBossRushReward?.Clock ?? settlement.Pending.BattlePassDazzlementClear?.Clock ?? settlement.Pending.BattlePassFormalClear?.Clock ?? settlement.Pending.BattlePassTayberrsClear?.Clock };
        });
    }

    bool UsesPartyResult(FormalDungeon dungeon) => PartyDungeon is not null && dungeon.PartyActors.Length > 1 &&
        dungeon.EvildomWarEntry is null && dungeon.Entry is { RaidEntry: null, IsPractice: false, IsTutorial: false,
            IsCosmo: false, IsTournament: false, Maze.IsGriefTower: false, IsBossRush: false, SuppressOrdinaryResultBoard: false };

    internal bool UsesPartyResult() => owner.Execute(() => formalDungeon is { } dungeon && UsesPartyResult(dungeon));

    bool WaitingForPartyResult() => PartyDungeon?.ResultPending == true;

    internal DungeonRunIdentity? CapturePartySettlementReport(DungeonPlayReport report) => owner.Execute(() =>
        Ready && Phase == SessionPhase.Settlement && Selected?.Id == report.Actor &&
        formalDungeon is { SettlementEnabled: true, Run.ClearFact: not null } dungeon && UsesPartyResult(dungeon) &&
        dungeon.Run.CurrentAltar is null && !dungeon.Ground.HasPendingOperation && pendingQuestCompletion is null && !HasPendingQuestScene &&
        ValidSettlementReport(dungeon, report.Actor, report.Rank, report.MaximumRank, report.Members)
            ? dungeon.Run.Snapshot.Identity : null);

    // 多人报告只能引用本次入场成员，且必须包含本人；只结算本人评分，不代提交队友账本。
    // 允许省略已退场成员，也允许客户端仍保留其统计行；完整报告仍由Run冻结并检查幂等。
    static bool ValidSettlementReport(FormalDungeon dungeon, ushort actorId, byte rankPoint, byte maximumRankPoint,
        IReadOnlyList<ushort>? reportMembers)
    {
        if (dungeon.PartyActors.IsEmpty)
            return maximumRankPoint == rankPoint && (reportMembers is null || reportMembers.Count == 1 && reportMembers[0] == actorId);
        return rankPoint <= maximumRankPoint && reportMembers is { Count: > 0 } &&
            reportMembers.Count <= dungeon.PartyActors.Length && reportMembers.Contains(actorId) &&
            reportMembers.Distinct().Count() == reportMembers.Count && reportMembers.All(dungeon.PartyActors.Contains);
    }

    public FormalDungeonReceipt? AdvanceFormalDungeonCards(bool showCards) => owner.Execute(() =>
    {
        if (!Ready || Phase != SessionPhase.Settlement || formalDungeon?.Entry.IsTournament == true || formalDungeon?.Entry.IsCosmo == true || formalDungeon?.Entry.Maze.IsGriefTower == true ||
            formalDungeon?.Entry.IsDazzlementTower == true || formalDungeon?.Entry.IsBossRush == true ||
            WaitingForPartyResult() || formalDungeon?.Settlement is not { Committed: true } settlement)
            return null;
        if (showCards)
        {
            if (!settlement.ScoreScrolled) return null;
            settlement.CardsShown = true;
        }
        else settlement.ScoreScrolled = true;
        return FormalReceipt();
    });

    public FormalFreeCardResult? SelectFormalDungeonFreeCard(byte row, byte card) =>
        owner.Execute(() => SelectFormalDungeonFreeCardCore(row, card, automatic: false));

    FormalFreeCardResult? SelectFormalDungeonFreeCardCore(byte row, byte card, bool automatic)
    {
        if (!Ready || Phase != SessionPhase.Settlement || formalDungeon?.Entry.IsTournament == true || formalDungeon?.Entry.IsCosmo == true || formalDungeon?.Entry.Maze.IsGriefTower == true ||
            formalDungeon?.Entry.IsDazzlementTower == true || formalDungeon?.Entry.IsBossRush == true ||
            formalDungeon?.Settlement is not { Committed: true, CardsShown: true } settlement ||
            row != 0 || card >= DungeonCardView.ChoiceCount || settlement.SelectedCard is { } old && old != card ||
            settlement.Claim is { } pending && (pending.Side != 0 || pending.Choice != card))
            return null;
        if (settlement.SelectedCard is not null)
            return new(FormalReceipt(), null, settlement.MailId, true);
        if (!automatic && settlement.Claim is null && CardChoicesClosed(settlement)) return null;
        InventoryResult? inventory = null;
        bool duplicate = false;
        if (settlement.Pending.Card is { } frozen)
        {
            var policy = settlement.CardPolicy ?? throw new InvalidOperationException("免费牌缺少发放规则");
            DungeonCardReward[] rewards = settlement.Pending.Options?.BlackDiamond is { } bonus ? [frozen, bonus] : [frozen];
            var claim = settlement.Claim ??= new(Selected!, 0, policy.PlanDelivery(Selected!, rewards, Selected!.Level), DateTimeOffset.UtcNow)
                { Choice = card };
            if (!ReferenceEquals(Selected, claim.Expected)) throw new InvalidOperationException("免费牌待提交快照已变化");
            var committed = repository.CommitFreeDungeonCard(owner, claim.Expected, settlement.Pending, claim.Delivery);
            Selected = committed.Character;
            settlement.Card = committed.Reward;
            settlement.BlackDiamond = committed.BlackDiamond;
            settlement.MailId = committed.MailId;
            duplicate = committed.Duplicate;
            inventory = new(true, 0, committed.Inventory)
            {
                Receipt = new(Selected, owner.Generation, SelectionEpoch)
                {
                    Phase = Phase,
                    DungeonIdentity = formalDungeon!.Run.Snapshot.Identity,
                    PreviousSkillSwitchInventory = claim.Expected.SkillSwitchInventory
                }
            };
            settlement.Claim = null;
        }
        settlement.SelectedCard = card;
        return new(FormalReceipt(), inventory, settlement.MailId, duplicate);
    }

    bool CardChoicesClosed(FormalSettlement settlement) => settlement.CardChoicesLocked ||
        settlement.CardWindowOpenedAt is { } opened &&
        (timeProvider ?? TimeProvider.System).GetElapsedTime(opened) >= settlement.CardWindowDuration;

    public bool ScheduleFormalDungeonCard(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (!MatchesCardInstance(receipt) || formalDungeon?.Settlement is not { Committed: true, CardsShown: true,
            SelectedCard: null, AutoRevealScheduled: false, Card: not null } settlement) return false;
        settlement.AutoRevealScheduled = true;
        return true;
    });

    public bool OpenFormalDungeonCardWindow(FormalDungeonReceipt receipt, long openedAt, TimeSpan duration) => owner.Execute(() =>
    {
        if (!MatchesCardInstance(receipt) || formalDungeon?.Settlement is not { AutoRevealScheduled: true,
            CardWindowOpenedAt: null, CardChoicesLocked: false } settlement) return false;
        settlement.CardWindowOpenedAt = openedAt;
        settlement.CardWindowDuration = duration;
        return true;
    });

    public bool LockFormalDungeonCardChoices(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (!MatchesCardInstance(receipt) || formalDungeon?.Settlement is not { Committed: true, CardsShown: true } settlement)
            return false;
        settlement.CardChoicesLocked = true;
        return true;
    });

    // 库存与金币属于同一选角，已排队的顺序同步可以在回城ACK之前送达；不向新选角发布。
    internal bool CanContinueCardRewardPublication(InventoryCommitReceipt receipt) => owner.Execute(() =>
        Ready && receipt.Generation == owner.Generation && receipt.SelectionEpoch == SelectionEpoch && Selected?.Id == receipt.Character.Id);

    public FormalFreeCardResult? RevealFormalDungeonCard(FormalDungeonReceipt receipt) => owner.Execute<FormalFreeCardResult?>(() =>
    {
        if (!MatchesCardInstance(receipt) || formalDungeon?.Settlement is not { Committed: true, CardsShown: true, SelectedCard: null } settlement)
            return null;
        byte choice = settlement.Claim is { Side: 0 } pending ? pending.Choice : formalDungeon.PartySlot;
        return SelectFormalDungeonFreeCardCore(0, choice, automatic: true);
    });

    bool MatchesCardInstance(FormalDungeonReceipt receipt) => Ready && Phase == SessionPhase.Settlement &&
        receipt.Generation == owner.Generation && receipt.SelectionEpoch == SelectionEpoch &&
        formalDungeon?.Entry.IsTournament != true && formalDungeon?.Entry.IsCosmo != true && formalDungeon?.Entry.Maze.IsGriefTower != true &&
        formalDungeon?.Entry.IsDazzlementTower != true && formalDungeon?.Entry.IsBossRush != true &&
        formalDungeon?.Run.Snapshot.Identity == receipt.Snapshot.Identity;

    // 牌面属于已提交实例，与之后德利拉物品服务产生的新库存revision无关。
    public bool CanPublishDungeonCard(FormalDungeonReceipt receipt) => owner.Execute(() =>
        MatchesCardInstance(receipt) && formalDungeon?.Settlement is { Committed: true, CardsShown: true, SelectedCard: not null });

    public bool CanPublishPartyCards(FormalDungeonReceipt receipt) => owner.Execute(() =>
        MatchesCardInstance(receipt) && formalDungeon?.Settlement is { Committed: true });

    public DungeonCardView? FormalCardState(FormalDungeonReceipt receipt) => owner.Execute(() =>
        MatchesCardInstance(receipt) && formalDungeon?.Settlement is { Committed:true } settlement
            ? new DungeonCardView(settlement.Pending.Options,settlement.SelectedCard is not null,settlement.Paid)
                { Slot = formalDungeon.PartySlot, FreeChoice = settlement.SelectedCard ?? 0, PaidChoice = settlement.PaidCard ?? 0,
                    Free = settlement.Card, BlackDiamond = settlement.BlackDiamond } : null);

    public bool CanPublishCardView(FormalDungeonReceipt receipt,DungeonCardView view) => owner.Execute(() =>
        MatchesCardInstance(receipt) && formalDungeon?.Settlement is { Committed:true,CardsShown:true } settlement &&
        settlement.SelectedCard == (view.FreeSelected ? view.FreeChoice : null) && settlement.Paid == view.Paid &&
        settlement.PaidCard == (view.Paid is null ? null : view.PaidChoice) && formalDungeon.PartySlot == view.Slot &&
        settlement.Card == view.Free && settlement.BlackDiamond == view.BlackDiamond);

    public FormalPaidCardResult? SelectFormalDungeonPaidCard(byte row,byte choice,DungeonCardRewardPolicy cards,
        DateTimeOffset? utcNow = null) => owner.Execute(() =>
    {
        if (row is not (1 or 2) || !Ready || Phase != SessionPhase.Settlement || Selected is null || formalDungeon?.Entry.IsTournament == true ||
            formalDungeon?.Settlement is not { Committed:true,CardsShown:true } settlement || settlement.Pending.Options is not { } options ||
            options.PaidDisabled || choice >= DungeonCardView.ChoiceCount ||
            settlement.Claim is { } pending && (pending.Side != 1 || pending.Choice != choice))
            return null;
        var now = utcNow ?? (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (settlement.Paid is not null) return settlement.PaidCard == choice
            ? new FormalPaidCardResult(FormalReceipt() with { BattlePassMissionClock = timeProvider ?? TimeProvider.System },settlement.Paid,null,null,true) : null;
        if ((settlement.Claim is null && CardChoicesClosed(settlement)) || Selected.Inventory.Gold < options.Price) return null;
        var claim = settlement.Claim ??= new(Selected, 1, cards.PlanDelivery(Selected,[options.Paid],Selected.Level,options.Price,now), now)
            { Choice = choice };
        var before = claim.Expected;
        if (!ReferenceEquals(Selected, before)) throw new InvalidOperationException("付费牌待提交快照已变化");
        var committed = repository.CommitPaidDungeonCard(owner,before,settlement.Pending,claim.Delivery,claim.Time);
        if (!committed.Accepted || committed.Character is null || committed.Reward is null)
        {
            settlement.Claim = null;
            return null;
        }
        Selected = committed.Character;
        settlement.Paid = committed.Reward;
        settlement.PaidCard = choice;
        settlement.Claim = null;
        InventoryResult? inventory = committed.Inventory is { } plan ? new(true,0,plan)
        {
            Receipt = new(Selected,owner.Generation,SelectionEpoch)
                {
                    Phase = Phase,
                    DungeonIdentity = formalDungeon.Run.Snapshot.Identity,
                    PreviousQuests = before.ActiveMainQuests,
                    PreviousSkillSwitchInventory = before.SkillSwitchInventory
                }
        } : null;
        return new(FormalReceipt() with { BattlePassMissionClock = timeProvider ?? TimeProvider.System },committed.Reward,inventory,committed.MailId,committed.Duplicate);
    });

    long cardMembershipPublication;

    public CardMembershipReceipt? CardMembershipForClient() => owner.Execute<CardMembershipReceipt?>(() =>
    {
        // 选角初始化还未Ready，但Selected和选角epoch已建立，不能遗漏这次原生状态同步。
        if (Selected is null) return null;
        var membership = repository.LoadCardMembership(owner, Selected.Id, DateTimeOffset.UtcNow);
        return new(Selected, membership, owner.Generation, SelectionEpoch, ++cardMembershipPublication);
    });

    public bool CanPublishCardMembership(CardMembershipReceipt receipt) => owner.Execute(() =>
        receipt.Generation == owner.Generation && receipt.SelectionEpoch == SelectionEpoch &&
        receipt.Publication == cardMembershipPublication && ReferenceEquals(Selected, receipt.Character));

    public CardMembership SetCardMembership(string name,CardMembershipKind kind,long expires) => owner.Execute(() =>
    {
        if (HasPendingInventoryCommit)
            throw new InvalidOperationException("当前业务结果待确认，不能覆盖账号契约快照");
        var result = repository.SetCardMembership(owner,name,kind,expires);
        if (Selected is { } selected)
            Selected = repository.LoadCharacter(owner, selected.Slot) with
            {
                WeddingHall = selected.WeddingHall,
                Disguise = selected.Disguise
            };
        cardMembershipPublication++;
        return result;
    });

    bool HasPendingFormalCard => formalDungeon?.Settlement?.Claim is not null || formalDungeon?.Settlement?.TournamentClaim is not null;
    static bool HasFinishedDungeon(FormalDungeon? dungeon) => dungeon is not null &&
        (dungeon.Settlement is { Committed: true } || dungeon.Run.HasCommittedAltarSettlement || dungeon.Run.HasCommittedDespairClear || (dungeon.Entry.IsPractice || dungeon.Entry.IsCosmo || dungeon.Entry.SuppressOrdinaryResultBoard) &&
            dungeon.SettlementEnabled && dungeon.Run.ClearFact is not null && !dungeon.Run.HasPendingSettlement);

    internal bool CanUseSettlementNpcServices() => !HasPendingFormalCard && Phase == SessionPhase.Settlement && formalDungeon is { } dungeon &&
        (dungeon.Settlement is { Committed: true } || (dungeon.Entry.IsCosmo || dungeon.Entry.SuppressOrdinaryResultBoard || dungeon.Entry.ForcedCreateDelilah) &&
            dungeon.SettlementEnabled && !dungeon.Entry.IsPractice) &&
        dungeon.Run.ClearFact is not null &&
        !dungeon.Run.HasPendingDeath && !dungeon.Run.HasPendingSettlement && !dungeon.Ground.HasPendingOperation &&
        pendingQuestCompletion is null && !HasPendingQuestScene;

    public FormalDungeonReceipt? FormalDungeonResultFocus() => owner.Execute(() =>
        Ready && !HasPendingFormalCard && Phase == SessionPhase.Settlement && !WaitingForPartyResult() &&
        HasFinishedDungeon(formalDungeon) ? FormalReceipt() : null);

    // 强袭副本不支持原地重开（再次挑战需重新走 CMD1547 授权与扣券）；handler 据此把再次挑战按返回城镇处理，避免客户端无应答卡死。
    public bool IsFormalDungeonAssault() => owner.Execute(() => formalDungeon?.Assault is not null);
    public bool AssaultNextHiddenExpected() => owner.Execute(() =>
    {
        if (formalDungeon is not { Assault: { } assault, AssaultRewards: { } rewards }) return false;
        var localNow = (timeProvider ?? TimeProvider.System).GetLocalNow();
        if (assault.DayKey != AssaultModeEntryPolicy.DayKey(localNow)) return false;
        var counts = repository.LoadAssaultDaily(owner, Selected!.Id, assault.DayKey);
        return !assault.Hidden &&
            counts.Clears >= AssaultModeCatalog.DailyClearLimit &&
            counts.Hidden < AssaultModeCatalog.DailyHiddenLimit;
    });
    public DungeonSelectionReceipt? OpenFormalDungeonOtherSelection() => owner.Execute<DungeonSelectionReceipt?>(() =>
    {
        if (!Ready || HasPendingFormalCard || Phase != SessionPhase.Settlement || formalDungeon?.Entry.IsCosmo != false ||
            !HasFinishedDungeon(formalDungeon))
            return null;
        // 普通结算复用自己的退场合同；不借用深渊清波或祭坛免虚弱资格。
        var returning = ReturnFromFormalDungeon();
        if (returning is null) return null;
        CurrentDungeonSelection = new(++dungeonSelectionId, SelectionEpoch, Selected!.Id, Selected.Position, Selected.Position);
        SetState(SessionPhase.MapSelect);
        return new(Selected, owner.Generation, SelectionEpoch, dungeonSelectionId)
        { ConsumableCooldowns = returning.ConsumableCooldowns, ConsumableEffects = returning.ConsumableEffects,
            EnterCounts = returning.EnterCounts };
    });

    public FormalDungeonReceipt? RetryFormalDungeon(FormalDungeonReceipt expected, DungeonCatalog dungeons,
        DungeonRoomCatalog rooms, DungeonMonsterDropCatalog? drops = null, ItemCatalog? items = null, EpicPieceCatalog? pieces = null,
        bool assaultNextHidden = false)
    {
        var original = owner.Execute(() => CanEnterFormalDungeon(expected) ? formalDungeon : null);
        if (original is null) return null;

        uint? retryTarget;
        uint quest;
        AssaultModeSelection? assaultOverride = null;
        AssaultModeRewardServices? assaultRewards = null;
        OperationHopeAdmission? hopeRetry = null;
        if (original.Assault is { } assault)
        {
            if (original.AssaultRewards is not { } rewards) return null;
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var localNow = (timeProvider ?? TimeProvider.System).GetLocalNow();
            if (assault.DayKey != AssaultModeEntryPolicy.DayKey(localNow)) return null;
            var counts = repository.LoadAssaultDaily(owner, expected.Character.Id, assault.DayKey);
            int normalRemaining = Math.Max(0, AssaultModeCatalog.DailyClearLimit - counts.Clears);
            int hiddenRemaining = Math.Max(0, AssaultModeCatalog.DailyHiddenLimit - counts.Hidden);
            var open = rewards.Catalog.DailyOpens.FirstOrDefault(row => row.Dungeons.Contains((int)assault.Parent));
            if (open is null) return null;

            if (assaultNextHidden)
            {
                if (assault.Hidden || normalRemaining > 0 || hiddenRemaining <= 0) return null;
                var decision = AssaultModeEntryPolicy.Select(rewards.Catalog, expected.Character,
                    checked((uint)rewards.Catalog.HiddenBaseDungeon), open.Day, rewards.Pieces, now,
                    System.Security.Cryptography.RandomNumberGenerator.GetInt32, counts, assault.DayKey);
                if (!decision.Accepted || decision.Selection is not { Hidden: true } selected) return null;
                assaultOverride = selected;
                retryTarget = selected.Mission;
                quest = 0;
            }
            else
            {
                if (assault.Hidden || normalRemaining <= 0) return null;
                var decision = AssaultModeEntryPolicy.Select(rewards.Catalog, expected.Character, assault.Parent,
                    open.Day, rewards.Pieces, now, System.Security.Cryptography.RandomNumberGenerator.GetInt32,
                    counts, assault.DayKey, rewards.Items.DungeonFreePasses());
                if (!decision.Accepted || decision.Selection is not { Hidden: false } selected) return null;
                assaultOverride = selected;
                retryTarget = selected.Mission;
                quest = 0;
            }
            assaultRewards = rewards;
        }
        else if (expected.Entry.Hope is { } hopeEntry)
        {
            // 希望1598许可已被上次入场消费；再次挑战按同一抽签规则原地生成新任务与迷宫，复用原Run的draw；未完成的旧希望任务原地替换。
            hopeRetry = DrawOperationHopeAdmission(expected.Character, hopeEntry.Catalog, dungeons, original.Draw, null, replaceAcceptance: true);
            if (hopeRetry is null) { LastFormalDungeonRejection = "operation-hope-retry-admission"; return null; }
            retryTarget = expected.Entry.DungeonId;
            quest = 0;
        }
        else
        {
            retryTarget = expected.Entry.Dimension is { } dimension
                ? checked((uint)dimension.Catalog.RetryTarget(dimension.DungeonId, original.Draw))
                : OrdinaryDungeonContinuation.Target(expected.Entry, dungeons);
            quest = retryTarget is { } target && (target != expected.Entry.DungeonId ||
                DfoServer.Game.Quests.QuestEligibility.Completed(expected.Character).Contains((int)expected.Entry.QuestId))
                ? 0 : expected.Entry.QuestId;
        }

        if (retryTarget is not { } targetId) return null;
        return EnterFormalDungeon(targetId, quest, expected.Entry.Difficulty, dungeons, rooms, drops, items,
            draw: original.Draw, pieces: assaultRewards?.Pieces ?? pieces ?? original.EntryPieces ?? original.HellPieces, requiredCharacter: expected.Character, retry: expected,
            prepareDrops: original.PrepareDrops, practice: expected.Entry.IsPractice, crackRewards: original.CrackRewards,
            hellParty: expected.Entry.HellParty is not null || expected.Entry.IsCosmo || expected.Entry.IsInfernoParty,
            hellLegend: expected.Entry.IsHellLegend, allowDimensionHidden: false,
            assaultRetry: assaultOverride, assaultRetryRewards: assaultRewards, hopeRetry: hopeRetry);
    }
    public bool CanRetryCosmoDungeon(FormalDungeonReceipt expected, bool partyAdmission = false) => owner.Execute(() =>
    {
        if (!Ready || !CanMutatePartyDungeon && partyAdmission || !expected.Entry.IsCosmo || !CanEnterFormalDungeon(expected,partyAdmission) ||
            formalDungeon is not { HellTicket: not null, HellPieces: { } pieces } dungeon ||
            Selected is not { } character) return false;
        if (dungeon.Entry.UsesFatigue && FatigueForClient(character).Remaining == 0 ||
            !InfiniteFatigue && dungeon.Entry.StartFatigue > 0 &&
            (character.Fatigue is not { } fatigue || fatigue.Remaining < dungeon.Entry.StartFatigue ||
             FatigueForClient(character).Remaining < dungeon.Entry.StartFatigue)) return false;
        if (!towns.Areas.TryGetValue((character.Position.Town, character.Position.Area), out var area) ||
            area.DungeonWorldMap is not { } world || !towns.DungeonMaps.TryGetValue(world, out var map)) return false;
        // 只规划，不扣票；实际再挑战仍复验任务、资源，并在原入场事务内扣票与疲劳。
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (HellPartyEntryCost.CosmoPass(character.Inventory, dungeon.CosmoPasses, pieces, now).Ticket is not null) return true;
        var invitations = HellPartyEntryCost.Plan(character.Inventory, map.HellItemConditions, dungeon.CosmoInvitationCount, pieces, now);
        return invitations.Plan is { } plan &&
            HellPartyEntryCost.Plan(plan.After, HellPartyEntryCost.LegendStones, dungeon.CosmoStoneCount, pieces, now).Ticket is not null;
    });
    public bool CanRetryEpicRoadDungeon(FormalDungeonReceipt expected, bool partyAdmission = false) => owner.Execute(() =>
    {
        if (!Ready || partyAdmission || !expected.Entry.SuppressOrdinaryResultBoard ||
            expected.Entry.DungeonId is not (400000097 or 400000098) ||
            !CanEnterFormalDungeon(expected) || formalDungeon is not { } dungeon ||
            Selected is not { } character) return false;
        if (serverEvents?.Read(Game.Events.ServerEventService.EpicRoadId).Active != true) return false;
        if (dungeon.Entry.UsesFatigue && FatigueForClient(character).Remaining == 0 ||
            !InfiniteFatigue && dungeon.Entry.StartFatigue > 0 &&
            (character.Fatigue is not { } fatigue || fatigue.Remaining < dungeon.Entry.StartFatigue ||
             FatigueForClient(character).Remaining < dungeon.Entry.StartFatigue)) return false;
        var done = QuestEligibility.Completed(character);
        if (SelectionRejection(character, done, dungeon.Entry.DungeonId) is not null) return false;
        if (incounts is not null)
        {
            int id = checked((int)dungeon.Entry.DungeonId);
            var row = IncountRow(dungeon.Entry.DungeonId);
            var period = IncountPeriod(row?.CountKey ?? id);
            if (row is not null && !DungeonIncountPolicy.CanEnter(row, repository.LoadDungeonIncount(owner, character.Id, row.CountKey, period)) ||
                AccountCharges(id).Any(charge => charge.Check && repository.LoadAccountDungeonIncount(owner, charge.Dungeon, charge.Period) >=
                    (long)charge.Limit + repository.LoadAccountDungeonIncountExtra(owner, charge.Dungeon, charge.Period)))
                return false;
        }
        if (dungeon.Entry.EntryItem is { } entryItem)
        {
            if (dungeon.EntryPieces is not { } entryPieces) return false;
            var spent = InventoryMaterialConsumptionService.Plan(character.Inventory,
                [new ItemMaterialCost(entryItem.ItemId, entryItem.Count)], entryPieces,
                (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (!spent.Accepted || spent.Plan is null) return false;
        }
        return true;
    });
}
