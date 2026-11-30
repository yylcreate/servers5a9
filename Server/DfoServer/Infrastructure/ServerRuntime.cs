using DfoServer.Development.Dungeons;
using System.Collections.Frozen;
using System.Collections.Immutable;
using DfoServer.Game.Session;
using DfoServer.Game.Accounts;
using DfoServer.Game.Caching;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Development;
using DfoServer.Game.Auth;
using DfoServer.Network;
using DfoServer.Network.Management;
using DfoServer.Network.Handlers;
using DfoServer.Network.Handlers.Inventory;
using DfoServer.Game.ExpertJob;
using DfoServer.Game.Inventory.Services;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.GameWorld.Dungeons;
using PvfLib;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Quests;
using DfoServer.Game.Rental;
using DfoServer.Game.Settings;
using DfoServer.Game.Dungeons;
using DfoServer.Game.BattlePass;
using System.Diagnostics;
using DfoServer.GameWorld.Channels;
using DfoServer.Game.Strongway2019;

namespace DfoServer.Infrastructure;
// 唯一装配入口：按领域增加模块及依赖，不在协议循环中维护业务分支。
internal static class ServerRuntime
{
    // 超时空之战的世界地图次数显示用；PVF 缺这份表时不下发，解析失败照常报错。
    static DungeonIncountCatalog? LoadIncounts(PvfArchive pvf) => pvf.Contains(DungeonIncountCatalog.Path) ? DungeonIncountCatalog.Load(pvf) : null;

    // 网吧身份默认开启：缺少 pc-room.json 或未写 enabled 时为开；显式 false 才关闭，GM on/off 会落盘该文件。
    internal static bool PremiumPcRoomDefault(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, "pc-room.json");
        if (!File.Exists(path)) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                throw new InvalidDataException("pc-room.json 必须是 JSON 对象：" + path);
            if (!document.RootElement.TryGetProperty("enabled", out var enabled)) return true;
            return enabled.ValueKind switch
            {
                System.Text.Json.JsonValueKind.True => true,
                System.Text.Json.JsonValueKind.False => false,
                _ => false
            };
        }
        catch (System.Text.Json.JsonException error)
        {
            throw new InvalidDataException("pc-room.json 必须是 JSON 对象：" + path, error);
        }
    }

    // 与其它运行配置一样先写临时文件再替换；失败向上抛出，调用方不发布新值。
    internal static void WritePremiumPcRoomDefault(string dataDirectory, bool enabled) =>
        RuntimeConfigurationFile.Write(dataDirectory, "pc-room.json", "{\"enabled\":" + (enabled ? "true" : "false") + "}");

    static Stream OpenShipped(string logicalName) =>
        typeof(ServerRuntime).Assembly.GetManifestResourceStream(logicalName)
        ?? throw new InvalidDataException("程序缺少内置资源：" + logicalName);

    // 外置文件优先，任何部署形态都一样：运维直接改安装目录里的配置即可生效，不必重建程序；
    // 文件缺失才回退同版本内置资源。外置文件同时是运维关闭某个频道的唯一开关
    // （2026-10-30 实机：单文件发行包若绕过它就会把已关闭的频道又带回来），不能按部署形态跳过。
    static Stream OpenDefaultOrShipped(string shippedFile, string logicalName, string? resourcesDirectory = null)
    {
        string path = Path.Combine(resourcesDirectory ?? Path.Combine(AppContext.BaseDirectory, "Resources"), shippedFile);
        return File.Exists(path) ? File.OpenRead(path) : OpenShipped(logicalName);
    }

    // 把实际生效的来源写进日志：改了外置文件却没生效时，能一眼看出读的是哪一份。
    static void LogResourceSource(ServerLog log, string stage, string shippedFile, string? resourcesDirectory = null)
    {
        string path = Path.Combine(resourcesDirectory ?? Path.Combine(AppContext.BaseDirectory, "Resources"), shippedFile);
        log.Write("resource_source", new { Stage = stage, Source = File.Exists(path) ? "external" : "bundled", Path = path });
    }

    // 显式给出路径时始终按外置读取，供夹具与运维指定文件；缺失才回退内置脚本。
    internal static ChannelCatalog LoadChannels(string path) =>
        ParseChannels(File.Exists(path) ? File.OpenRead(path) : OpenShipped("DfoServer.Resources.channel.txt"));

    internal static ChannelCatalog LoadChannels() =>
        ParseChannels(OpenDefaultOrShipped("channel.txt", "DfoServer.Resources.channel.txt"));

    static ChannelCatalog ParseChannels(Stream stream)
    {
        using (stream)
        using (var reader = new StreamReader(stream))
            return ChannelCatalog.Parse(reader.ReadToEnd());
    }

    // 漏掉内置回退会让服务端在「Cash shop promotions」阶段直接以 FileNotFoundException 结束（2026-10-30 实机）。
    internal static string ReadShippedPromotionConfig(string? resourcesDirectory = null)
    {
        using var stream = OpenDefaultOrShipped("cash-shop-promotions.json", "DfoServer.Resources.cash-shop-promotions.json", resourcesDirectory);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static CashShopPromotionCatalog LoadCashShopPromotions(ItemResources items, string? json = null,
        IReadOnlySet<int>? hellTicketIds = null) =>
        CashShopPromotionCatalog.Parse(json ?? ReadShippedPromotionConfig(), items.CashShop, items.Items.Get,
            rules => new PromotionConsumerValidation(items.Items, items.Boosters, items.AvatarPackages, items.CashShop,
                items.EpicPieces, items.Contracts, items.RandomOptions, items.AttributePairs,
                items.Creatures, items.CollectBoxes, items.LimitCubes, items.Enchantments, items.Enhancements, items.RecoveryConsumables,
                items.Amplifications, items.AmplifyUpgrades,
                items.SpringTreasureAvatars, new SpringTreasureDropPolicy(items.SpringTreasureAvatars, items.Items.Get(490705287)),
                creatureEggs: items.CreatureEggs, avatarCompounds: items.AvatarCompounds,
                hellTicketIds: hellTicketIds, recipes: items.ItemRecipes,
                makingSkills: items.ItemMakingSkills, expertJobs: () => items.ExpertJobs).Validate(rules));

    public static ServerHost Create(ServerOptions options, PvfArchive pvf, CharacterRepository repository, TownCatalog towns, CharacterCatalog characters,
        SkillLearningCatalog learning, ItemResources itemResources, ServerLog log, QuestCatalog quests,
        TutorialCatalog? tutorials = null, TutorialScenes? tutorialScenes = null,
        GameWorld.Adventure.AdventureCatalog? adventureCatalog = null,
        GameWorld.Adventure.AdventureExpeditionCatalog? expeditionCatalog = null, TimeProvider? clock = null,
        CharacterGrowthCatalog? growthCatalog = null, Game.Raids.LukeRaidStartPolicy? lukeStartPolicy = null,
        Func<int, int>? evildomHiddenDraw = null, Func<CashShopPromotionCatalog>? promotions = null, bool enablePromotionPage = false,
        Random? fiendwarMazeRandom = null, CashShopPromotionConfiguration? promotionConfiguration = null,
        Func<int, ItemTemplate>? promotionItemResolver = null, bool epicRoad2019Enabled = false, DungeonCatalog? dungeonCatalog = null,
        bool enableMonsterMockBattle = true, SecretShopCatalog? secretShopRules = null)
    {
        quests = quests.WithCreatures(itemResources.Creatures).WithItems(itemResources.Items);
        var questStages = StartupStage.Run(log, "Quest stage graph", () => QuestStageGraph.Build(quests));
        log.Write("startup", new { Stage = "Creature evolution index", State = "starting" });
        var evolutionTimer = Stopwatch.StartNew();
        itemResources.Creatures.PrepareEvolutions();
        log.Write("startup", new { Stage = "Creature evolution index", State = "complete",
            ElapsedMs = Math.Round(evolutionTimer.Elapsed.TotalMilliseconds, 3) });
        var channels = StartupStage.Run(log, "Channel definitions", () => LoadChannels(Path.Combine(options.ResourcesDirectory, "channel.txt")));
        var gameChannels = new GameChannelListeners(options, channels);
        log.Write("startup", new { Stage = "Runtime assembly", State = "starting" });
        LogResourceSource(log, "Channel script", "channel.txt", options.ResourcesDirectory);
        LogResourceSource(log, "Cash shop promotions", "cash-shop-promotions.json", options.ResourcesDirectory);
        LogResourceSource(log, "Independent attribute pairs", "independent-attribute-pairs.json", options.ResourcesDirectory);
        if (!itemResources.ItemMakingSkills.Available)
            log.Write("resource_warning", new { Stage = "Item making skills", Missing = "etc/itemmakingskill.etc", Disabled = "带制作熟练度声明的配方" });
        var timer = Stopwatch.StartNew();
        var attributePairs = itemResources.AttributePairs;
        log.Write("startup", new { Stage = "Independent attribute pairs", State = "complete",
            attributePairs.Revision, attributePairs.ValidatedFamilies, Reason = attributePairs.UnavailableReason });
        // 支持模板全集在监听就绪前准备，首位玩家选角不承担STK扫描。
        var boosterTimer = Stopwatch.StartNew();
        int dailyBoosterTemplates = itemResources.Boosters.DailyRetainedTemplateIds.Count;
        log.Write("startup", new { Stage = "Daily retained boosters", State = "complete",
            SupportedTemplates = dailyBoosterTemplates, ScannedTemplates = itemResources.Boosters.DailyRetainedScannedTemplates,
            ElapsedMs = Math.Round(boosterTimer.Elapsed.TotalMilliseconds, 3) });
        var gameCache = new GameCache();
        var owners = new AccountOwners(gameCache);
        var online = new OnlineSessionDirectory(gameCache);
        var social = new Game.Social.SocialService(repository, online);
        var socialProjection = new SocialProjection(social, repository);
        var trades = new Game.Trade.TradeRegistry();
        var tradeHandler = new TradeHandler(trades, online, itemResources.Items, itemResources.GoldLimits, log);
        var pvpRatingCatalog = new GameWorld.Pvp.PvpRatingCatalog(pvf);
        var pvpRatingCalculator = new Game.Pvp.PvpRatingCalculator(pvpRatingCatalog);
        var pvpRatings = new Game.Pvp.PvpRatingSettlement(repository, pvpRatingCalculator);
        var totalRatings = new Game.Pvp.PvpTotalRatingSettlement(repository, pvpRatings, pvpRatingCalculator);
        var pvpMissionCatalog = new GameWorld.Pvp.PvpMissionCatalog(pvf);
        foreach (var reward in pvpMissionCatalog.Definitions.Concat(pvpMissionCatalog.DailyDefinitions).SelectMany(row => row.Rewards).DistinctBy(row => row.ItemId))
            _ = itemResources.Items.Get(reward.ItemId);
        var pvpMissionBook = new Game.Pvp.PvpMissionBook(pvpMissionCatalog, repository, pvpRatings,
            itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, clock);
        var pvpMissions = new PvpMissionProjection(pvpMissionBook);
        var arenaRules = new GameWorld.Pvp.PvpArenaCatalog(pvf);
        itemResources.Items.TryGet(Game.Pvp.PvpTotalTeamRename.CardId, out var totalRenameCard);
        var totalTeams = new Game.Pvp.PvpTotalTeamService(repository, arenaRules, totalRenameCard, clock);
        var arena = new Game.Pvp.PvpArenaService(gameCache, arenaRules, repository, ratings: pvpRatings,
            totalTeams: totalTeams, totalRatings: totalRatings, totalSkills: learning, quests: quests);
        // GM notice 的公告出口：与 GM 聊天帧注入共用在线连接目录，帧内编码由 ServerNoticePackets 负责。
        var noticeSender = new GmNoticeSender(online);
        var accounts = new AuthenticationService(new AuthenticationRepository(Path.Combine(options.DataDirectory, "game.db")));
        accounts.EnsureDevelopmentAccount();
        // 网吧身份缺省开启；GM 的 pc-room on/off 先落盘 pc-room.json，重启沿上次选择。
        var supportStore = new Game.Settings.SupportCompanionStore(options.DataDirectory);
        var accountSupportStore = new AccountSupportSelectionStore(options.DataDirectory);
        var fatigueStore = new AccountFatigueStore(options.DataDirectory);
        var adventurerStore = new AdventurerBenefitStore(options.DataDirectory);
        var adventurerBenefits = new Game.Events.AdventurerBenefitService(new GameWorld.Events.AdventurerBenefitCatalog(pvf),
            adventurerStore.Read(), adventurerStore.Write);
        var returningCatalog = new GameWorld.Events.ReturningAdventurerCatalog(pvf);
        foreach (var reward in returningCatalog.Missions.Select(row => row.Reward).Append(returningCatalog.Welcome).Append(returningCatalog.Daily))
            _ = itemResources.Items.Get(reward.ItemId);
        var returningAntiEvil = new Game.Characters.CharacterAntiEvil(itemResources.Items, new(pvf),
            itemResources.RecoveryConsumables, clock, itemResources.Contracts, sets: new(pvf));
        var parties = new Game.Party.PartyService(repository, clock, gameCache, guideStore: repository,
            inviteAntiEvil: returningAntiEvil.Compute);
        repository.ConfigureReturningAdventurers(returningCatalog, adventurerBenefits, returningAntiEvil.Compute, clock);
        var debugSettings = new GameDebugSettings(supportStore.Read(), supportStore.Write,
            fatigueStore.Read(), fatigueStore.Write,
            initialPremiumPcRoom: PremiumPcRoomDefault(options.DataDirectory),
            persistPcRoom: enabled => WritePremiumPcRoomDefault(options.DataDirectory, enabled))
        { SupportProfiles = GameWorld.Dungeons.SupportCompanionCatalog.Load(pvf), AdventurerBenefits = adventurerBenefits };
        debugSettings.ReturningAdventurers = new Game.Events.ReturningAdventurerService(repository, returningCatalog, adventurerBenefits,
            itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, debugSettings, clock);
        var monsterBattleLevels = new DungeonBattleLevelConfiguration(options.DataDirectory);
        monsterBattleLevels.Reload();
        log.Write("monster_battle_level_config", new { Rules = monsterBattleLevels.Settings.Current.Rules.Count });
        var monsterAi = new MonsterAiConfiguration(options.DataDirectory);
        monsterAi.Reload();
        log.Write("monster_ai_config", new { monsterAi.Settings.Current.Enabled, Rules = monsterAi.Settings.Current.Rules.Count });
        var dropControl = new DungeonDropConfiguration(options.DataDirectory);
        dropControl.Reload();
        log.Write("dungeon_drop_config", new { dropControl.Settings.Current.Enabled, Rules = dropControl.Settings.Current.Rules.Length });
        var expertStores = new ExpertJobStoreBoard();
        var marriageCatalog = GameWorld.Marriage.MarriageCatalog.Load(pvf);
        var presence = new TownPresence(towns, channels.GameIdentity, clock, debugSettings, expertStores,
            new Network.Builders.MarriageAppearance(marriageCatalog, itemResources.Items));
        var expertJobs = itemResources.ExpertJobs;
        string expertPolicyPath = Path.Combine(options.DataDirectory, "expert-job-compatibility.json");
        var expertPolicy = File.Exists(expertPolicyPath)
            ? System.Text.Json.JsonSerializer.Deserialize<Game.ExpertJob.ExpertJobCompatibility>(File.ReadAllText(expertPolicyPath),
                new System.Text.Json.JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                ?? throw new InvalidDataException("副职业兼容配置不能为空")
            : new Game.ExpertJob.ExpertJobCompatibility();
        expertPolicy.Validate();
        var machineDisassembly = new Game.ExpertJob.ExpertJobDisassembly(
            new InventoryDisjointService(itemResources.Items, itemResources.Disjoint, itemResources.GoldLimits, itemResources.EpicPieces, expertJobs: expertJobs, clock: clock),
            expertJobs, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, expertPolicy, clock);

        var enchantmentService = new InventoryEnchantmentService(itemResources.Items, itemResources.Enchantments, clock);
        var mailbox = new Game.Mailbox.MailboxService(repository, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
        var mailboxProjection = new MailboxProjection(mailbox, online);
        var creatureTransportMailPolicy = new CreatureTransportMailPolicy(1);
        var titleCatalog = new TitleCatalog(pvf, quests);
        var npcFavor = new NpcFavorCatalog(pvf);
        var settings = new ClientSettingsService(new ClientSettingsRepository(Path.Combine(options.DataDirectory, "game.db")),
            CharacterEmotionCatalog.Load(pvf), titleCatalog, npcFavor);
        var chatEmoticons = ChatEmoticonCatalog.Load(pvf, itemResources.Contracts);
        var settingsProjection = new SettingsProjection(settings, chatEmoticons);
        var questParameters = QuestRewardParameterCatalog.Load(pvf);
        var questConnections = QuestConnectionCatalog.Load(pvf);
        var imageCommunication = ImageCommunicationCatalog.Load(pvf, towns);
        // 公会参数（建会花费、仓库格数、等级经验曲线）：数值只从 PVF 读，业务层不写死常数。
        var guildParameters = new GameWorld.Guilds.GuildParameterCatalog(pvf);
        foreach (var repair in repository.RepairGuildLevels(guildParameters))
            log.Write("startup", new { Stage = "Guild level recovery", State = "complete", repair.GuildId,
                repair.Tier, repair.PreviousLevel, repair.Level, repair.Experience });
        foreach (var raise in repository.RaiseGuildCargoCapacity(guildParameters.CargoSizeLimit))
            log.Write("startup", new { Stage = "Guild cargo capacity", State = "raised", raise.GuildId,
                raise.PreviousCapacity, raise.Capacity });
        var guildDungeons = new GameWorld.Guilds.GuildDungeonCatalog(pvf);
        var titleService = new Game.Titles.TitleAchievementService(titleCatalog, quests, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
        var titleProjection = new TitleProjection(titleService);
        adventureCatalog ??= new GameWorld.Adventure.AdventureCatalog(pvf);
        var adventureProjection = new AdventureProjection(adventureCatalog, clock);
        var adventureWeeklyProjection = new AdventureWeeklyProjection(options.AdventureWeekly, log);
        var adventureRepresentatives = new Game.Adventure.AdventureRepresentativeService(adventureCatalog);
        expeditionCatalog ??= new GameWorld.Adventure.AdventureExpeditionCatalog(pvf);
        var expeditionService = new Game.Adventure.AdventureExpeditionService(adventureCatalog, expeditionCatalog);
        var expeditionProjection = new AdventureExpeditionProjection(expeditionService, clock);
        var growth = growthCatalog ?? CharacterGrowthCatalog.Load(pvf, learning);
        var privateCharacters = new Game.Pvp.PvpPrivateCharacterService(characters,PvpPrivateCharacterCatalog.Load(pvf),
            learning,growth,itemResources.Items,towns);
        var experienceBonuses = new Game.Characters.ExperienceBonusService(itemResources.Items, itemResources.RecoveryConsumables,
            GameWorld.Characters.ExperienceBonusCatalog.Load(pvf), new Game.Guild.GuildExperienceBonusProvider(repository),
            missingTemplate: (request, item) => log.Write("resource_warning", new
            {
                Source = "experience_bonus", Reason = "equipped_item_template_missing", CharacterId = request.Character.Id,
                request.Event, request.DungeonId, ItemId = item.Core.ItemId, item.Uid, Slot = item.Position.Index
            }), clock: clock, adventurerBenefits: adventurerBenefits);
        tutorials ??= new TutorialCatalog(pvf);
        var questProjection = new QuestProjection(quests,questParameters,itemResources.Items,itemResources.GoldLimits,itemResources.EpicPieces,growth);
        var stats = new Game.Characters.CharacterStatComputer(characters);
        var skillSwitchInventory = new Game.Skills.SkillSwitchInventoryService(
            itemResources.Items,
            SwitchingSupportSkillCatalog.Load(pvf),
            clock);
        // 建会认证申请与入城补投：入城序列只依赖窄投递接口（顺序模式：创建者与被邀请方不同时在线）。
        var guildPermits = new Game.Guild.GuildPermitRegistry();
        var guildPermitDelivery = new GuildPermitDelivery(guildPermits);
        var devil = new DevilContractService(itemResources.DevilContracts, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
        var serverItemRules = ServerItemUsageCatalog.Load(pvf);
        var epicProduction = new EpicProductionCatalog(pvf);
        var epicAbilities = new EpicProductionAbilityCatalog(pvf);
        string epicPolicyPath=Path.Combine(options.DataDirectory,"epic-production-compatibility.json");
        var epicPolicy=File.Exists(epicPolicyPath)
            ? System.Text.Json.JsonSerializer.Deserialize<Game.EpicProduction.EpicProductionCompatibility>(File.ReadAllText(epicPolicyPath),
                new System.Text.Json.JsonSerializerOptions { UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                ?? throw new InvalidDataException("史诗加工兼容配置为空")
            : new Game.EpicProduction.EpicProductionCompatibility();
        epicPolicy.Validate();
        log.Write("startup",new { Stage="Epic production compatibility",State="complete",epicPolicy.GreatSuccessPercent,
            Policy="Independent per processing operation; not original min/max scheduling" });
        var epicProductionProjection=new EpicProductionProjection(clock);
        var collectBoxProjection = new CollectBoxProjection(itemResources.CollectBoxes, clock,
            itemResources.EpicCollection, itemResources.EpicCollectionNativeBox);
        var incounts = LoadIncounts(pvf);
        var ticketRewardLimits = incounts is null ? null : ClearRewardLimitCatalog.Load(pvf);
        var weaponSkinService = new InventorySkinStorageService(itemResources.Items, itemResources.Skins,
            itemResources.GoldLimits, itemResources.EpicPieces, itemResources.Contracts, clock);
        log.Write("weapon_skin_catalog", new { Recipes = itemResources.Skins.Recipes.Count,
            Weapons = itemResources.Skins.Weapons.Count, DamageFonts = itemResources.Skins.DamageFonts.Count,
            Cutscenes = itemResources.Skins.Cutscenes.Count,
            Enabled = itemResources.Skins.Recipes.Count > 0 && itemResources.Skins.Weapons.Count > 0 });
        var weaponSkinProjection = new SkinStorageProjection(weaponSkinService, parties, presence);
        dungeonCatalog ??= epicRoad2019Enabled
            ? DungeonCatalog.Load(pvf, EpicRoadResourcePaths.Dungeons, EpicRoadResourcePaths.Maps)
            : DungeonCatalog.Load(pvf);
        var marriageSupply = dungeonCatalog.ContainsDungeon((int)Game.Dungeons.MarriageDungeonAdmission.DungeonId)
            ? Game.Marriage.MarriageDungeonDailySupply.Create(dungeonCatalog.Get((int)Game.Dungeons.MarriageDungeonAdmission.DungeonId)) : null;
        if (marriageSupply is not null && !itemResources.Items.TryGet(marriageSupply.ItemId, out _))
        {
            log.Write("resource_warning", new { Source = "marriage_daily_supply", Reason = "missing_ticket_template", marriageSupply.ItemId });
            marriageSupply = null;
        }
        var serverItemCycles = new ServerItemCycleService(serverItemRules, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, clock, marriageSupply);
        repository.MarriageResources = marriageCatalog;
        var marriageProjection = new MarriageProjection(repository, marriageCatalog, online, characters.DefaultAppearance, itemResources.Items, clock);
        var events = new Game.Events.ServerEventService(new ServerEventRepository(Path.Combine(options.DataDirectory, "game.db")), clock);
        Game.Events.EndlessAdventurePolicy? endlessAdventure = null;
        if (itemResources.Items.TryGet(Game.Events.EndlessAdventurePolicy.CoinId, out var energyCoin) && energyCoin.AccountMaterial is not null)
        {
            endlessAdventure = new(energyCoin, debugSettings, clock ?? TimeProvider.System);
            repository.EndlessAdventure = endlessAdventure;
            log.Write("startup", new { Stage = "Endless adventure", Event = Game.Events.EndlessAdventurePolicy.EventId,
                Coin = energyCoin.Id, Available = endlessAdventure.Available });
        }
        Game.Events.PcRoomTimePointService? pcRoomTimePoint = null;
        Game.Events.DailyAttendanceService? dailyAttendance = null;
        if (pvf.Contains(GameWorld.OnlineEvents.DailyAttendanceCatalog.ResourcePath))
        {
            var attendanceCatalog = GameWorld.OnlineEvents.DailyAttendanceCatalog.Load(pvf, itemResources.Items);
            dailyAttendance = new(repository, attendanceCatalog, itemResources.Items, events, debugSettings, clock);
            log.Write("startup", new { Stage = "Daily attendance rewards", Daily = attendanceCatalog.Daily.Length,
                Accumulated = attendanceCatalog.Accumulated.Length, Resource = GameWorld.OnlineEvents.DailyAttendanceCatalog.ResourcePath });
        }
        Game.Events.WeeklyAttendanceService? weeklyAttendance = null;
        if (pvf.Contains(GameWorld.OnlineEvents.WeeklyAttendanceCatalog.ResourcePath))
        {
            var weeklyCatalog = GameWorld.OnlineEvents.WeeklyAttendanceCatalog.Load(pvf, itemResources.Items);
            repository.ConfigureWeeklyAttendance(weeklyCatalog, clock);
            weeklyAttendance = new(repository, weeklyCatalog, itemResources.Items, events, debugSettings, clock);
            log.Write("startup", new { Stage = "Weekly attendance", weeklyCatalog.Weeks,
                Resource = GameWorld.OnlineEvents.WeeklyAttendanceCatalog.ResourcePath });
        }
        Game.MonsterMockBattle.MonsterMockBattleService? monsterMockBattle = null;
        if (enableMonsterMockBattle && pvf.Contains(GameWorld.MonsterMockBattle.MonsterMockBattleCatalog.ResourcePath))
        {
            var mockCatalog = GameWorld.MonsterMockBattle.MonsterMockBattleCatalog.Load(pvf);
            string settingsPath = Path.Combine(options.DataDirectory, "MonsterMockBattle", "settings.json");
            var mockSettings = File.Exists(settingsPath)
                ? System.Text.Json.JsonSerializer.Deserialize<Game.MonsterMockBattle.MockBattleSettings>(File.ReadAllText(settingsPath),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ??
                    throw new InvalidDataException("怪物模拟战配置为空") : new Game.MonsterMockBattle.MockBattleSettings();
            monsterMockBattle = new(repository, mockCatalog, mockSettings, itemResources.Items, itemResources.GoldLimits,
                itemResources.EpicPieces, events, clock, debugSettings: debugSettings);
            log.Write("startup", new { Stage = "Monster mock battle", Cards = mockCatalog.Cards.Count,
                Worlds = mockCatalog.Worlds.Count, SettingsFile = File.Exists(settingsPath) });
        }
        if (pvf.Contains(GameWorld.OnlineEvents.PcRoomTimePointCatalog.ResourcePath))
        {
            var onlineCatalog = GameWorld.OnlineEvents.PcRoomTimePointCatalog.Load(pvf, itemResources.Items);
            pcRoomTimePoint = new(repository, onlineCatalog, itemResources.Items, events, debugSettings, clock);
            log.Write("startup", new { Stage = "Cumulative online rewards", Daily = onlineCatalog.Daily.Length,
                Period = onlineCatalog.Period.Length, Resource = GameWorld.OnlineEvents.PcRoomTimePointCatalog.ResourcePath });
        }
        if (promotionConfiguration is not null) promotionConfiguration.Changed += events.NotifyPromotionChanged;
        var promotionItem = promotionItemResolver ?? itemResources.Items.Get;
        var cashPromotions = promotions is null ? null : new Game.CashShopPromotions.CashShopPromotionService(promotions, promotionItem);
        var knightShields = new InventoryKnightShieldService(itemResources.Items.Get, itemResources.KnightShields, clock);
        var promotionPageService = promotions is not null && (enablePromotionPage ||
            promotions().Activities.Any(entry => entry.Configuration.Rules.Scope == Game.CashShopPromotions.CashShopPromotionPageService.Scope &&
                entry.Availability == PromotionAvailability.Active))
            ? new Game.CashShopPromotions.CashShopPromotionPageService(repository, promotionItem) : null;
        var promotionPage = promotionPageService is not null
            ? new PromotionPageProjection(promotions!, promotionPageService) : null;
        var commonBalanceMaterials = itemResources.CommonExchangeMaterials;
        if (!serverItemRules.AccountRefills.IsEmpty)
            commonBalanceMaterials = commonBalanceMaterials.Union(serverItemRules.AccountRefills.Select(row => row.ItemId)
                .Where(id => itemResources.Items.TryGet(id, out var template) && template.AccountMaterial is { CommonInventory: true }))
                .ToFrozenSet();
        var projection = new TownProjection(towns, stats, presence, itemResources.EpicPieces, mailboxProjection, settingsProjection, questProjection, learning, titleProjection, adventureProjection, clock, guildPermitDelivery, devil, collectBoxProjection, weaponSkinProjection, parties: parties, epicProduction: epicProductionProjection, dungeons: dungeonCatalog, marriage: marriageProjection, events: events, mileageShop: itemResources.CashShop.Mileage, promotionCatalog: promotionPageService is null ? null : promotions, promotionPages: promotionPageService, items: itemResources.Items, knightShields: knightShields, epicRoadAvailable: epicRoad2019Enabled, cashShop: itemResources.CashShop,
            commonBalanceMaterials: commonBalanceMaterials);
        var creatures = new Game.Creatures.CreatureService(itemResources.Creatures, clock, towns, itemResources.Items);
        var creatureProjection = new CreatureProjection(creatures, presence, questProjection);
        var inventoryProjection = new InventoryProjection(stats, projection, itemResources.EpicPieces, creatureProjection, weaponSkinProjection);
        var upgradeAnnouncements = new EquipmentUpgradeAnnouncementProjection(online, itemResources.Items,
            itemResources.AmplifyUpgrades.ReinforceRules.NoticeLevel, itemResources.AmplifyUpgrades.Rules.NoticeLevel, log);
        var inventoryBoosters = new InventoryBoosterService(itemResources.Items, itemResources.Boosters, itemResources.GoldLimits,
            itemResources.EpicPieces, debugSettings: debugSettings, contracts: itemResources.Contracts,
            avatars: itemResources.AvatarPackages, clock: clock, randomOptions: itemResources.RandomOptions, attributePairs: attributePairs, dropControl: dropControl.Settings);
        var totalTeamProjection = new PvpTotalTeamProjection(learning, stats, log);
        var marriageHandler = new MarriageHandler(repository, marriageCatalog, itemResources.Items,
            new Game.Marriage.MarriageInventoryPlanner(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, clock),
            towns, projection, online, inventoryProjection, log, characters, clock);
        var marriageScheduler = new MarriageWeddingScheduler(repository, marriageCatalog, itemResources.Items, online, marriageProjection, log, clock);
        // 装扮预设：容量/列表在选角就绪后下发；扩展券走CMD515 action216。
        var avatarPresetService = new Game.Inventory.Services.AvatarPresetService(itemResources.Items, itemResources.Contracts, towns, clock);
        var avatarPresetProjection = new Network.Projection.Inventory.AvatarPresetProjection();
        var avatarPresetHandler = new Network.Handlers.AvatarPresetHandler(avatarPresetService, avatarPresetProjection, inventoryProjection, log);
        var weaponSkinHandler = new SkinStorageHandler(weaponSkinService, inventoryProjection, weaponSkinProjection, log, online);
        // GM 团本时段：入城投影与 GM 网页共用同一实例，网页写入后下一次入城/换频道即按新表下发 EVENT_INFO。
        var raidWindows = new Game.Raids.RaidEntryStore(options.DataDirectory);
        projection.RaidWindows = raidWindows;
        var rentalHandler = new RentalHandler(new RentalService(itemResources.Rental, itemResources.Items, towns, clock), inventoryProjection, log);
        var creatureHandler = new CreatureHandler(creatures, creatureProjection, log, inventoryProjection);
        // 建会认证的跨连接投递：被邀请方连接收 0x2AD/0x2AF，创建者连接收金币差额与 0x2AE/0x47/0x3A。
        var guildDungeonProjection = new GuildDungeonProjection(guildDungeons);
        var guildPanels = new Game.Guild.GuildPanelService(repository, online);
        var guildHongbao = new Game.Guild.GuildHongbaoService(repository, itemResources.GuildHongbao, clock);
        var guildRanking = new Game.Guild.GuildRankingService(repository,
            new GameWorld.Guilds.GuildRankingCatalog(pvf), guildDungeons, pvpRatingCatalog, clock);
        var guildProjection = new GuildProjection(inventoryProjection, presence, guildPanels);
        var guildInvitations = new Game.Guild.GuildInvitations();
        var guildManagement = new Game.Guild.GuildManagementService(repository, online, guildInvitations, guildPermits, ranking: guildRanking);
        var guildApplications = new Game.Guild.GuildApplications(repository, guildManagement, clock, guildRanking);
        var guildManagementProjection = new GuildManagementProjection(guildManagement, guildPanels, presence) { Dungeons = guildDungeonProjection };
        var guildCargoService = new Game.Guild.GuildCargoService(repository, itemResources.Items, itemResources.GuildCargo, online,
            guildParameters.CargoSizeLimit, clock);
        var guildCargoProjection = new GuildCargoProjection(guildCargoService, inventoryProjection);
        var guildContents = itemResources.GuildContents;
        var guildEconomyService = new Game.Guild.GuildEconomyService(repository, guildContents, itemResources.Items, guildManagement, clock,
            state =>
            {
                foreach (var member in state.Members)
                    online.Find(member.Account)?.TryDeliverGuildCargo(member.Id, new(state.GuildId));
            });
        var guildContributionService = new Game.Guild.GuildContributionService(repository,
            itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, guildManagement, clock);
        var guildContribution = new GuildContributionProjection(guildContributionService, inventoryProjection, log, guildHongbao);
        var guildHallWait = new Game.Guild.GuildHallWaitService(repository,
            new GameWorld.Guilds.GuildHallWaitCatalog(pvf), online, guildContributionService, clock,
            error => log.Write("guild_hall_contribution_failed", new { Error = error.Message }), guildRanking,
            (session, characterId, at) => BattlePassMissionProjection.Post(session, characterId, online, at));
        projection.GuildHallWait = guildHallWait;
        var guildNpcCatalog = new GameWorld.Guilds.GuildNpcCatalog(pvf);
        var guildNpcBenefits = new GameWorld.Guilds.GuildNpcBenefitCatalog(pvf);
        var guildNpcBenefitService = new Game.Guild.GuildNpcBenefitService(repository, guildNpcCatalog,
            guildNpcBenefits, itemResources.EpicPieces, guildManagement, clock, itemResources.Items, mailboxProjection.Arrived);
        var guildNpcService = new Game.Guild.GuildNpcService(repository, guildNpcCatalog,
            guildParameters, guildManagement, error => log.Write("guild_npc_completion_failed", new { Error = error.Message }), clock,
            crafts: new GameWorld.Guilds.GuildNpcCraftCatalog(pvf), benefits: guildNpcBenefits,
            completeItems: guildNpcBenefitService.CompleteItemCrafts);
        var guildEconomyProjection = new GuildEconomyProjection(guildEconomyService,
            error => log.Write("guild_benefit_expiry_failed", new { Error = error.Message }), guildNpcService);
        var guildEconomyHandler = new GuildEconomyHandler(guildEconomyService, guildEconomyProjection, inventoryProjection, log);
        var guildNpcProjection = new GuildNpcProjection(guildNpcService, guildNpcBenefitService);
        var guildExperienceHandler = new GuildExperienceHandler(new Game.Guild.GuildExperienceService(repository,
            itemResources.Items, guildParameters, guildManagement, clock), inventoryProjection, log);
        var guildDungeonScrollHandler = new GuildDungeonScrollHandler(new Game.Guild.GuildDungeonScrollService(repository,
            itemResources.Items, guildDungeons, guildManagement, clock), inventoryProjection, log);
        var guildTeleportService = new Game.Guild.GuildTeleportService(repository, parties, towns, guildManagement, clock,
            error => log.Write("guild_teleport_failed", new { Error = error.Message }),
            guildParameters.TeleportCost, itemResources.EpicPieces);
        var guildTeleportHandler = new GuildTeleportHandler(guildTeleportService, projection, log, inventoryProjection);
        projection.GuildPanels = guildPanels;
        projection.GuildDungeons = guildDungeonProjection;
        projection.GuildEconomy = guildEconomyProjection;
        projection.GuildNpcs = guildNpcProjection;
        guildManagementProjection.GuildHallWait = guildHallWait;
        guildManagementProjection.AccountRefresh = context =>
        {
            if (context.Session.CaptureGuildManagement(requireTown: false) is not { } actor) return;
            var account = guildApplications.Account(actor);
            context.Sender.Post(1, (ushort)CmdPacketType.REQUEST_ACCOUNT_GUILD_LIST,
                Network.Builders.GuildApplicationPackets.AccountIndex(account), "guild_account_index", actor.IsCurrent);
            context.Sender.Post(1, (ushort)CmdPacketType.REQ_GUILD_INFO_OF_MY_CHARS,
                Network.Builders.GuildApplicationPackets.AccountApplications(account), "guild_account_applications", actor.IsCurrent);
        };
        var cashShop = new InventoryCashShopService(itemResources.Items, itemResources.CashShop, itemResources.GoldLimits, itemResources.EpicPieces, itemResources.Cargo,
            debugSettings, itemResources.Contracts, itemResources.AvatarPackages, devil, itemResources.GuildHongbao, serverItemRules, events, clock,
            marriageCatalog.CeraShopRestrictItems.ToImmutableHashSet(), privileges: itemResources.PrivilegeServices,
            deluxeOffer: BattlePassDeluxePurchase.Resolve(itemResources.CashShop), packages: itemResources.Boosters);
        var levelProjection = new CharacterLevelProjection(stats, questProjection, learning, adventureProjection);
        var levelUpProjection = new LevelUpTicketProjection(inventoryProjection,levelProjection);
        var questEffects=new Game.Quests.QuestSkipEffects(itemResources.Items,learning,itemResources.GoldLimits,itemResources.EpicPieces,titleService);
        var commands = new GameCommandRegistry(itemResources.Items);
        var tagEvildomProjection = new TagEvildomProjection(repository, stats, log, clock, learning, projection, itemResources.Items);
        var imperialArenaProjection = new ImperialArenaProjection(repository, repository, repository, new ImperialArenaCatalog(pvf, itemResources.Items),
            stats, log, learning, itemResources.Items, projection, clock);
        new ImperialArenaHandler(imperialArenaProjection, log).Register(commands);
        new TagEvildomHandler(tagEvildomProjection, projection, log).Register(commands);
        var tagEvildomRun = new TagEvildomRunProjection(new TagEvildomRewardCatalog(pvf, itemResources.Boosters),
            itemResources.Items, repository, tagEvildomProjection, log);
        string raidSettingsPath = Path.Combine(options.DataDirectory, "raid-start.json");
        var raidSettings = File.Exists(raidSettingsPath)
            ? System.Text.Json.JsonSerializer.Deserialize<Game.Raids.RaidStartSettings>(File.ReadAllText(raidSettingsPath),
                new System.Text.Json.JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                ?? throw new InvalidDataException("攻坚开战配置不能为空")
            : new Game.Raids.RaidStartSettings();
        var nativeRaidDefinitions = GameWorld.Raids.RaidCatalog.Load(pvf);
        var raidDefinitions = raidSettings.Apply(nativeRaidDefinitions);
        var raidStartConfiguration = new RaidStartConfiguration(options.DataDirectory, nativeRaidDefinitions, raidSettings);
        bool productionLukePolicy = lukeStartPolicy is null;
        if (lukeStartPolicy is null && raidDefinitions.Find(1) is { } productionLuke)
            lukeStartPolicy = Game.Raids.LukeProductionPolicy.Create(
                GameWorld.Raids.RaidResourceLoader.Load(pvf, productionLuke, dungeonCatalog, itemResources.Items),
                itemResources.Items, itemResources.Boosters);
        // 正式Luke Run策略装配静态对象证据；与普通副本共用房间目录。
        var lukeObjectRooms = lukeStartPolicy?.Run is null ? null : DungeonRoomCatalog.Load(pvf, towns.Geometry);
        var raidCatalog = raidDefinitions.PrepareResources(pvf, dungeonCatalog, itemResources.Items,
            lukeObjectRooms,
            antonMapPath: GameWorld.Raids.AntonRaidMapPaths.Bind(dungeonCatalog.MapPath),
            antonMapPoolPaths: GameWorld.Raids.AntonRaidMapPaths.Paths,
            lukeResourceChoices: lukeStartPolicy?.Run is { } objectPolicy ? objectPolicy.ObjectChoices : null);
        if (raidCatalog.Find(1)?.Resources?.LukeObjects is { Issues.IsEmpty: false } objectEvidence)
        {
            var blocking = objectEvidence.BlockingRouteIssues;
            log.Write(blocking.IsEmpty ? "resource_note" : "resource_warning", new
            {
                Source = "Luke static object evidence",
                Reasons = objectEvidence.Issues.Distinct().ToArray(),
                objectEvidence.RoomFailures,
                KnownUnconsumedReferences = objectEvidence.RouteWarnings.Length,
                BlockingRouteIssues = blocking
            });
        }
        if (raidCatalog.Find(1)?.Resources?.LukeCardSet is { Issues.IsEmpty: false } cardSetEvidence)
            log.Write("resource_warning", new { Source = "Luke cardset metadata", Reasons = cardSetEvidence.Issues.ToArray() });
        // 初始策略早于房间资源装配；牌组必须绑定准备后的共享目录，不能沿用初始空引用。
        if (productionLukePolicy && lukeStartPolicy is not null)
            lukeStartPolicy = lukeStartPolicy with { Cards = raidCatalog.Find(1)?.Resources?.LukeCardSet };
        if (lukeStartPolicy?.Run?.FixedRouteOptions is { } diagnosticOptions && raidCatalog.Find(1)?.Resources?.EntryCatalog is { } diagnosticCatalog)
            log.Write("startup", new { Stage = "Luke fixed route resource inspection", State = "diagnostic-only",
                Mazes = Game.Raids.LukeFixedCardRoute.InspectResources(diagnosticOptions, diagnosticCatalog, raidCatalog.Find(1)!.Resources!.LukeObjects) });
        lukeStartPolicy = Game.Raids.LukeFixedCardRoute.Resolve(lukeStartPolicy, raidCatalog.Find(1));
        lukeStartPolicy = Game.Raids.LukeSanctumRoute.Resolve(lukeStartPolicy, raidCatalog.Find(1));
        var lukeChannelCards = lukeStartPolicy?.Run?.CardRoute is { } dailyRoute && lukeStartPolicy.Cards is { Ready: true } dailyCards
            ? new Game.Raids.LukeChannelCards(dailyRoute, dailyCards, clock) : null;
        projection.LukeChannelCards = lukeChannelCards;
        if (lukeStartPolicy?.Run?.CardRoute is { } cardRoute)
            log.Write("startup", new { Stage = "Luke resource triplet route", State = "complete", cardRoute.GroupCount,
                Selection = "daily-resource-order-utc8-0600-global-frozen-per-battle", Progress = "accepted-shared-run-clear" });
        if (lukeStartPolicy?.Run?.FixedRoute is { } fixedRoute)
            log.Write("startup", new { Stage = "Luke explicit fixed compatibility route", State = "complete",
                fixedRoute.Options.Version, fixedRoute.Options.ResourceFingerprint, fixedRoute.Options.Group,
                fixedRoute.Options.ColumnDungeons, fixedRoute.Options.StepOffsets, fixedRoute.Options.InitialHp,
                Failure = fixedRoute.Options.Failure.ToString(), Reset = fixedRoute.Options.Reset.ToString(), fixedRoute.Choices });
        log.Write("startup", new { Stage = "Raid start settings", State = "complete", StartMinimum = Game.Raids.RaidStartSettings.Minimum,
            raidSettings.AntonFormalEntryEnabled, raidSettings.AntonPhaseProgressEnabled, raidSettings.AntonRejoinEnabled,
            Reason = raidSettings.AntonFormalEntryEnabled ? "anton-entry-enabled-resource-gates-required" : "anton-entry-waiting-client-resources",
            PhaseProgress = raidSettings.AntonPhaseProgressEnabled ? "anton-phase-progress-enabled-local-seconds" : "anton-phase-progress-disabled",
            Rejoin = raidSettings.AntonRejoinEnabled ? "rejoin-recovery-sequence-unknown" : "anton-rejoin-disabled",
            AntonStartMinimum = raidCatalog.Find(0)?.StartMinimum, LukeStartMinimum = raidCatalog.Find(1)?.StartMinimum });
        lukeStartPolicy = Game.Raids.LukeResourceCompletion.Resolve(lukeStartPolicy, raidCatalog.Find(1), itemResources.Items);
        projection.RaidClearLukeCycle = lukeStartPolicy?.Completion?.Cycle;
        adventureWeeklyProjection.LukeCycle = lukeStartPolicy?.Completion?.Cycle;
        if (lukeStartPolicy?.ResourceCompletion is not null && lukeStartPolicy.Completion is { } resourceCompletion)
            log.Write("startup", new { Stage = "Luke resource completion policy", State = "complete", resourceCompletion.Source,
                resourceCompletion.WeeklyClearLimit, resourceCompletion.Cycle,
                Phases = resourceCompletion.Phases.Select((phase, index) => new { Phase = index, phase.MinimumCommittedRuns,
                    phase.WeeklyEligibilityLimit, phase.Rewards.Offers, phase.Rewards.Result }).ToArray() });
        var raidRegistry = new Game.Raids.RaidRegistry(clock);
        var antonRejoin = new Game.Raids.AntonRaidRejoin(raidSettings.AntonRejoinEnabled,
            lukeCandidatesEnabled: lukeStartPolicy is not null || raidCatalog.Find(2)?.Resources?.Fiendwar is not null ||
                raidCatalog.Find(3)?.Resources?.PreyTeam is { PreyTeamStartReady: true }, clock: clock);
        raidRegistry.BindRejoin(antonRejoin);
        var antonRun = raidCatalog.Find(0)?.Resources?.EntryCatalog is { } antonCatalog
            ? new Game.Raids.AntonRaidDungeonService(raidRegistry, parties, antonCatalog, raidSettings.AntonFormalEntryEnabled) : null;
        if (!raidSettings.AntonFormalEntryEnabled)
            log.Write("resource_warning", new { Source = "Anton formal entry", Reason = "anton-entry-waiting-client-resources" });
        var lukeAutomaticRewards = new Game.Raids.LukeAutomaticRewards(repository, owners, online, repository.LoadCharacterById,
            itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, clock ?? TimeProvider.System);
        var preyReady = raidCatalog.Find(3)?.Resources is { ResourcesReady: true, EntryCatalog.Ready: true };
        var preyTeamReady = raidCatalog.Find(3)?.Resources?.PreyTeam is { PreyTeamStartReady: true };
        var preyRun = preyReady || preyTeamReady ? new Game.Raids.AntonRaidDungeonService(raidRegistry, parties,
            raidCatalog.Find(3)!.Resources!.EntryCatalog!, true, Game.Raids.RaidKind.Prey,
            preyTeamReady ? raidCatalog.Find(3)!.Resources!.PreyTeam!.EntryCatalog : null) : null;
        var preyRewards = preyReady ? new Game.Raids.PreyGuideRewards(raidCatalog.Find(3)!.Resources!.Script, itemResources.Items, itemResources.Boosters) : null;
        if (preyRewards is not null) _ = preyRewards.Create(false);
        var preyTeamRewards = preyTeamReady ? new Game.Raids.PreyGuideRewards(raidCatalog.Find(3)!.Resources!.PreyTeam!.Script, itemResources.Items, itemResources.Boosters) : null;
        if (preyTeamRewards is not null) _ = preyTeamRewards.CreateTeam(false, false);
        log.Write("startup", new { Stage = "Prey raid modes", Guide = preyReady, Team = preyTeamReady,
            TeamIssues = raidCatalog.Find(3)?.Resources?.PreyTeam?.Issues.Select(issue => new { issue.Code, issue.Path, issue.TokenIndex, issue.Detail }).ToArray() });
        bool fiendwarReady = raidCatalog.Find(2)?.Resources is { ResourcesReady: true, EntryCatalog.Ready: true, Fiendwar: not null };
        var fiendwarRooms = lukeObjectRooms ?? (fiendwarReady ? DungeonRoomCatalog.Load(pvf, towns.Geometry) : null);
        var fiendwarFacilities = fiendwarReady ? StartupStage.Run(log, "Fiendwar facility catalog", () =>
            new GameWorld.Raids.FiendwarFacilityCatalog(raidCatalog.Find(2)!.Resources!.Fiendwar!,
                raidCatalog.Find(2)!.Resources!.EntryCatalog!, fiendwarRooms!)) : null;
        var fiendwarRun = fiendwarReady ? new Game.Raids.FiendwarDungeonService(raidRegistry, parties, raidCatalog.Find(2)!.Resources!.EntryCatalog!, raidCatalog.Find(2)!.Resources!.FiendwarGuide?.EntryCatalog) : null;
        var fiendwarRewards = fiendwarReady ? new Game.Raids.FiendwarRewards(raidCatalog.Find(2)!.Resources!.Fiendwar!, itemResources.Items, itemResources.Boosters, raidCatalog.Find(2)!.Resources!.FiendwarGuide?.Fiendwar) : null;
        if (fiendwarRewards is not null) _ = fiendwarRewards.Create(false);
        var lukeTimers = !preyReady && !preyTeamReady && !fiendwarReady && !raidSettings.AntonPhaseProgressEnabled && lukeStartPolicy?.Timers is null && lukeStartPolicy?.PhaseTimeout is null ? null : new Game.Raids.LukeRaidClocks(clock ?? TimeProvider.System,
            repository, (stage, error) => log.Write("raid_timer_failed", new
            {
                Stage = stage, Reason = error.GetType().Name, error.Message, error.StackTrace,
                PublicationFailures = (error as Game.Raids.LukeRewardPublicationException ??
                    error.Data["LukeRewardPublicationFailures"] as AggregateException)?.InnerExceptions
                    .Select(failure => new { Reason = failure.GetType().Name, failure.Message, failure.StackTrace }).ToArray()
            }),
            rewardAbandoned: view => log.Write("anton_phase_progress", new { view.Instance, view.Phase, view.Revision,
                State = view.State.ToString(), Reason = "reward-wait-expired-offline-unclaimed-abandoned" }),
            settleLukeRewards: lukeAutomaticRewards.SettleAsync,
            rewardDue: battle =>
            {
                var view = battle.View;
                foreach (var actor in battle.AntonAutoRewardActors())
                {
                    if (!actor.IsCurrent || battle.AntonEligibility(actor.Character, view.Phase) is not { Eligible: true }) continue;
                    if (actor.Session.AntonAutoRewardRequested?.Invoke(battle, view.Phase) != true) return false;
                }
                return true;
            });
        var antonRewards = raidSettings.AntonPhaseProgressEnabled && raidCatalog.Find(0)?.Resources?.Script is { } antonScript
            ? new Game.Raids.AntonResourceRewards(antonScript, itemResources.Items, itemResources.Boosters) : null;
        // 启动时解析全部奖励模板，避免开战持owner锁时首次读取PVF。
        if (antonRewards is not null) _ = antonRewards.Create(false);
        var raidClearAnnouncements = new RaidClearAnnouncementProjection(online, log);
        var lukeStart = lukeStartPolicy is null ? null : new Game.Raids.LukeRaidStart(raidRegistry, parties, repository, towns, itemResources.EpicPieces, lukeStartPolicy, clock, itemResources.Items, lukeTimers, lukeChannelCards, dropControl.Settings, raidClearAnnouncements.Publish);
        if (lukeStart?.UnavailableReason(raidCatalog.Find(1)) is { } unavailable)
        {
            log.Write("resource_warning", new { Source = "Luke raid start policy", Reason = unavailable });
            lukeStart = null;
        }
        // 原实例五分钟候选与835/668共用，不恢复进程重启前的活跃Battle。
        var lukeRejoin = lukeStart is null && raidCatalog.Find(2)?.Resources?.Fiendwar is null && !preyTeamReady ? null :
            new Game.Raids.LukeRaidRejoin(raidRegistry, parties, antonRejoin);
        var lukeRun = lukeStart is not null && lukeStartPolicy?.Run is { } runPolicy &&
            raidCatalog.Find(1)?.Resources?.EntryCatalog is { } runCatalog
            ? new Game.Raids.LukeRaidDungeonService(raidRegistry, parties, runCatalog, runPolicy, raidCatalog.Find(1)?.Resources?.LukeObjects) : null;
        if (lukeRun?.UnavailableReason is { } runUnavailable)
        {
            log.Write("resource_warning", new { Source = "Luke raid run policy", Reason = runUnavailable });
            lukeRun = null;
        }
        var pvpRecords = new Game.Pvp.PvpRecordQuery(repository, repository);
        var raidStart = new Game.Raids.AntonRaidStart(raidRegistry, parties, repository, towns, itemResources.EpicPieces, clock, raidSettings.AntonPhaseProgressEnabled, antonRewards,
            raidSettings.AntonPhaseProgressEnabled || preyReady || preyTeamReady || fiendwarReady ? lukeTimers : null,
            preyRewards, fiendwarRewards, fiendwarMazeRandom, preyTeamRewards, dropControl.Settings, incounts, fiendwarFacilities, raidClearAnnouncements.Publish)
#if DEBUG
            { DebugIgnorePreyEntryLimits = true, DebugIgnorePreyRewardLimits = true }
#endif
            ;
#if DEBUG
        log.Write("raid_start_debug_policy", new { RaidType = 3, IgnoreEntryLimits = true, IgnoreRewardLimits = true });
#endif
        var raidHandler = new RaidHandler(log, raidCatalog, raidRegistry, online,
            raidStart, lukeStart, antonRejoin, parties, lukeRejoin, projection, pvpRecords);
        if (raidSettings.AntonRejoinEnabled)
            log.Write("resource_warning", new { Source = "Anton raid rejoin", Reason = "rejoin-recovery-sequence-unknown" });
        new StaminaHandler(new(itemResources.DevilContracts), inventoryProjection, log, clock).Register(commands);
        new DevilContractHandler(log, clock).Register(commands);
        new PrivilegeServiceHandler(new Game.PrivilegeServices.PrivilegeServiceRewards(itemResources.PrivilegeServices,
            itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, clock), inventoryProjection, log).Register(commands);
        var auctionProbe = Development.Auction.AuctionProbe.Parse(options.DevelopmentAuctionProbe);
        // 拍卖行挂牌：SQL 在 Persistence/AuctionListingRepository，读用例与种子在 Game/Auction；
        // 条目字节快照的编码入口来自物品模块的 Builder。
        // 分类 id 的翻译需要共享物品目录（装备部位要靠模板查一次缓存一次），因此解析器在装配处显式创建。
        // 上架规划（CMD 183）还需要物品目录、史诗碎片判定与条目编码入口：可上架判定复用背包模块的字段口径，
        // 不新建第二套；目录与编码入口都在这里显式注入，Game 层因此不引用 Network。
        // ★ 取消上架（CMD 184）要把挂牌保存的条目快照**读回**物品核心再还回背包，因此编解码两个方向一起注入：
        //   同一个文件里的 ItemEntrySnapshot / ItemCoreFromEntry 严格互逆，Game 层仍不引用 Network。
        // ★ 存储合同由角色仓储实现（`repository`）：上架/取消都要与背包写入共用同一个写事务，
        //   因此拍卖行不再持有第二个仓储实例 —— 与邮件（MailboxService(repository, …)）同一形态。
        var auctionCategories = new Game.Auction.AuctionCategoryResolver(itemResources.Items);
        var auctions = new Game.Auction.AuctionService(repository, auctionCategories,
            itemResources.Items, itemResources.EpicPieces, Network.Builders.AuctionPackets.ItemEntrySnapshot,
            Network.Builders.AuctionPackets.ItemCoreFromEntry, itemResources.GoldLimits);
        if (options.AuctionSeedCount > 0)
        {
            // 建库与迁移由上面的 CharacterRepository 构造完成，种子在开始监听之前写入。
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var seedItems = Game.Auction.AuctionService.ResolveSeedItems(itemResources.Items,
                Network.Builders.AuctionPackets.ItemEntrySnapshot, out var unresolved);
            var seed = auctions.Seed(options.AuctionSeedCount, now, seedItems);
            log.Write("auction_seed", new
            {
                Requested = options.AuctionSeedCount,
                seed.Created,
                ItemIds = seed.ItemIds.ToArray(),
                UnresolvedItemIds = unresolved.ToArray()
            });
        }
        DungeonRoomCatalog? questRooms = null;
        DungeonCatalog? selectionDungeons = null;
        var progress = new Game.Characters.CharacterProgressReset(characters, learning, growth);
        var developmentCatalog = new DevelopmentCatalog(pvf, itemResources, quests) { Learning = learning, Stats = stats, Growth = growth, NpcFavor = npcFavor };
        IGameCommandModule dungeon;
        Strongway2019Catalog? strongwayCatalog = null;
        Strongway2019MatchingService? strongwayMatching = null;
        Strongway2019Projection? strongwayProjection = null;
        var strongwayEvent = new Game.Strongway2019.Strongway2019EventService(repository, itemResources.Items, debugSettings, clock);
        Strongway2019Handler? strongwayHandler = null;
        Func<Game.Characters.Character, int>? strongwayAntiEvil = null;
        Game.Dungeons.PartyDungeonService? partyDungeons = null;
        EvildomWarCatalog? warCatalog = null;
        Game.Dungeons.EvildomWarRewardPolicy? warPolicy = null;
        DungeonSettlementHandler? settlement = null;
        IGameCommandModule? questReplay = null;
        Func<GameSession, IGameConnectionActivity>? createActivity = null;
        DungeonPassiveDropPolicy? passiveDrops = null;
        SpringTreasureDropPolicy? springTreasure = null;
        EpicPieceShopService? epicPieceShop = null;
        SecretShopService? secretShop = (secretShopRules ?? itemResources.SecretShop) is { } secretRules ?
            new(secretRules, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces) : null;
        AssaultModeCatalog? assaultMode = null;
        OperationHopeCatalog? operationHope = null;
        RiftNamedEpicDropPolicy? riftNamedEpics = null;
        // 结算翻牌后的希望自动交付与手工 CMD34 共用同一任务完成发布器。
        var questCompletion = new QuestCompletionHandler(quests, questParameters, itemResources.Items,
            itemResources.GoldLimits, itemResources.EpicPieces, growth, log, levelProjection, questProjection, creatureProjection, expertJobs);
        if (options.DevelopmentDungeonEntryProbe == DungeonEntryProbeMode.Disabled)
        {
            selectionDungeons = dungeonCatalog;
            assaultMode = StartupStage.Run(log, "Assault mode catalog", () => AssaultModeCatalog.Load(pvf, dungeonCatalog));
            var rooms = StartupStage.Run(log, "Dungeon room catalog", () => fiendwarRooms ?? DungeonRoomCatalog.Load(pvf, towns.Geometry));
            operationHope = StartupStage.Run(log, "Operation Hope catalog", () => OperationHopeCatalog.Load(pvf,dungeonCatalog,quests,rooms));
            tutorialScenes ??= new TutorialScenes(pvf, tutorials, dungeonCatalog);
            questRooms = rooms;
            projection.BeastRooms = rooms;
            var drops = StartupStage.Run(log, "Dungeon monster drops", () => DungeonMonsterDropCatalog.Load(pvf));
            var dropRules = StartupStage.Run(log, "Dungeon drop rules", () => DungeonDropRuleCatalog.Load(pvf));
            var dropCandidates = StartupStage.Run(log, "Dungeon item candidates", () => itemResources.DungeonDropItems);
            var specialDrops = StartupStage.Run(log, "Dungeon special drops", () => itemResources.DungeonSpecialDrops);
            var amplificationDrops = new EquipmentAmplificationDropPolicy(itemResources.Amplifications.Rules);
            string? configuredMaterials = Environment.GetEnvironmentVariable("DFO_HARLEM_MATERIAL_RULES");
            var materialRules = HarlemMaterialDropRules.Parse(configuredMaterials ?? "{}");
            var harlemDungeons = towns.DungeonMaps.Values.Where(map => map.HellDungeon && map.HellQuests.Contains(6080))
                .SelectMany(map => map.Options).Select(option => checked((uint)option.DungeonId)).ToArray();
            var hellEpicTable = StartupStage.Run(log, "Hell epic catalog", () => DungeonHellEpicCatalog.Load(pvf));
            string? configuredEpics = Environment.GetEnvironmentVariable("DFO_HARLEM_HELL_EPIC_RULES");
            var epicRules = HarlemHellEpicRules.Parse(configuredEpics ?? "{}");
            var cosmoRewards = StartupStage.Run(log, "Cosmo reward catalog", () => DungeonCosmoRewardCatalog.Load(pvf, dungeonCatalog, rooms));
            var harlemEpics = StartupStage.Run(log, "Harlem epic pools", () => new HarlemHellEpicDropPolicy(harlemDungeons,
                hellEpicTable.Pool(HarlemHellEpicDropPolicy.Area, HarlemHellEpicDropPolicy.NormalList, itemResources.Items.Get),
                hellEpicTable.Pool(HarlemHellEpicDropPolicy.Area, HarlemHellEpicDropPolicy.WeaponList, itemResources.Items.Get),
                hellEpicTable.Pool(HarlemHellEpicDropPolicy.Area, HarlemHellEpicDropPolicy.TayberrsList, itemResources.Items.Get),
                hellEpicTable.Pool(HarlemHellEpicDropPolicy.Area, HarlemHellEpicDropPolicy.CosmoList, itemResources.Items.Get),
                epicRules, cosmoRewards,
                hellEpicTable.Pool(HarlemHellEpicDropPolicy.Area, HarlemHellEpicDropPolicy.SuperList, itemResources.Items.Get)));
            var materialDrops = new HarlemMaterialDropPolicy(materialRules, harlemDungeons, itemResources.Items.Get, harlemEpics);
            string? configuredBonuses = Environment.GetEnvironmentVariable("DFO_HARLEM_ABYSS_BONUS_RULES");
            var bonusRules = HarlemAbyssBonusRules.Parse(configuredBonuses ?? "{}");
            var abyssBonuses = new HarlemAbyssBonusDropPolicy(bonusRules, harlemEpics, itemResources.Items.Get);
            var legacyBonusRules = HarlemAbyssBonusRules.Parse(Environment.GetEnvironmentVariable("DFO_LEGACY_HELL_BONUS_RULES") ?? "{}");
            var legacyHell = new LegacyHellDropPolicy(towns, itemResources.Items.Get, legacyBonusRules, dungeonCatalog.InfernoDungeons);
            string? configuredRiftMaterials = Environment.GetEnvironmentVariable("DFO_PANDEMONIUM_RIFT_MATERIAL_RULES");
            var riftMaterials = PandemoniumRiftMaterialRules.Parse(configuredRiftMaterials ?? "{}");
            var dawnEpicPool = hellEpicTable.Pool(HarlemHellEpicDropPolicy.Area, HarlemHellEpicDropPolicy.CosmoList, itemResources.Items.Get);
            var riftEpics = new DungeonRiftEpicDropPolicy(dropCandidates, dawnEpicPool,
                itemResources.EpicPieceDrops.Pool(85, 90), itemResources.Items.Get(DungeonRiftEpicDropPolicy.RefinedTerraniumId),
                riftMaterials);
            riftNamedEpics = new RiftNamedEpicDropPolicy(dawnEpicPool);
            log.Write("startup", new { Stage = "Pandemonium material rewards", State = "complete",
                Rule = DungeonRiftEpicDropPolicy.MaterialRule, Rules = riftMaterials, Configured = configuredRiftMaterials is not null });
            log.Write("startup", new { Stage = "Harlem material rewards", State = "complete", Rule = HarlemMaterialDropPolicy.Rule,
                materialRules.Enabled, Configured = configuredMaterials is not null });
            var hopeRewards = new OperationHopeRewardPolicy(new OperationHopeRewardCatalog(pvf,itemResources.Items),itemResources.Items);
            string? configuredDimensionDrops = Environment.GetEnvironmentVariable("DFO_OTHERVERSE_DROP_RULES");
            var dimensionDropRules = DimensionDropRules.Parse(configuredDimensionDrops ?? "{}");
            var dimensionRewards = new DimensionRewardPolicy(incounts?.Dimension ?? throw new InvalidDataException("Missing dimension dungeon catalog"),
                new DimensionRewardCatalog(pvf, itemResources.Items), itemResources.Items, dimensionDropRules);
            log.Write("startup", new { Stage = "Otherverse rewards", State = "complete", Rule = dimensionRewards.ActiveRule,
                dimensionDropRules.Mode, Configured = configuredDimensionDrops is not null });
            log.Write("startup",new { Stage="Operation Hope rewards",State="complete",Rule=OperationHopeRewardPolicy.Rule });
            if (promotions is not null && itemResources.Items.TryGet(490705287, out _) &&
                promotions().Activities.Any(activity => activity.Configuration.Rules.Scope ==
                    Game.CashShopPromotions.CashShopPromotionPageService.Scope))
                springTreasure = StartupStage.Run(log, "Spring treasure personal drops", () =>
                    new SpringTreasureDropPolicy(itemResources.SpringTreasureAvatars, itemResources.Items.Get(490705287),
                        () => promotions().Activities.Any(activity => activity.Availability == PromotionAvailability.Active &&
                            activity.Configuration.Rules.Scope == new PromotionScope("spring-2020", "replica-1", "v1", "default", "package"))));
            string? configuredTayberrsDrops = Environment.GetEnvironmentVariable("DFO_TAYBERRS_DROP_RULES");
            var tayberrsDropRules = string.IsNullOrWhiteSpace(configuredTayberrsDrops)
                ? new TayberrsDropRules()
                : System.Text.Json.JsonSerializer.Deserialize<TayberrsDropRules>(configuredTayberrsDrops,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("DFO_TAYBERRS_DROP_RULES 不能为空对象");
            var tayberrsDrops = new TayberrsDropPolicy(tayberrsDropRules, itemResources.Items.Get);
            string? configuredLostLandCrystals = Environment.GetEnvironmentVariable("DFO_LOST_LAND_CRYSTAL_RULES");
            if (configuredLostLandCrystals is null)
            {
                string lostLandConfigPath = Path.Combine(options.DataDirectory, "lost-land-crystal-drops.json");
                if (File.Exists(lostLandConfigPath))
                    configuredLostLandCrystals = File.ReadAllText(lostLandConfigPath);
            }
            var lostLandCrystalRules = Game.Dungeons.LostLandCrystalDropRules.Parse(configuredLostLandCrystals ?? "{}");
            var lostLandCrystals = new Game.Dungeons.LostLandCrystalDropPolicy(lostLandCrystalRules, itemResources.Items.Get);
            var resourceDrops = new DungeonResourceDropPolicy(dropRules, dropCandidates, drops.Get, itemResources.Items.Get,
                specialDrops, amplificationDrops, materialDrops, harlemEpics, abyssBonuses,
                new SleepyHollowMaterialDropPolicy(SleepyHollowRewardCatalog.Load(dungeonCatalog, rooms), itemResources.Items.Get),hopeRewards,dimensionRewards,dropControl.Settings,legacyHell,riftEpics,
                regional: new PandemoniumRegionalDropPolicy(dungeonCatalog.Get, itemResources.Items.Get, specialDrops),
                assaultMaterials: new AssaultMaterialDropPolicy(assaultMode, itemResources.Items.Get),
                epicRoadHiddenBoss: epicRoad2019Enabled
                    ? new EpicRoad2019HiddenBossDropPolicy(harlemEpics.Super
                        ?? throw new InvalidDataException("超星河隐藏领主缺少 area54/list5 超界史诗池")) : null,
                tayberrs: tayberrsDrops, carbonCrystal: new CarbonCrystalDropPolicy(itemResources.Items.Get),
                lostLandCrystals: lostLandCrystals);
            dropControl.Inspect = new DungeonDropInspection(dungeonCatalog, rooms, resourceDrops, dropControl.Settings).Query;
            passiveDrops = new(dungeonCatalog.Get, itemResources.Items.Get, DungeonDropRuleCatalog.LoadObjects(pvf), dropCandidates, amplificationDrops,
                dropControl.Settings);
            int epicPermille = 1000;
            string? fragmentRate = Environment.GetEnvironmentVariable("DFO_HELL_EPIC_FRAGMENT_PERMILLE");
            if (fragmentRate is not null && (!int.TryParse(fragmentRate, out epicPermille) || epicPermille is < 0 or > 1000))
                throw new InvalidDataException("DFO_HELL_EPIC_FRAGMENT_PERMILLE 必须为0至1000，0显式关闭碎片掉落");
            var epicPool = epicPermille > 0 ? itemResources.EpicPieceDrops : null;
            if (itemResources.EpicPieceShop is { } shopRules)
            {
                string? appearance = Environment.GetEnvironmentVariable("DFO_EPIC_PIECE_SHOP_APPEAR_PERCENT");
                if (appearance is not null)
                {
                    if (!int.TryParse(appearance, out int percent) || percent is < 0 or > 100)
                        throw new InvalidDataException("DFO_EPIC_PIECE_SHOP_APPEAR_PERCENT 必须为0至100");
                    shopRules = shopRules with { AppearancePercent = percent };
                }
                epicPieceShop = new(shopRules, itemResources.EpicPieceDrops, itemResources.EpicPieces, harlemDungeons);
                log.Write("startup", new { Stage = "Epic piece shop", State = "complete", shopRules.NpcId,
                    shopRules.AppearancePercent, Override = appearance is not null });
            }
            var hellRewards = DungeonHellDropRules.TryLoad(pvf) is { } hellDropRules ? new DungeonHellRewardPolicy(hellDropRules, dropCandidates, epicPool, epicPermille, itemResources.EpicPieceBonusDrops.MaximumBonus) : null;
            Func<DungeonPlannedMonster, DungeonDropGenerationPlan> PrepareDrops(DungeonEntryPlan entry) => resourceDrops.PrepareEntry(entry, hellRewards);
            if (!itemResources.EpicPieceBonusDrops.Available || !itemResources.EpicPieceBonusDrops.MissingItems.IsEmpty)
                log.Write("resource_warning", new { Stage = "Epic piece bonus sources", Source = EpicPieceBonusDropCatalog.Path,
                    itemResources.EpicPieceBonusDrops.Available, itemResources.EpicPieceBonusDrops.MissingItems });
            log.Write("startup", new { Stage = "Epic piece bonus sources", State = "complete", Source = EpicPieceBonusDropCatalog.Path,
                Equipment = itemResources.EpicPieceBonusDrops.Equipment.Count, Stackable = itemResources.EpicPieceBonusDrops.Stackable.Count,
                itemResources.EpicPieceBonusDrops.MaximumBonus });
            log.Write("dungeon_drop_policy", new { Rule = DungeonResourceDropPolicy.Rule,
                EpicRoadHiddenBossRule = epicRoad2019Enabled ? EpicRoad2019HiddenBossDropPolicy.HiddenRule : null,
                EquipmentWeights = "current_pvf_creation_rate", Retained = DungeonResourceDropPolicy.RetainedFields,
                RegionalMaterialRule = PandemoniumRegionalDropPolicy.Rule, RegionalCardSource = DungeonSpecialDropCatalog.CardPath,
                SleepyHollowMaterialRule = SleepyHollowMaterialDropPolicy.Rule,
                CarbonCrystalRule = CarbonCrystalDropPolicy.Rule,
                CarbonCrystalPermille = CarbonCrystalDropPolicy.DefaultPermille,
                CarbonCrystalCount = CarbonCrystalDropPolicy.DefaultCount,
                LostLandCrystalRule = Game.Dungeons.LostLandCrystalDropPolicy.Rule,
                LostLandCrystalRules = lostLandCrystalRules,
                LostLandCrystalConfigured = configuredLostLandCrystals is not null,
                FifthProbabilityRows = dropRules.ProbabilityRows.Count(row => row.Values[4] != 0),
                HellEpicRule = HarlemHellEpicDropPolicy.Rule, HellEpicSource = DungeonHellEpicCatalog.Path,
                HellEpicArea = HarlemHellEpicDropPolicy.Area, NormalEpicList = HarlemHellEpicDropPolicy.NormalList,
                LegendEpicList = HarlemHellEpicDropPolicy.NormalList, LegendRareRule = HarlemHellEpicDropPolicy.RareRule,
                EpicBranches = epicRules, EpicBranchesConfigured = configuredEpics is not null,
                AbyssBonusRule = HarlemAbyssBonusDropPolicy.Rule, AbyssBonusRules = bonusRules, AbyssBonusConfigured = configuredBonuses is not null,
                LegacyHellRule = LegacyHellDropPolicy.Rule, LegacyHellBonusRules = legacyBonusRules,
                WeaponCandidates = harlemEpics.Weapons!.Entries.Length, TayberrsCandidates = harlemEpics.Tayberrs!.Entries.Length,
                SuperCandidates = harlemEpics.Super!.Entries.Length, CosmoCandidates = harlemEpics.Cosmo!.Entries.Length, CosmoRewardRolls = cosmoRewards.RewardRolls,
                NormalEpicCandidates = harlemEpics.Normal.Entries.Length, LegendEpicCandidates = harlemEpics.Normal.Entries.Length,
                specialDrops.Compatibility });
            var crackRewards = new CrackDimensionRewardServices(
                CrackDimensionCatalog.Load(pvf, itemResources.Items.Contains),
                itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
            var altarRewards = new DungeonAltarRewardPolicy(DungeonAltarRewardCatalog.Load(pvf), DungeonAltarClearItemCatalog.Load(pvf),
                itemResources.DungeonAltarItems, DungeonKillExperienceCatalog.Load(pvf),
                itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
            var despairRewards = new DungeonDespairRewardPolicy(DungeonAltarClearItemCatalog.Load(pvf),
                itemResources.DungeonAltarItems, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces);
            partyDungeons = new(parties, repository, repository, hiddenDraw: evildomHiddenDraw, guideStore: repository);
            strongwayCatalog = new(pvf);
            strongwayAntiEvil = new Game.Characters.CharacterAntiEvil(itemResources.Items, new(pvf),
                itemResources.RecoveryConsumables, clock, itemResources.Contracts, sets: new(pvf)).Compute;
            strongwayMatching = new(parties, strongwayCatalog, clock, serverEvents: events, completionRecovery: true);
            var strongwayProfiles = new Strongway2019ProfileProjection(repository, strongwayCatalog.DungeonStartDelay, repository, strongwayEvent);
            projection.Strongway2019Profile = strongwayProfiles;
            var strongwayRewards = new Strongway2019RewardProjection(itemResources.Items, repository, log, strongwayProfiles, online);
            strongwayProjection = new(strongwayRewards, strongwayMatching, clock, strongwayCatalog);
            var strongwayRoutes = new Strongway2019RouteService(strongwayCatalog, dungeonCatalog, rooms);
            warCatalog = EvildomWarCatalog.Load(pvf,dungeonCatalog);
            warPolicy = new(warCatalog,itemResources.Items,itemResources.Boosters);
            dungeon = new DungeonHandler(log, dungeonCatalog, rooms,
                growth, DungeonKillExperienceCatalog.Load(pvf), projection, levelProjection,
                drops, itemResources.Items, itemResources.EpicPieces, itemResources.GoldLimits, questProjection, PrepareDrops,tutorials,tutorialScenes,crackRewards,altarRewards,
                despairRewards,titleService,titleProjection,inventoryProjection,partyDungeons,stats,parties,epicPieceShop,tagEvildomRun,
                evildomWar: warCatalog, lukeRaid: lukeRun, lukeLifecycle: repository, antonRaid: antonRun, preyRaid: preyRun,
                evildomRewards: warPolicy, evildomRewardStore: repository, imperialArena: imperialArenaProjection, fiendwarRaid: fiendwarRun, raidStart: raidStart,
                strongwayRoute: strongwayRoutes, strongwayMatching: strongwayMatching,
                strongwayProjection: strongwayProjection, strongwayRewards: strongwayRewards, altarProjectionBusy: SqliteBusyRetry.IsBusy,
                secretShop: secretShop, announcementOnline: online);
            strongwayProjection.Depart = (context, holds) => ((DungeonHandler)dungeon).DepartStrongway2019Async(context, holds);
            strongwayHandler = new(strongwayMatching, strongwayProjection,
                new Strongway2019MatchingEntryService(strongwayMatching, parties, repository, repository, clock),
                dungeonCatalog, rooms, drops, itemResources.Items, itemResources.EpicPieces, strongwayCatalog, clock,
                context => ((DungeonHandler)dungeon).DepartStrongway2019Async(context), PrepareDrops, online: online);
            var cardPrices = DungeonCardPriceCatalog.Load(pvf);
            var clearRewardLimits = ticketRewardLimits ?? ClearRewardLimitCatalog.Load(pvf);
            var tayberrsRewards = new Game.Dungeons.TayberrsCardRewardPolicy(cardPrices, itemResources.Boosters, itemResources.Items, clearRewardLimits);
            settlement = new DungeonSettlementHandler(log, dungeonCatalog, DungeonClearExperienceCatalog.Load(pvf), growth, projection,
                rooms, drops, itemResources.Items, levelProjection, itemResources.EpicPieces,
                new Game.Dungeons.DungeonCardRewardPolicy(dropRules, dropCandidates, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces,
                prices: cardPrices,hopeRewards:hopeRewards,dimensionRewards:dimensionRewards,tayberrsRewards:tayberrsRewards), inventoryProjection, itemResources.Rental, events, adventureCatalog, partyDungeons, guildEconomyService, guildContributionService, goldLimits: itemResources.GoldLimits,
                imperialArena: imperialArenaProjection, parties: parties, lukeRaid: lukeRun, antonRaid: antonRun, preyRaid: preyRun, hopeCompletion: questCompletion, cardProjectionBusy: SqliteBusyRetry.IsBusy, clock: clock, cardSelectionWindow: options.EffectiveCardSelectionWindow);
            questReplay = new QuestReplayHandler(questConnections,dungeonCatalog,rooms,log,drops,itemResources.Items,itemResources.EpicPieces,PrepareDrops,crackRewards);
        }
        else
        {
            var catalog = dungeonCatalog;
            var rooms = options.DevelopmentDungeonEntryProbe == DungeonEntryProbeMode.FinishLoadingMonsters
                ? DungeonRoomCatalog.Load(pvf, towns.Geometry) : null;
            dungeon = new DungeonProbeModule(log, catalog, options.DevelopmentDungeonEntryProbe, rooms, projection);
            createActivity = static session => new DungeonProbeState(session);
        }
        var selectionContents = incounts is null ? null : new SelectionContentsProjection(
            new Game.Characters.SelectionContentsRules(dungeonCatalog.Despair, dungeonCatalog.GriefTower, incounts,
                warCatalog, lukeStartPolicy?.Completion?.Cycle, adventureCatalog, dungeonCatalog.DazzlementTower));
        var skinService = new InventoryCreatureSkinService(itemResources.Items, clock);
        var levelUpItems = new LevelUpTicketHandler(
            new Game.Characters.LevelUpTicketService(itemResources.Items,growth,clock,characters,learning),
            quests,levelUpProjection,log);
        var classChange = new Game.Characters.ClassChangeService(itemResources.Items, characters, learning, quests);
        var battlePassSeason = options.BattlePassSeasonKey;
        var battlePassStart = options.BattlePassSeasonStart;
        if (battlePassSeason is null)
        {
            try
            {
                var defaults = Persistence.BattlePassDefaultConfiguration.Resolve(options.DataDirectory,
                    (clock ?? TimeProvider.System).GetUtcNow());
                battlePassSeason = defaults.SeasonKey; battlePassStart = defaults.Start;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Data.Common.DbException)
            {
                log.Write("battle_pass_default_unavailable", new { Error = error.Message });
            }
        }
        GameWorld.BattlePass.BattlePassCatalog? battlePassCatalog = null;
        BattlePassProjection? battlePassProjection = null;
        try
        {
            battlePassCatalog = battlePassSeason is null ? null : GameWorld.BattlePass.BattlePassCatalog.Load(pvf);
            battlePassProjection = battlePassSeason is null || battlePassCatalog is null ? null : new BattlePassProjection(battlePassSeason, battlePassCatalog, clock);
            if (battlePassStart is { } start)
            {
                if (battlePassSeason is null || battlePassCatalog is null)
                    throw new InvalidDataException("任务周期需要显式battle-pass-season");
                var battlePassMissionPolicy = new Game.BattlePass.BattlePassMissionPolicy(battlePassSeason, start, battlePassCatalog,
                    events.IsBattlePassActive, true);
                repository.ConfigureBattlePassMissions(battlePassMissionPolicy, clock);
                events.ConfigureBattlePass(battlePassMissionPolicy.Start, battlePassMissionPolicy.End, true);
                projection.BattlePassMissions = battlePassMissionPolicy;
            }
            if (battlePassSeason is not null)
            {
                if (battlePassStart is null) events.ConfigureBattlePass(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, true, missionsPrepared: false);
                repository.ConfigureBattlePassEvents(events.IsBattlePassActive, true, clock);
            }
        }
        catch (Exception error) when (options.BattlePassSeasonKey is null &&
            error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Data.Common.DbException)
        {
            battlePassSeason = null; battlePassStart = null; battlePassCatalog = null; battlePassProjection = null;
            projection.BattlePassMissions = null;
            events.ResetBattlePass();
            repository.ResetBattlePass();
            log.Write("battle_pass_default_unavailable", new { Error = error.Message });
        }
        projection.BattlePass = battlePassProjection;
        var battlePassRewards = battlePassCatalog is null ? null : new Game.BattlePass.BattlePassRewardService(
            battlePassCatalog, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, clock,
            events.IsBattlePassActive);
        var cargoHandler = new CargoHandler(new InventoryCargoService(itemResources.Items, itemResources.Cargo, itemResources.GoldLimits, clock), inventoryProjection);
        IGameCommandModule[] modules =
        [
            new SessionHandler(projection, log),
            new NpcFavorHandler(new NpcFavorService(npcFavor, towns, clock), inventoryProjection, log),
            // 客户端保活：0x04FE/0x06BB 每 10 秒一次，服务端必须回同 opcode 帧（见 KeepaliveHandler）。
            new KeepaliveHandler(log),
            new PvpArenaHandler(arena, new PvpTrainingHandler(new GameWorld.Pvp.PvpArcadeCatalog(pvf),new GameWorld.Pvp.PvpPracticeComboCatalog(pvf),quests,log,itemResources.Items,itemResources.GoldLimits,itemResources.EpicPieces,learning,pvpMissionBook,pvpMissions), log, clock),
            new PvpTotalTeamHandler(totalTeams, log, inventoryProjection, totalTeamProjection),
            new PvpMatchingHandler(arena, log, clock, strongwayHandler),
            .. strongwayHandler is null ? [] : new IGameCommandModule[] { strongwayHandler },
            new PvpChannelHandler(gameChannels, log),
            new PvpRecordHandler(pvpRecords, online, log),
            new CharacterHandler(characters, projection, log, itemResources.GoldLimits, learning, tutorials, adventureProjection, expertJobs,
                adventureWeeklyProjection, avatarPresetProjection, avatarPresetService, online, socialProjection, privateCharacters,
                guildContribution, tagEvildomProjection, clock, arena, totalTeams, repository, partyDungeons, warCatalog, warPolicy, imperialArenaProjection, raidHandler, totalTeamProjection, pvpMissions, pvpMissionBook, itemResources.Items, selectionContents, strongwayProjection, battlePassProjection, inventoryProjection),
            new SocialHandler(repository, social, online, log),
            new PlayerInteractionHandler(parties, online, log, partyDungeons, raidHandler, projection, arena, tradeHandler),
            tradeHandler,
            new AdventureHandler(adventureProjection, adventureRepresentatives, expeditionProjection, clock, online),
            new AdventureExpeditionHandler(expeditionService, expeditionProjection, clock,
                battlePassChanged: context => BattlePassMissionProjection.RefreshAsync(context, (clock ?? TimeProvider.System).GetUtcNow())),
            new AdventureNameHandler(new Game.Adventure.AdventureNameService(adventureCatalog, itemResources.Items.AdventureNameTicket),
                adventureProjection, inventoryProjection, projection, clock),
            new TutorialHandler(tutorials, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, inventoryProjection),
            new AdventureShopHandler(new Game.Adventure.AdventureShopService(adventureCatalog, itemResources.Items,
                itemResources.GoldLimits, itemResources.EpicPieces), inventoryProjection, clock),
            new AdventureCapsuleHandler(new Game.Adventure.AdventureCapsuleService(adventureCatalog, growth), levelProjection, clock),
            new AdventureWeeklyHandler(adventureWeeklyProjection),
            new SkillHandler(learning, log, inventoryProjection),
            new SkillSwitchInventoryHandler(skillSwitchInventory, log),
            new TownHandler(projection, log, tagEvildomProjection, fiendwarRun,
                dungeon is DungeonHandler formalDungeon ? formalDungeon.EnterFiendwarAreaAsync : null, preyParties: parties),
            new TeleportHandler(new Game.Town.TeleportService(towns, itemResources.Teleports, itemResources.Items.Get, clock,
                options.TeleportPotionGates, guildParameters.TeleportCost, privilege: itemResources.PrivilegeServices), projection, inventoryProjection, presence, log, guildTeleportHandler),
            guildTeleportHandler,
            new SettingsHandler(settings, log, projection, chatEmoticons),
            new EpicWishHandler(new Game.EpicWish.EpicWishService(repository,
                new EpicWishCatalog(itemResources.EpicPieces, itemResources.Items).Contains)),
            avatarPresetHandler,
            new MailboxHandler(mailbox, mailboxProjection, inventoryProjection),
            new TitleHandler(titleService, new Game.Titles.TitleBookService(titleCatalog, itemResources.Items, itemResources.Contracts), titleProjection, inventoryProjection, online, settings, log),
            new FiendwarCounterHandler(repository, titleService, titleProjection, inventoryProjection),
            new FiendwarSpawnHandler(),
            new AntonNativeHandler(),
            new CollectBoxHandler(new Game.CollectBox.CollectBoxService(itemResources.CollectBoxes, itemResources.Items,
                itemResources.EpicPieces), collectBoxProjection, inventoryProjection, clock, retired: itemResources.EpicCollection is not null),
            new EpicProductionHandler(epicProduction,epicAbilities,epicPolicy,itemResources.Items,itemResources.GoldLimits,itemResources.EpicPieces,
                epicProductionProjection,inventoryProjection,clock),
            new InventoryHandler(new InventoryService(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, itemResources.Contracts, clock), inventoryProjection, log, tradeHandler,
                knightShields, collectBoxProjection),
            new CubeContractHandler(new CubeContractService(itemResources.Contracts), inventoryProjection, log, clock),
            new ConsumableUseHandler(new InventoryConsumableUseService(itemResources.RecoveryConsumables, clock), log, tutorials, itemResources.Items, inventoryProjection,
                new InventoryPremiumContractUseService(itemResources.Items, itemResources.Contracts, clock), creatures, creatureProjection, projection,
                new Game.ExpertJob.ExpertJobLearning(expertJobs, itemResources.Items, clock), expertJobs),
            new ConsumableDisguiseHandler(projection, log, new InventoryConsumableUseService(itemResources.RecoveryConsumables, clock), clock),
            weaponSkinHandler,
            rentalHandler,
            new CurrencyHandler(new Game.Currency.CurrencyService(itemResources.GoldLimits), inventoryProjection),
            new InventoryExpansionHandler(new InventoryExpansionService(itemResources.Items, clock), inventoryProjection, log),
            cargoHandler,
            new ShopHandler(
                new InventoryShopService(itemResources.Items, itemResources.Shops, itemResources.GoldLimits, itemResources.EpicPieces, clock, serverItemRules, epicRoadAvailable: epicRoad2019Enabled),
                cashShop,
                inventoryProjection, log,
                new Game.Marriage.MarriageShopService(itemResources.Items, itemResources.Shops,
                    itemResources.GoldLimits, itemResources.EpicPieces, marriageCatalog, clock), marriageProjection, promotions: cashPromotions, promotionPage: promotionPage, nativePromotionTown: promotionPageService is null ? null : projection,
                serverEvents: events, strongwayShops: itemResources.Shops,
                battlePassCertificateChanged: battlePassProjection is null ? null : battlePassProjection.MissionStateAsync, renameTown: projection),
            new RepairHandler(new InventoryRepairService(itemResources.Items, itemResources.Repair, towns, clock), inventoryProjection, log),
            new CharmChargingHandler(new InventoryCharmChargingService(itemResources.Items.Get,
                itemResources.Items.ActionConsumable, clock), inventoryProjection, log),
            new RandomOptionHandler(new InventoryRandomOptionService(itemResources.Items, itemResources.RandomOptions, clock: clock), inventoryProjection, log,
                new EquipmentResealService(itemResources.Items, itemResources.EquipmentReseals, itemResources.EpicPieces, clock)),
            new TextureChangeHandler(new InventoryTextureChangeService(itemResources.Items, itemResources.TextureChanges,
                itemResources.EpicPieces, clock), inventoryProjection, log),
            new TitleChangeHandler(new InventoryTitleChangeService(itemResources.Items, itemResources.TitleChanges, clock),
                inventoryProjection, log),
            new ItemChangeHandler(new InventoryItemChangeService(itemResources.Items, itemResources.GoldLimits,
                itemResources.EpicPieces, clock), inventoryProjection, log),
            new DarkRevelationHandler(new InventoryDarkRevelationService(itemResources.DarkRevelations,
                itemResources.EpicPieces, clock), itemResources.DarkRevelations, inventoryProjection, log),
            new EchonEquipmentHandler(new InventoryEchonEquipmentService(itemResources.Items, itemResources.Echon,
                itemResources.EpicPieces), inventoryProjection, log),
            new EquipmentUpgradeHandler(new InventoryEquipmentUpgradeService(itemResources.Items,
                itemResources.EquipmentUpgrades, itemResources.EpicPieces, clock), inventoryProjection, log),
            new EquipmentTransmissionHandler(new InventoryEquipmentTransmissionService(itemResources.Items,
                itemResources.EquipmentTransmissions, itemResources.EpicPieces, clock), inventoryProjection, log),
            new LimitCubeHandler(new InventoryLimitCubeService(itemResources.Items, itemResources.LimitCubes,
                itemResources.EpicPieces, itemResources.Contracts, itemResources.Boosters.DirectActivationItems,
                debugSettings: debugSettings, attributePairs: attributePairs), inventoryProjection, log),
            new EmblemCompoundHandler(new InventoryEmblemCompoundService(itemResources.Items,
                itemResources.EmblemCompounds, itemResources.GoldLimits, itemResources.EpicPieces, clock: clock), inventoryProjection, log, guildNpcBenefitService),
            new MonsterCardBindHandler(new InventoryMonsterCardBindService(itemResources.Items,
                itemResources.MonsterCardBinds, itemResources.GoldLimits, itemResources.EpicPieces, clock: clock), inventoryProjection, log),
            new MonsterCardUpgradeHandler(new InventoryMonsterCardUpgradeService(itemResources.Items, itemResources.Enchantments,
                itemResources.MonsterCardBinds, itemResources.GoldLimits, itemResources.EpicPieces, clock: clock), inventoryProjection, log),
            new GuildCompoundHandler(new InventoryGuildCompoundService(itemResources.Items,
                itemResources.GuildCompounds, itemResources.GoldLimits, itemResources.EpicPieces), inventoryProjection, log),
            new AvatarCompoundHandler(new InventoryAvatarCompoundService(itemResources.Items,
                itemResources.AvatarCompounds, itemResources.AvatarPackages, clock: clock), inventoryProjection, log),
            new AvatarDyeHandler(new InventoryAvatarDyeService(itemResources.Items, itemResources.AvatarDyes), inventoryProjection, log),
            new AvatarAbilityChangeHandler(new InventoryAvatarAbilityChangeService(itemResources.Items, itemResources.AvatarPackages, clock), inventoryProjection, log),
            new AvatarSocketHandler(new InventoryAvatarSocketService(itemResources.Items, itemResources.AvatarPackages, clock), inventoryProjection, log),
            new RefinementHandler(new InventoryRefinementService(itemResources.Items, itemResources.Refinement, clock: clock), inventoryProjection,
                guildBenefits: guildNpcBenefitService, announcements: upgradeAnnouncements),
            new EnchantmentHandler(enchantmentService, inventoryProjection, log),
            new EquipmentEmblemHandler(new InventoryEquipmentEmblemService(itemResources.Items, clock), inventoryProjection, log),
            new AvatarEmblemHandler(new InventoryAvatarEmblemService(itemResources.Items, clock), inventoryProjection, log),
            new TalismanHandler(new InventoryTalismanService(itemResources.Items),
                new InventoryTalismanCompoundService(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces),
                itemResources.Items, inventoryProjection, log, clock),
            new EnhancementHandler(new InventoryEnhancementService(itemResources.Items, itemResources.Enhancements,
                itemResources.MedalUpgrades, clock: clock, consumables: itemResources.RecoveryConsumables,
                amplification: new InventoryAmplifyUpgradeService(itemResources.Items, itemResources.AmplifyUpgrades, itemResources.Enhancements,
                    itemResources.Disjoint, itemResources.GoldLimits, itemResources.EpicPieces, clock: clock,
                    consumables: itemResources.RecoveryConsumables)), inventoryProjection, log,
                guildNpcBenefitService, upgradeAnnouncements, events),
            new AmplificationHandler(new InventoryAmplificationService(itemResources.Items, itemResources.Amplifications,
                itemResources.Enhancements, clock), inventoryProjection, log),
            new CreatureSkinHandler(skinService, inventoryProjection, log),
            new EquipmentEffectHandler(new InventoryEquipmentEffectService(itemResources.Items, clock), inventoryProjection, log),
            new CreatureEggHandler(new InventoryCreatureEggService(itemResources.CreatureEggs, itemResources.Items, clock), inventoryProjection, log),
            creatureHandler,
            new CreatureSealHandler(new Game.Creatures.CreatureSealService(itemResources.Items, itemResources.EpicPieces, clock), inventoryProjection, log),
            new DisjointHandler(new InventoryDisjointService(itemResources.Items, itemResources.Disjoint, itemResources.GoldLimits, itemResources.EpicPieces, expertJobs: expertJobs, clock: clock), inventoryProjection),
            new ExpertJobHandler(quests, expertJobs, itemResources.Items,
                itemResources.GoldLimits, itemResources.EpicPieces, inventoryProjection, log, presence, expertStores, enchantmentService, machineDisassembly,
                new Game.ExpertJob.ExpertJobEnchanting(expertJobs, itemResources.Items, itemResources.Enchantments, expertPolicy, clock), online),
            new AvatarDisjointHandler(new InventoryAvatarDisjointService(itemResources.Items, itemResources.AvatarDisjoint,
                itemResources.GoldLimits, itemResources.EpicPieces, clock: clock), inventoryProjection, log),
            new EpicBookHandler(new EpicPieceCraftService(itemResources.Items, itemResources.EpicPieces, itemResources.GoldLimits), inventoryProjection),
            // 原生史诗交换：CMD1569，配置 etc/epicitemexchange.etc，回执同 opcode 0x621。
            new EpicExchangeHandler(new EpicExchangeService(itemResources.EpicExchanges, itemResources.Items,
                itemResources.EpicPieces, itemResources.GoldLimits, itemResources.Boosters), inventoryProjection),
            new ChronicleEnchantHandler(new InventoryChronicleEnchantService(itemResources.Items, itemResources.ChronicleEnchants,
                itemResources.Disjoint, itemResources.AmplifyUpgrades, itemResources.GoldLimits, itemResources.EpicPieces, clock: clock), inventoryProjection, log),
            // 设计图升级：CMD271，材料与产物来自设计图自身的 [emancipate group]。
            new UpgradeChronicleHandler(new InventoryUpgradeChronicleService(itemResources.UpgradeChronicles, itemResources.Items,
                itemResources.EpicPieces, clock), inventoryProjection, itemResources.Items),
            // 设计图制造：CMD25，配方来自 [recipe] 设计图的 [input item]/[output item]。
            new CompoundHandler(new InventoryRecipeCraftService(itemResources.ItemRecipes, itemResources.Items,
                itemResources.EpicPieces, itemResources.GoldLimits, itemResources.ItemMakingSkills, clock), inventoryProjection, log),
            new SharedEffectItemHandler(inventoryBoosters, inventoryProjection, projection, log),
            new BoosterHandler(inventoryBoosters, inventoryProjection,
                new InventoryAvatarPackageService(itemResources.Items, itemResources.AvatarPackages, itemResources.GoldLimits, itemResources.EpicPieces, debugSettings, clock, itemResources.Contracts), log, clock),
            new VendingHandler(new InventoryVendingService(itemResources.VendingMachines, itemResources.Items, itemResources.GoldLimits,
                itemResources.EpicPieces, itemResources.Contracts, clock), inventoryProjection, log),
            new MagicBoxHandler(new InventoryMagicBoxService(itemResources.Items, itemResources.MagicBoxes, itemResources.GoldLimits, itemResources.EpicPieces,
                contracts: itemResources.Contracts, debugSettings: debugSettings, clock: clock, events: events), inventoryProjection, online, log),
            new DungeonSelectionHandler(projection, log, tutorials, selectionDungeons, partyDungeons, tagEvildomProjection, tagEvildomRun, lukeRun, antonRun, imperialArenaProjection, preyRun, fiendwarRun),
            new OperationHopeHandler(operationHope,selectionDungeons,log),
            new AssaultModeHandler(log, assaultMode, itemResources.EpicPieces, clock, itemResources.Items, itemResources.GoldLimits),
            new QuestLifecycleHandler(quests, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, log, questProjection,
                trainingSkills: learning),
            new ImageCommunicationHandler(imageCommunication, quests, log),
            new QuestHiddenHandler(quests,log),
            levelUpItems,
            new ExperienceConsumableHandler(new Game.Characters.ExperienceConsumableService(itemResources.Items, growth, clock),
                inventoryProjection, levelProjection, log, levelUpItems,
                new PermanentGrowthHandler(new Game.Characters.PermanentGrowthService(itemResources.Items, stats, learning, clock),
                    inventoryProjection, levelProjection, log),
                new LegacyStatusConsumableHandler(new Game.Characters.LegacyStatusConsumableService(itemResources.Items,
                    itemResources.GoldLimits, clock), inventoryProjection, log)),
            new QuestQuickClearHandler(quests,questConnections,questProjection,log,itemResources.Items,learning,levelUpProjection),
            new StackableActionHandler(quests,itemResources.Items,questProjection,log,levelProjection,learning,skinService,inventoryProjection,
                new Game.Creatures.CreatureChangeService(itemResources.Items.Get, itemResources.Items.CreatureChange,
                    itemResources.Creatures, clock, groups: itemResources.CreatureGroups,
                    growthItems: itemResources.Items.CreatureGrowthItem, actionItems: itemResources.Items.ActionConsumable),levelUpItems,weaponSkinHandler,
                new FatigueConsumableHandler(new Game.Characters.FatigueConsumableService(itemResources.Items, clock), inventoryProjection, log), rentalHandler, creatureHandler,
                new InventoryPeriodExtensionService(itemResources.Items, towns, clock), new InventoryMileageService(itemResources.Items, towns, clock),
                new InventoryEquipmentPeriodChangeService(itemResources.Items, towns, clock), avatarPresetHandler, guildEconomyHandler, guildExperienceHandler,
                new InventoryNpcFavorService(itemResources.Items.NpcFavorItem, npcFavor, towns, clock), marriageHandler,
                new DimensionEntryTicketService(itemResources.Items, clock),
                incounts is null ? null : new DungeonIncountTicketHandler(new Game.Dungeons.DungeonIncountTicketService(itemResources.Items, incounts, towns, clock,
                    ticketRewardLimits), repository, inventoryProjection, log),
                guildDungeonScrollHandler, cargoHandler),
            new CreatureTransportHandler(new Game.Creatures.CreatureTransportService(itemResources.Items.Get,
                itemResources.Items.ActionConsumable, itemResources.Creatures, repository, () => creatureTransportMailPolicy, clock), inventoryProjection, log,
                new EquipmentTransportService(itemResources.Items.Get, itemResources.Items.ActionConsumable,
                    itemResources.EquipmentTransports, itemResources.EpicPieces, repository, clock)),
            new QuestConditionHandler(log, quests, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, questRooms, questParameters, growth),
            questCompletion,
            new ClassChangeHandler(classChange, levelProjection, inventoryProjection, questProjection, projection, log, clock),
            new GrowUpChangeHandler(new Game.Characters.GrowUpChangeService(GrowUpChangeCatalog.Load(pvf), classChange),
                levelProjection, inventoryProjection, questProjection, projection, log, clock),
            dungeon,
            marriageHandler,
            new AgitWarHandler(),
            raidHandler,
            new RaidCombatHandler(repository, itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, inventoryProjection, log, clock, repository, projection),
            // 公会：创建窗口的两次查重（CMD 0x9C / 0x9D）、介绍校验（0x2E3）与建会认证链路（0x2E5 / 0x2E6 / 0x2E7）。
            // 顺序模式下创建者可能已经下线：接受认证时用离线账号租约提交，因此这里显式注入账号 owner 表。
            new GuildHandler(new Game.Guild.GuildDirectory(repository, guildParameters), guildPermits, online, owners, log, guildProjection, guildInvitations),
            new GuildPanelHandler(guildPanels, log, guildNpcProjection, guildDungeonProjection, guildRanking),
            new GuildHongbaoHandler(guildHongbao, inventoryProjection, log),
            new GuildRankingHandler(guildRanking),
            new GuildManagementHandler(guildManagement),
            new GuildApplicationHandler(guildApplications, guildManagement, log),
            new GuildGovernanceHandler(new Game.Guild.GuildGovernanceService(repository, guildManagement, channels: channels), log),
            new GuildCargoHandler(guildCargoService, guildCargoProjection, log),
            guildEconomyHandler,
            new GuildNpcHandler(guildNpcService, guildNpcProjection, log, guildNpcBenefitService, inventoryProjection),
            new GuildAttendanceHandler(new Game.Guild.GuildAttendanceService(repository, clock)),
            new GuildAppearanceHandler(new Game.Guild.GuildAppearanceService(repository,
                new GameWorld.Guilds.GuildAppearanceCatalog(pvf), guildManagement), log),
            new AuctionHandler(itemResources.Items, auctions, inventoryProjection, auctionProbe.NextSearch, auctionProbe.NextAverage,
                auctionProbe.NextMyList, log, online),
            new ClientNoticeHandler(log),
            // 聊天：0x0011 入站按 CP936 解析；普通/公会/悄悄话投 0x0C（正文带 CP936 文本，客户端按长度读取），
            // 两种喇叭投已实测可见的 0x76 喇叭页签（见 Docs/模块/聊天.md）。
            // 成员/目标查询走只读存储合同（repository），在线定位与投递走 OnlineSessionDirectory，不另建在线状态。
            new ChatHandler(new Game.Chat.ChatService(repository, new Game.Chat.ChatDelivery(online), repository), inventoryProjection, log,
                new Game.Chat.NamedWhisperService(online, repository), guildContribution,
                new SelfCharacterScoreProjection(new Game.Characters.CharacterInvestmentService(itemResources.Items,
                    itemResources.CharacterInvestmentMetadata, itemResources.CollectBoxes, itemResources.RandomOptions),
                    new Game.Characters.CombatPowerService(itemResources.Items, itemResources.CharacterInvestmentMetadata, stats, characters,
                        itemResources.CollectBoxes, itemResources.EpicCollection, itemResources.EpicCollectionNativeBox)), chatEmoticons,
                promotionPage: promotionPage, learning: learning, helperShops: itemResources.Shops)
#if DEBUG
                { DebugDungeonKill = dungeon is DungeonHandler killHandler ? killHandler.DebugKillAsync : null }
#endif
        ];
        foreach (var module in modules)
            module.Register(commands);
        if (battlePassRewards is not null && battlePassSeason is not null)
            new BattlePassHandler(battlePassRewards, battlePassSeason, inventoryProjection, log).Register(commands);
        if (battlePassStart is not null && battlePassProjection is not null)
            new BattlePassMissionHandler(clock, battlePassProjection.MissionStateAsync, log).Register(commands);
        if (itemResources.PcRoom is { } pcRoom)
        {
            new PcRoomHandler(new Game.PcRoom.PcRoomRewardService(pcRoom, itemResources.Items,
                itemResources.GoldLimits, itemResources.EpicPieces), inventoryProjection, log, clock).Register(commands);
            new FatigueAccelerationHandler(log).Register(commands);
        }
        settlement?.Register(commands);
        questReplay?.Register(commands);
        if (epicPieceShop is not null) new EpicPieceShopHandler(epicPieceShop, inventoryProjection, log).Register(commands);
        if (secretShop is not null) new SecretShopHandler(secretShop, inventoryProjection, log).Register(commands);
        if (pcRoomTimePoint is not null) new PcRoomTimePointHandler(log).Register(commands);
        if (dailyAttendance is not null) new DailyAttendanceHandler(log).Register(commands);
        new ReturningAdventurerHandler(inventoryProjection, log).Register(commands);
        if (weeklyAttendance is not null) new WeeklyAttendanceHandler().Register(commands);
        new Strongway2019EventHandler(strongwayEvent).Register(commands);
        if (monsterMockBattle is not null) new MonsterMockBattleHandler(log).Register(commands);
        commands.Seal();
        log.Write("startup", new { Stage = "Command registration", State = "complete", Commands = commands.Count });
        var login = new LoginHandler(options, owners, accounts, channels, log);
        var native = new NativeChannel(options, online, log, new NpcFavorAppearanceService(npcFavor));
        Action<GameConnectionContext>? prepareDungeon = dungeon is DungeonHandler formal ? context =>
        {
            formal.PreparePartyContext(context);
            settlement?.PreparePartyContext(context);
        } : null;
        var game = new GameProtocolHandler(options, login, commands, repository, towns, online, projection, log, createActivity, mailboxProjection, quests, debugSettings, adventureProjection,questEffects,itemResources.Contracts,stats,inventoryProjection,clock,guildProjection,passiveDrops,devil,creatures,creatureProjection,questStages,itemResources.Boosters,native,itemResources.Items,itemResources.GoldLimits,itemResources.EpicPieces,experienceBonuses,weaponSkinProjection,expertStores,presence,incounts: incounts,levels: levelProjection,social: social,parties: parties,operationHope: operationHope,prepareDungeon: prepareDungeon,guildManagement: guildManagementProjection,guildInvitations: guildInvitations,guildCargo: guildCargoProjection,guildEconomy: guildEconomyProjection,guildTeleport: guildTeleportHandler,guildTeleportService: guildTeleportService,guildNpcs: guildNpcProjection,enableLukeRaidStart: lukeStart is not null,arena: arena,guildDungeons: guildDungeons,pvpRatings: pvpRatings,tagEvildomRun: tagEvildomRun,imperialArena: imperialArenaProjection, monsterBattleLevels: monsterBattleLevels.Settings, monsterAi: monsterAi.Settings, itemCycles: serverItemCycles,lukeRejoin: lukeRejoin,guildNpcBenefits: guildNpcBenefitService, trade: tradeHandler, pvpMissions: pvpMissions, missionBook: pvpMissionBook, serverEvents: events, promotionStore: repository, settingsProjection: settingsProjection, consumables: itemResources.RecoveryConsumables, springTreasure: springTreasure, strongway2019: strongwayCatalog, strongway2019AntiEvil: strongwayAntiEvil, strongwayMatching: strongwayMatching, strongwayProjection: strongwayProjection, pcRoom: itemResources.PcRoom, pcRoomTimePoint: pcRoomTimePoint, riftNamedEpics: riftNamedEpics, endlessAdventure: endlessAdventure, dailyAttendance: dailyAttendance, weeklyAttendance: weeklyAttendance, monsterMockBattle: monsterMockBattle, epicPieceBonuses: itemResources.EpicPieceBonusDrops, dropControl: dropControl.Settings,
            collectBoxes: collectBoxProjection);
        if (options.EnableHostedDungeonEligibility)
            game.AttachHostedDungeonEligibility(new HostedDungeonEligibilityCoordinator(
                new HostedDungeonEligibilityOptions
                {
                    Enabled = true,
                    HostFileName = string.IsNullOrWhiteSpace(options.HostedDungeonEligibilityHost) ? null : options.HostedDungeonEligibilityHost
                }, log.Write));
        var channel = new ChannelProtocolHandler(options, gameChannels, channels, log);
        Func<CancellationToken, Task>? gmCommands = options.GmPort == 0 ? null : stop => DevelopmentGmServer.Run(options.GmPort, DevelopmentCommand, stop);
        var startedAt = DateTimeOffset.Now;
        var webReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool rechargeWebAvailable = false;
        var geometrySignatures = GameWorld.Maps.MapGeometryCapabilities.Build(pvf, towns.Geometry, towns.GeometryPaths);
        log.Write("startup", new { Stage = "Common map geometry capability", State = "complete", Maps = geometrySignatures.Count });
        Func<PacketCapture?, CancellationToken, Task> gmWeb = (capture, stop) => GmWebServer.RunWithRechargeAsync(options.GmWebPort, options.RechargeWebPort,
            new GmWebData(options, startedAt, online, new GmAccountDirectory(Path.Combine(options.DataDirectory, "game.db")),
                DevelopmentCommand, mailbox, itemResources.GoldLimits, new GmAudit(Path.Combine(options.DataDirectory, "gm-audit.jsonl"), options.FileLogsEnabled), raidWindows,
                new GameWorld.Events.EventResourceCatalog(pvf), promotions, promotionConfiguration, monsterAi, dropControl,
                new GmAccountManagement(new AuthenticationRepository(Path.Combine(options.DataDirectory, "game.db")), owners),
                new GmProgressManagement(repository, owners, pvpRatingCatalog),
                new GmSocialManagement(repository, repository, owners, guildNpcCatalog, marriageCatalog, itemResources.Items, guildManagement.Publish),
                raidStartConfiguration, new GmAppearanceManagement(repository, owners, itemResources.Items, itemResources.Skins, itemResources.GoldLimits, itemResources.EpicPieces),
                new GmInventoryManagement(repository, owners, online,
                    new InventoryService(itemResources.Items, itemResources.GoldLimits, itemResources.EpicPieces, itemResources.Contracts, clock), mailbox)), stop, capture, options,
                available => { rechargeWebAvailable = available; webReady.TrySetResult(); },
                error => log.Write("client_web_failed", new { Address = options.ListenAddress, Port = options.RechargeWebPort,
                    Reason = error.GetType().Name, error.Message, Continuing = "Game listeners remain enabled" }),
                geometry: path => geometrySignatures.GetValueOrDefault(path),
                geometrySnapshot: new MapGeometryHttpSnapshot(geometrySignatures));
        // 两个管理入口任一退出或失败都取消整个实例，与其他监听一致。
        // 决斗维护也使用此生命周期；关闭两个GM入口时仍须配对及回收预约。
        Func<PacketCapture?, CancellationToken, Task> management = RunManagement;
        log.Write("startup", new { Stage = "Runtime assembly", State = "complete", ElapsedMs = Math.Round(timer.Elapsed.TotalMilliseconds, 3) });
        // 存档 schema 版本在这里交给宿主写进 ready.json 与启动日志；Network 不直接依赖 Persistence。
        return new ServerHost(options, channel, game, management, OnlineCharacters, Started, log, gameChannels,native,gameCache,
            guildInvitations,guildEconomyProjection,guildTeleportService,guildNpcService,guildHallWait.RunAsync,
            runWorld: marriageScheduler.RunAsync, gameplayTimers: lukeTimers, saveVersion: SqliteMigrations.CurrentVersion,
            lukeRejoinCandidate: lukeRejoin is null ? null : lukeRejoin.DescribeCandidate, managementReady: webReady.Task,
            rechargeWebAvailable: () => rechargeWebAvailable);

        async Task RunManagement(PacketCapture? capture, CancellationToken stop)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var running = new List<Task>();
            Exception? failure = null;
            try
            {
                stop.ThrowIfCancellationRequested();
                // 展示目录由独立 GM 预生成，开启管理接口不触发物品、属性或任务全表预热。
                running.Add(MaintainPvp(lifetime.Token));
                if (gmCommands is not null) running.Add(gmCommands(lifetime.Token));
                if (gmWeb is not null) running.Add(gmWeb(capture, lifetime.Token));
                await await Task.WhenAny(running);
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                lifetime.Cancel();
                // 双入口任一退出时，等待另一入口与全部索引收尾后再结束本实例。
                try { await Task.WhenAll(running); }
                catch (OperationCanceledException) when (failure is not null && lifetime.IsCancellationRequested) { }
                catch (Exception cleanup) when (failure is not null && !ReferenceEquals(cleanup, failure))
                {
                    throw new AggregateException("GM入口失败且退出收尾失败", failure, cleanup);
                }
            }
        }
        async Task MaintainPvp(CancellationToken stop)
        {
            var time = clock ?? TimeProvider.System;
            // 轮询使用实际服务节奏；注入时钟只判业务期限，不注册到其他玩法的专用定时器。
            using var pulse = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await pulse.WaitForNextTickAsync(stop))
                {
                    if (strongwayHandler is not null)
                    {
                        try { await strongwayHandler.MaintainAsync(stop); }
                        catch (Exception error) when (error is System.Data.Common.DbException or IOException or InvalidOperationException)
                        {
                            log.Write("strongway2019_maintenance_failed", new { Error = error.GetType().Name, error.Message });
                        }
                    }
                    var expired = await arena.MaintainMatchingAsync(time.GetUtcNow(), stop, (room, exception) =>
                        log.Write("pvp_maintenance_failed", new { Room = room, Error = exception.Message }));
                    if (expired.Length != 0) arena.Publish(expired);
                    // 每轮有限配对；双方连接忙时跳过，不创建独立后台任务或等待socket。
                    for (int paired = 0; paired < 32; paired++)
                    {
                        Game.Pvp.PvpMatchingRoomEntry? entry;
                        try
                        {
                            entry = await arena.PrepareNextOrdinaryMatchingAsync(time.GetUtcNow(), stop);
                        }
                        catch (Exception error) when (error is System.Data.Common.DbException or IOException or InvalidOperationException)
                        {
                            log.Write("pvp_matching_prepare_failed", new { Error = error.GetType().Name, error.Message });
                            break;
                        }
                        if (entry is null) break;
                        try
                        {
                            arena.Publish(entry.Initial.Select(notice => notice with
                            {
                                Kind = Game.Pvp.PvpArenaNoticeKind.Matching,
                                MatchingId = entry.Load.Id,
                                MatchingRatings = entry.Load.Members.Select((ticket, at) =>
                                    KeyValuePair.Create(ticket.Actor.Character.Id, entry.Ratings[at])).ToImmutableDictionary()
                            }));
                            log.Write("pvp_matching_pair", new { Matching = entry.Load.Id, Room = entry.Room.Id });
                        }
                        finally { entry.Room.Commands.Release(); }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        OnlineCharacterView[] OnlineCharacters() => online.Snapshot()
            .Select(character => new OnlineCharacterView(character.Account, character.CharacterId, character.Name,
                character.Ready, character.Phase.ToString(), character.State.ToString())).ToArray();
        void Started()
        {
            var missingMaps = towns.Areas.Values.SelectMany(area => area.Phases.Prepend(area.Default))
                .Where(map => map.Error is not null).Select(map => new { map.Path, map.Error }).Distinct().ToArray();
            // 勇士对决已下架，只有原城镇表保留了该历史入口。其他地图缺失继续报警。
            const string retiredGate = "map/gcontents/191030_dnfaos/town/gate_dnfaos.map";
            var retired = missingMaps.Where(map => string.Equals(map.Path, retiredGate, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(map.Error, "map-resource-missing: " + retiredGate, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (retired.Length != 0)
                log.Write("resource_note", new { Stage = "Town maps", Reason = "retired-village-event-gate", MissingMaps = retired });
            var activeMissing = missingMaps.Except(retired).ToArray();
            if (activeMissing.Length != 0)
                log.Write("resource_warning", new { Stage = "Town maps", Count = activeMissing.Length, MissingMaps = activeMissing });
            log.Write("ready", new
            {
                options.ChannelPort,
                options.GamePort,
                ChannelEntries = gameChannels.Endpoints,
                options.GmPort,
                options.DevelopmentAccount,
                options.DevelopmentDungeonEntryProbe,
                Pid = Environment.ProcessId,
                Towns = towns.Areas.Keys.Select(key => key.Item1).Distinct().Count(),
                Areas = towns.Areas.Count,
                MissingMaps = missingMaps
            });
        }
        string DevelopmentCommand(string line)
        {
            string result = monsterBattleLevels.Answer(line) ?? monsterAi.Answer(line) ?? dropControl.Answer(line) ?? DevelopmentGm.Answer(line, options.DevelopmentAccount, repository, owners, online.Find,
                mailbox, itemResources.Items, progress, cashShop, debugSettings, events, developmentCatalog,
                online.FindConnection, log, noticeSender, online.RefreshFatigueDisplays);
            log.Write("gm", new { Ok = result.StartsWith("OK ", StringComparison.Ordinal), Result = result.Length > 180 ? result[..180] : result });
            return result;
        }
    }
}
