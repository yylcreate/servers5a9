using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using DfoServer.Game.Auth;
using DfoServer.Persistence;
using DfoServer.GameWorld.Items;
using PvfLib;

namespace DfoServer.Infrastructure;

internal static class ServerLifetime
{
    public static async Task RunAsync(ServerOptions options, PvfArchive pvf, CharacterRepository repository, TownCatalog towns, CharacterCatalog characters,
        SkillLearningCatalog learning, ItemResources itemResources, DfoServer.GameWorld.Quests.QuestCatalog quests, ServerLog log,
        DfoServer.GameWorld.Adventure.AdventureCatalog? adventureCatalog = null,
        CharacterGrowthCatalog? growthCatalog = null, Func<CashShopPromotionCatalog>? promotions = null,
        CashShopPromotionConfiguration? promotionConfiguration = null, DungeonCatalog? dungeonCatalog = null)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, args) =>
        {
            args.Cancel = true;
            stop.Cancel();
        };
        EventHandler onExit = (_, _) => stop.Cancel();
        Console.CancelKeyPress += onCancel;
        AppDomain.CurrentDomain.ProcessExit += onExit;
        try
        {
            bool resetDefaults = ServerDefaultsUpgrade.Apply(options.DataDirectory, options.EpicRoad2019Enabled);
            log.Write("server_defaults_upgrade", new { ServerDefaultsUpgrade.Generation, Applied = resetDefaults,
                Activities = "registered-implemented", RaidWindows = "all-supported-all-day", SupportCompanions = "off-on-upgrade" });
            Directory.CreateDirectory(options.LogDirectory);
            using var watcher = new FileSystemWatcher(options.LogDirectory, "stop.request")
            {
                EnableRaisingEvents = true
            };
            void RequestStop()
            {
                try
                {
                    if (options.LauncherSession.Length == 0 ||
                        File.ReadAllText(Path.Combine(options.LogDirectory, "stop.request")).Trim() == options.LauncherSession)
                        stop.Cancel();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            watcher.Created += (_, _) => RequestStop();
            watcher.Changed += (_, _) => RequestStop();
            watcher.Renamed += (_, _) => RequestStop();
            if (File.Exists(Path.Combine(options.LogDirectory, "stop.request")))
                throw new InvalidDataException("Remove prior stop.request before starting a new run");
            var host = StartupStage.Run(log, "Runtime construction", () => ServerRuntime.Create(options, pvf, repository, towns, characters, learning, itemResources, log, quests,
                adventureCatalog: adventureCatalog, growthCatalog: growthCatalog, promotions: promotions,
                promotionConfiguration: promotionConfiguration,
                enablePromotionPage: options.EnablePromotionPage,
                epicRoad2019Enabled: options.EpicRoad2019Enabled, dungeonCatalog: dungeonCatalog));
            await host.RunAsync(stop.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            AppDomain.CurrentDomain.ProcessExit -= onExit;
        }
    }
}
