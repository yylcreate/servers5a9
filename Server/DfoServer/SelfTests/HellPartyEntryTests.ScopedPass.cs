using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Quests;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class HellPartyEntryTests
{
    static void RunScopedPass(TownCatalog towns, PvfArchive pvf, CharacterCatalog characters, ItemResources items,
        QuestCatalog quests, SkillLearningCatalog skills)
    {
        var dungeons = Testing.SelfTestCatalogs.Dungeons(pvf);
        var rooms = Testing.SelfTestCatalogs.Rooms(pvf);
        var drops = Testing.SelfTestCatalogs.MonsterDrops(pvf);
        var dropPolicy = new DungeonResourceDropPolicy(Testing.SelfTestCatalogs.DropRules(pvf),
            items.DungeonDropItems, drops.Get, items.Items.Get, items.DungeonSpecialDrops);
        var hellRewards = new DungeonHellRewardPolicy(DungeonHellDropRules.TryLoad(pvf)!, items.DungeonDropItems);
        var growth = Testing.SelfTestCatalogs.Growth(pvf, skills);
        foreach (int dungeon in new[] { 190, 310, 291100308 })
        {
            var (done, position) = DungeonEntryCostTests.Selection(towns, dungeon);
            done.UnionWith(quests.All.Select(quest => quest.Id));
            bool allowed = dungeon != 291100308;
            using var fixture = new QuestSceneTests.Fixture(towns, characters, skills, growth, quests, false, 95,
                [.. done], position: position, items: [(10161613, 2), (3330, 60)]);
            That(fixture.Session.BeginDungeonSelection() is not null, "真实选图上下文准备受限券入口");
            FormalDungeonReceipt? Enter() => fixture.Session.EnterFormalDungeon((uint)dungeon, 0, 4, dungeons, rooms,
                pieces: items.EpicPieces, drops: drops, items: items.Items, hellParty: true,
                prepareDrops: entry => dropPolicy.PrepareEntry(entry, hellRewards));
            var before = fixture.Read();
            if (allowed)
            {
                fixture.Sql("CREATE TRIGGER scoped_pass_fail AFTER UPDATE ON character_dungeon_state BEGIN SELECT RAISE(ABORT,'scoped pass rollback'); END");
                Reject<Microsoft.Data.Sqlite.SqliteException>(() => Enter(), "斗鬼扣票后的尝试号故障必须整笔回滚");
                That(QuestCompletionRepositoryTests.Same(before, fixture.Read()) && fixture.Session.DungeonSnapshot is null,
                    "斗鬼、邀请函、疲劳与尝试号一起回滚");
                fixture.Sql("DROP TRIGGER scoped_pass_fail");
            }
            var entered = Enter();
            var after = fixture.Read();
            That(entered is not null && entered.HellTicket?.ItemId == (allowed ? 10161613 : 3330) &&
                after.Inventory.Items.Where(item => item.Core.ItemId == 10161613).Sum(item => item.Core.Count) == (allowed ? 1 : 2) &&
                (!allowed || after.Inventory.Items.Where(item => item.Core.ItemId == 3330).Sum(item => item.Core.Count) == 60),
                "寂静城与地轨普通深渊优先斗鬼，哈林只扣邀请函且不消费斗鬼");
        }
    }
}
