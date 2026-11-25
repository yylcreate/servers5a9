using DfoServer.Game.Events;
using DfoServer.GameWorld.Items;
using PvfLib;
using DfoServer.Infrastructure;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Strongway2019;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class Strongway2019RewardTests
{
    internal static void EventResources(PvfArchive pvf, ItemResources resources)
    {
        var document = new PvfTokenDocument(pvf.ReadTokens("event/agitwarspecevent.evt"), pvf.ResolveString);
        var specs = document.Sections.Single(section => section.Name == "spec event").Children.Where(section => section.Name == "spec").ToArray();
        That(specs.Length == 5, "真实活动资源恢复五项任务，不沿用无相冥渊三项");
        for (byte id = 0; id < 5; id++)
        {
            var fields = specs[id].Children;
            That(fields.Single(row => row.Name == "id").Values.Single().Value == id &&
                fields.Single(row => row.Name == "goal count").Values.Single().Value == Strongway2019EventService.Goal(id) &&
                fields.Single(row => row.Name == "reward item").Values.Select(token => token.Value)
                    .SequenceEqual(new[] { Strongway2019EventService.Reward(id), 1 }), "五档条件与真实礼盒资源对应");
            That(resources.Boosters.Get(Strongway2019EventService.Reward(id)).Available, "真实活动礼盒具备可用开盒消费者");
        }
        string ui = pvf.ReadText("ui/event/20190613_strongway/main.xui");
        That(ui.Contains("VECTOR:520, 510", StringComparison.Ordinal) && !ui.Contains("10309748", StringComparison.Ordinal) &&
            new[] { "490012735", "490012736", "490012737" }.All(value => ui.Contains(value, StringComparison.Ordinal)),
            "原生五档窗口使用真实礼盒图标与鼠标提示，移除旧版奖励编号");
    }
    internal static void EventClaims()
    {
        int before = Count;
        using var f = new Fixture();
        var at = DateTimeOffset.Parse("2026-11-04T08:00:00+08:00");
        var events = new ServerEventService(new ServerEventRepository(new(f.Path)));
        events.Override(312, true);
        var empty = f.Repository.ReadStrongway2019Event(f.Owner, at);
        That(empty.Rows.Length == 5 && empty.Rows.All(row => row.Progress == 0 && !row.Claimed), "新账号五档活动状态为空");
        Strongway2019EventPlan Plan(byte id, Strongway2019EventState? state = null) => new(at, state ?? f.Repository.ReadStrongway2019Event(f.Owner, at), id,
            new InventoryItem(0, new(InventoryListType.Main, 0), new(Strongway2019EventService.Reward(id), ItemKind.Material, 1)));
        var character = f.Repository.LoadCharacter(f.Owner, f.First.Slot);
        That(f.Repository.ClaimStrongway2019Event(f.Owner, character, Plan(0)).MailId == 0, "未达标不发奖");
        for (int i = 0; i < 3; i++)
        {
            var clear = f.Clear(i == 1 ? f.Second.Slot : f.First.Slot, 5359, 490012735, at);
            f.Repository.FreezeStrongway2019Completions([(f.Owner, clear)]);
        }
        for (int i = 0; i < 5; i++)
        {
            var clear = f.Clear(f.First.Slot, 5363, 490012736, at);
            f.Repository.FreezeStrongway2019Completions([(f.Owner, clear)]);
        }
        var exit = f.Match(f.First.Slot, at, exit: true, single: true);
        f.Repository.FreezeStrongway2019Completions([(f.Owner, exit)]);
        That(f.Repository.ReadStrongway2019Event(f.Owner, at).Rows[3].Progress == 0, "对手退出的胜场没有真实完成时间，不冒充匹配通关");
        for (int i = 0; i < 5; i++)
        {
            var clear = f.Match(f.First.Slot, at, single: true);
            f.Repository.FreezeStrongway2019Completions([(f.Owner, clear)]);
        }
        var state = f.Repository.ReadStrongway2019Event(f.Owner, at);
        That(state.Rows.Select(row => row.Progress).SequenceEqual(new ushort[] { 1, 3, 5, 5, 1 }), "真实完成事实跨角色累计五档，超过日周发奖额度也计进度");
        var wire = Strongway2019EventPackets.State(state);
        That(wire.SequenceEqual(new byte[] { 5, 0, 0, 1, 0, 1, 0, 3, 0, 2, 0, 5, 0, 3, 0, 5, 0, 4, 0, 1, 0 }), "1304按原生字宽完整同步五项");
        character = f.Repository.LoadCharacter(f.Owner, f.First.Slot);
        var stalePlan = Plan(0);
        events.Override(312, false);
        That(f.Repository.ClaimStrongway2019Event(f.Owner, character, stalePlan).MailId == 0, "准备后GM关闭活动，提交复验拒绝");
        events.Override(312, true);
        That(f.Repository.ClaimStrongway2019Event(f.Owner, character, stalePlan).MailId == 0, "关闭后重新开启也不能提交旧revision计划");
        var plan = Plan(0);
        f.Sql("CREATE TRIGGER strongway_event_fail BEFORE INSERT ON account_strongway2019_event_claims BEGIN SELECT RAISE(ABORT,'event rollback'); END");
        string snapshot = f.Snapshot();
        Reject<SqliteException>(() => f.Repository.ClaimStrongway2019Event(f.Owner, character, plan), "领奖账本失败连同完整邮件回滚");
        That(f.Snapshot() == snapshot && f.Scalar("SELECT count(*) FROM account_strongway2019_event_claims") is 0L, "失败无邮件、附件和已领残留");
        f.Sql("DROP TRIGGER strongway_event_fail");
        foreach (byte id in new byte[] { 0, 1, 2, 3, 4 })
        {
            var result = f.Repository.ClaimStrongway2019Event(f.Owner, character, Plan(id));
            That(result.MailId > 0 && result.State.Rows[id].Claimed, "达标每档完整投递礼盒并保存资格");
            That(f.Repository.ClaimStrongway2019Event(f.Owner, character, Plan(id)).MailId == 0, "重复领取不重复发奖");
        }
        var second = f.Repository.LoadCharacter(f.Owner, f.Second.Slot);
        var reopened = new CharacterRepository(f.Path, rewardItems: f.Items);
        That(reopened.ReadStrongway2019Event(f.Owner, at).Rows.All(row => row.Claimed) &&
            reopened.ClaimStrongway2019Event(f.Owner, second, Plan(0)).MailId == 0, "仓储重建与同账号换角色保留已领");
        var next = reopened.ReadStrongway2019Event(f.Owner, at.AddDays(7));
        That(next.Rows.Take(2).All(row => row.Progress == 0 && !row.Claimed) && next.Rows.Skip(2).All(row => row.Claimed), "周三六点只重置前两档，三档累计资格保持");
        f.Sql("UPDATE character_strongway2019_statistics SET elapsed_ms=420001 WHERE mode=3 AND elapsed_ms IS NOT NULL");
        That(reopened.ReadStrongway2019Event(f.Owner, at).Rows[4].Progress == 0, "超过七分钟不达成限时任务");
        f.Sql("UPDATE character_strongway2019_statistics SET elapsed_ms=420000 WHERE mode=3 AND elapsed_ms IS NOT NULL");
        That(reopened.ReadStrongway2019Event(f.Owner, at).Rows[4].Progress == 1, "七分钟整边界有效");
        f.Repository.Delete(f.Owner, f.Repository.LoadDeletionTarget(f.Owner, f.First.Slot));
        That(reopened.ReadStrongway2019Event(f.Owner, at).Rows.All(row => row.Claimed) &&
            reopened.ClaimStrongway2019Event(f.Owner, second, Plan(0)).MailId == 0, "删除领奖角色仍保留账号资格，其他角色不能重领");
        f.Sql("DROP TABLE account_strongway2019_event_claims; PRAGMA user_version=214");
        _ = new CharacterRepository(f.Path, rewardItems: f.Items);
        That(f.Scalar("PRAGMA user_version") is long upgradedVersion && upgradedVersion == SqliteMigrations.CurrentVersion &&
            f.Scalar("SELECT count(*) FROM account_strongway2019_event_claims") is 0L,
            "214升级新增空领奖表，不更改既有通关和资产");
        Console.WriteLine($"PASS {Count - before} 强者之路五档活动任务与账号领奖原子性断言");
    }
}
