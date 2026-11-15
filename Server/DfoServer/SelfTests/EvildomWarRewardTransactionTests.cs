using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class EvildomWarRewardTransactionTests
{
    internal static void Run(TcpTestResources resources, EvildomWarCatalog catalog, string root)
    {
        int before = Count;
        string path = Path.Combine(root, "war-rewards.db");
        var repository = new CharacterRepository(path, resources.Quests, rewardItems: resources.ItemResources.Items);
        var owners = new AccountOwners();
        using var owner = owners.Acquire("warrewards", () => { });
        var candidate = CharacterCreation.Prepare("WarRewards", resources.Characters.Get(0),
            catalog.WaitingArea, catalog.WaitingArea, resources.Learning.Get);
        var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
            { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning);
        repository.Create(owner, candidate with { Level = 95, AcceptedStoryLevel = 95, InitialLearning = learning });
        var clock = new ConsumableUseSessionTests.FakeClock();
        var parties = new PartyService(repository, clock);
        var service = new PartyDungeonService(parties, repository, hiddenDraw: maximum => maximum - 1);
        var session = new GameSession(repository, resources.Towns, owner, questCatalog: resources.Quests,
            entry: new(new(2, 41), 54, "[evildom_war]"), timeProvider: clock,
            incounts: DungeonIncountCatalog.Load(resources.Archive));
        try
        {
            session.Select(0, resumeTown: true); session.MarkReady(); session.CurrentParty = () => parties.Current(session);
            var policy = new EvildomWarRewardPolicy(catalog, resources.ItemResources.Items, resources.ItemResources.Boosters);
            var items = resources.ItemResources.Items;
            That(!DfoServer.Game.Inventory.Services.RuneBoxSelection.CanBoostOwnClass(0, 0) &&
                DfoServer.Game.Inventory.Services.RuneBoxSelection.CanBoostOwnClass(0, 1) &&
                DfoServer.Game.Inventory.Services.RuneBoxSelection.CanBoostOwnClass(9, 0) &&
                items.TalismanCandidates(3).All(id => items.Talisman(id)!.AllowsUse(95, 0, 0) == false) &&
                items.RuneCandidates(0).All(id => items.Rune(id)!.AllowsUse(95, 0, 0) == false) &&
                items.TalismanCandidates(3).Any(id => items.Talisman(id)!.AllowsUse(95, 0, 1)) &&
                items.RuneCandidates(0).Any(id => items.Rune(id)!.AllowsUse(95, 0, 1)),
                "未转职角色不满足护石与符文首转条件，自身转职掉落率加成不会触发");
            for (int branch = 0; branch < 2; branch++)
            {
                int capturedBranch = branch;
                var guideDrops = new EvildomWarSarpozaDropPlan(2, (0, 1, 95), items).Generate(
                    bound => bound == 2 ? capturedBranch : 0, clock.GetUtcNow());
                That(guideDrops.Length == (branch == 0 ? 13 : 14) &&
                    guideDrops[0].Item is { ItemId: 490014022, Count: 1 } &&
                    guideDrops.Skip(1).All(row => row.Item is { Kind: DfoServer.GameWorld.Items.ItemKind.Rune, Count: 1 }),
                    "引导模式夏勒·弗兹固定掉落1个不稳定的护石碎片及12或13个随机符文");
            }
            var normalDrops = new EvildomWarSarpozaDropPlan(0, (0, 1, 95), items).Generate(_ => 0, clock.GetUtcNow());
            That(normalDrops.Length == 22 && normalDrops[0].Item is { ItemId: 490014022, Count: 1 } &&
                normalDrops.Skip(1).All(row => row.Item is { Kind: DfoServer.GameWorld.Items.ItemKind.Rune, Count: 1 }),
                "普通模式夏勒·弗兹固定掉落1个不稳定的护石碎片及21个随机符文");
            for (int branch = 0; branch < 4; branch++)
            {
                int capturedBranch = branch;
                var hardDrops = new EvildomWarSarpozaDropPlan(1, (0, 1, 95), items).Generate(
                    bound => bound == 4 ? capturedBranch : 0, clock.GetUtcNow());
                int expectedRuneCount = branch switch { 0 => 25, 1 => 26, _ => 21 };
                int expectedRoughStoneCount = branch switch { 2 => 4, 3 => 5, _ => 0 };
                That(hardDrops[0].Item is { ItemId: 490014022, Count: 1 } &&
                    hardDrops.Count(row => row.Item is { Kind: DfoServer.GameWorld.Items.ItemKind.Rune, Count: 1 }) == expectedRuneCount &&
                    (expectedRoughStoneCount == 0
                        ? hardDrops.Length == 1 + expectedRuneCount
                        : hardDrops.Length == 2 + expectedRuneCount && hardDrops[^1].Item is { ItemId: 10310787 } stone && stone.Count == expectedRoughStoneCount),
                    "困难模式夏勒·弗兹四分支掉落不稳定的护石碎片、随机符文与耀眼的符文原石");
            }
            foreach (byte mode in new byte[] { 0, 1, 2 })
                foreach (int roll in new[] { 0, 4999, 5000, 9372, 9872, 9999 })
                {
                    var choice = policy.Prepare(mode, session.Selected!, maximum => Math.Min(roll, maximum - 1));
                    var products = policy.Materialize(choice, clock.GetUtcNow());
                    That(products.Length > 0 && products.All(item => item.Uid == 0), "真实奖励表的固定物品、符文、护石及卡片都能展开完整产物");
                    foreach (var item in products) { item.Core.Validate(); item.ValidateDetails(allocating: true); }
                }
            That(parties.SetInformation(session, 0, PartySettings.Default with { Kind = 5, KindArgument = 0 }).Accepted &&
                service.StartEvildomWar(session, catalog) is null, "奖励事务夹具使用真实单人魔界队伍开战");
            var war = session.ReadEvildomWar()!;
            // 前四图仅作为本事务夹具的领域前提；完整五图真实击杀由TCP覆盖，王座仍必须实际完成Run。
            foreach (var row in war.Battle.View.Dungeons.Where(row => row.Kind == 0).ToArray())
            {
                var identity = new DungeonRunIdentity(session.Selected!.Id, 0, 1, Guid.NewGuid(), 1);
                That(war.Battle.Enter((uint)row.Id, [identity], clock.GetUtcNow()) is not null &&
                    war.Battle.Complete([new(identity, (uint)row.Id, [Guid.NewGuid()])], clock.GetUtcNow()) is not null,
                    "事务夹具准备四张前置图领域状态");
            }
            uint throne = (uint)war.Battle.View.Dungeons.Single(row => row.Kind == 1).Id;
            var dungeons = SelfTestCatalogs.Dungeons(resources.Archive);
            That(service.BeginSelection(session, throne).Length == 1, "奖励夹具进入已解锁王座");
            var entered = service.Enter(session, throne, 2, dungeons, SelfTestCatalogs.Rooms(resources.Archive), null, null, null, null);
            That(entered.Any(notice => notice.Kind == PartyDungeonNoticeKind.Entry), "王座真实入场并提交费用和尝试");
            var instance = session.PartyDungeon!;
            var entry = entered[0].Scene!.Entry;
            var route = QuestStoryRouteTests.Path(entry.Maze.StaticTopology, entry.StartMap.Position, entry.BossMap.Position);
            foreach (var point in route)
            {
                instance.CompleteLoading(session);
                var scene = session.CurrentFormalDungeonScene()!;
                foreach (var monster in scene.Monsters.Monsters.Where(monster => monster.IsBlocking && monster.CanReportDeath && !monster.IsFriendly)
                    .OrderBy(monster => monster.IsBoss))
                {
                    var observation = FormalDungeonSessionTests.Observation(scene, monster);
                    instance.ObserveDeath(session, monster.ObjectKey, current => current.ObserveFormalDungeonDeath(observation,
                        SelfTestCatalogs.KillExperience(resources.Archive), resources.Growth));
                }
                if (point == route[^1]) break;
                var next = route[Array.IndexOf(route, point) + 1];
                That(instance.Move(session, (byte)next.X, (byte)next.Y, 0).Length == 1, "奖励夹具沿真实王座路线推进");
            }
            That(war.Battle.Completion is not null, "只有真实王座终点ClearFact才可规划奖励");
            var completedView = war.Battle.View;
            That(session.CommitEvildomWarReward(policy, repository, completedView with { BattleId = Guid.NewGuid() }) is null &&
                session.CommitEvildomWarReward(policy, repository, completedView with { Revision = completedView.Revision - 1 }) is null &&
                war.RewardSelection is null && war.RewardPlan is null && war.RewardCommit is null,
                "旧战役或旧版本通知在抽样和写库之前拒绝，不能替当前战役提前冻结奖励");
            int talisman = resources.ItemResources.Items.TalismanCandidates(3).First();
            // 强制十二件非堆叠护石，覆盖跨邮件批次的完整实例与事务原子性。
            war.RewardSelection = new(0, [new(2, talisman, 12)]);
            string Assets() => Scalar("SELECT count(*) FROM mailbox_messages") + ":" + Scalar("SELECT count(*) FROM character_inventory_items") +
                ":" + Scalar("SELECT count(*) FROM mailbox_attachments");
            string initial = Assets();
            Sql("CREATE TRIGGER reject_war_reward BEFORE UPDATE ON character_evildom_war_rewards BEGIN SELECT RAISE(ABORT,'war reward failure'); END");
            Reject<SqliteException>(() => session.CommitEvildomWarReward(policy, repository), "邮件插入后回执SQL失败");
            var frozen = war.RewardPlan!;
            That(Assets() == initial && war.RewardCommit is null && frozen.Items.Length == 12 &&
                Scalar("SELECT count(*) FROM character_evildom_war_rewards WHERE delivered=0") is 1L,
                "失败回滚两封邮件和十二件附件，原完整抽样已持久冻结供重试");
            Sql("DROP TRIGGER reject_war_reward");
            var reopened = new CharacterRepository(path, resources.Quests, rewardItems: resources.ItemResources.Items);
            That(reopened.RecoverEvildomWarDeliveries(owner, session.Selected!.Id) is [{ Inventory.Changed: true, MailIds.IsEmpty: true }] &&
                reopened.RecoverEvildomWarDeliveries(owner, session.Selected.Id).IsEmpty,
                "重建仓储后无需旧Run，恢复原冻结完整资产且重复恢复不再交付");
            var receipt = session.CommitEvildomWarReward(policy, repository)!;
            var sourceMember = instance.Members.Single();
            var teamRow = new EvildomWarPartyReward(sourceMember, receipt);
            That(receipt.Commit.Plan.Run.Snapshot.Identity.Epoch != receipt.Admission.Epoch &&
                sourceMember.Actor.Epoch == receipt.Admission.Epoch,
                "王座实际过图推进Run地图代次，原成员选角代次保持独立");
            That(teamRow.IsFrom(completedView) &&
                !(teamRow with { Member = sourceMember with { Slot = 2 } }).IsFrom(completedView) &&
                !(teamRow with { Member = sourceMember with { Actor = sourceMember.Actor with { Epoch = sourceMember.Actor.Epoch + 1 } } }).IsFrom(completedView) &&
                !(teamRow with { Receipt = receipt with { Generation = receipt.Generation + 1 } }).IsFrom(completedView) &&
                !teamRow.IsFrom(completedView with { Revision = completedView.Revision - 1 }),
                "团队显示行须保持原席位、原generation、原选角和原战役版本，不能把旧结果贴给新槽位");
            using (var otherOwner = new AccountOwners().Acquire(owner.Account, () => { }))
            {
                var otherSession = new GameSession(repository, resources.Towns, otherOwner);
                try
                {
                    That(otherOwner.Generation == receipt.Generation &&
                        !(teamRow with { Member = sourceMember with { Actor = sourceMember.Actor with { Owner = otherOwner } } }).IsFrom(completedView) &&
                        !(teamRow with { Member = sourceMember with { Actor = sourceMember.Actor with { Session = otherSession } } }).IsFrom(completedView),
                        "generation相同也不能替换原admission的Owner或Session引用，来源不按角色快照全记录相等判断");
                }
                finally { otherSession.End(); }
            }
            That(ReferenceEquals(receipt.Commit.Plan, frozen) && receipt.Commit.MailIds.IsEmpty && receipt.Commit.Character?.Inventory.Items.Count(item => item.Core.ItemId == talisman) == 12 &&
                Scalar("SELECT count(*) FROM mailbox_attachments") is 0L &&
                Scalar("SELECT count(*) FROM mailbox_messages WHERE expires_at IS NULL") is 0L,
                "原计划恢复后十二件护石完整入包，旧Session按实际资产补装且不发邮件");
            string committed = Assets();
            var duplicate = reopened.CommitEvildomWarReward(owner, frozen);
            That(duplicate.Duplicate && duplicate.MailIds.SequenceEqual(receipt.Commit.MailIds) && Assets() == committed,
                "重建仓储后仍返回原邮件，不重抽或重发");
            var changed = frozen.Reward with { Items = [new(2, talisman, 13)] };
            Reject<InvalidDataException>(() => reopened.CommitEvildomWarReward(owner,
                frozen with { Reward = changed, Items = policy.Materialize(changed, frozen.Completion.Created) }), "同战役更改冻结奖励拒绝");
            Sql("UPDATE mailbox_messages SET state=3");
            That(reopened.CommitEvildomWarReward(owner, frozen).Duplicate && Assets() == committed,
                "删除邮件状态不能绕过独立回执再发奖");
            session.ConfirmEvildomWarRewardPublished(receipt);
            That(!session.ShouldPublishEvildomWarReward(receipt), "结算通知成功发布后不重复弹窗");
            using var replacement = owners.Acquire(owner.Account, () => { });
            Reject<InvalidOperationException>(() => reopened.CommitEvildomWarReward(owner, frozen), "旧generation不能发奖");
            That(!session.CanPublishEvildomWarReward(receipt), "接管后旧奖励通知失效");
            That(teamRow.IsFrom(completedView), "接管只使旧接收者失效，不抹掉原成员已提交的历史奖励事实");
            session.End();
            reopened.Delete(replacement, reopened.LoadDeletionTarget(replacement, 0));
            That(Scalar("SELECT count(*) FROM character_evildom_war_rewards") is 0L, "真实删角清理独立奖励回执及邮件资产");
        }
        finally { session.End(); }
        Console.WriteLine($"PASS evildom war reward transactions {Count - before}");

        void Sql(string sql) { using var db = Open(); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
        object? Scalar(string sql) { using var db = Open(); using var command = db.CreateCommand(); command.CommandText = sql; return command.ExecuteScalar(); }
        SqliteConnection Open() { var db = new SqliteConnection("Data Source=" + path + ";Pooling=False"); db.Open(); return db; }
    }
}
