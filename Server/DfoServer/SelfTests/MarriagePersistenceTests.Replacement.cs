using System.Collections.Immutable;
using DfoServer.Development;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Marriage;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class MarriagePersistenceTests
{
    public static void RunReplacementCore()
    {
        ReplacementRefusals();
        foreach (bool sameAccount in new[] { false, true })
        {
            using var f = new Fixture();
            var targetOwner = sameAccount ? f.FirstOwner : f.GuestOwner;
            var target = sameAccount ? f.Create(targetOwner, "NewPartner", 2) : f.Guest;
            var before = MarriageDirectRules.Create(Guid.NewGuid(), 901, f.First.Id, f.Second.Id, false, true, 1000);
            f.Repository.CommitDirectMarriage(f.FirstOwner, f.SecondOwner, f.First, f.Second, before);
            var after = MarriageDirectRules.Create(Guid.NewGuid(), 902, f.First.Id, target.Id, false, true, 2000);
            MarriageReplacementActor[] actors = [new(f.FirstOwner, f.ReadFirst()), new(f.SecondOwner, f.ReadSecond()),
                new(targetOwner, f.Repository.LoadCharacter(targetOwner, target.Slot))];
            f.Sql($"CREATE TRIGGER reject_new_partner BEFORE INSERT ON marriage_active_members WHEN NEW.character_id={target.Id} BEGIN SELECT RAISE(ABORT,'replacement member rollback'); END");
            Reject<SqliteException>(() => f.Repository.CommitMarriageReplacement(actors, before, after, []), "新关系晚段失败回滚原关系解除");
            That(f.Repository.FindMarriage(f.First.Id)?.Id == before.Id && f.Repository.FindMarriage(f.Second.Id)?.Id == before.Id &&
                f.Repository.FindMarriage(target.Id) is null && f.Count("marriage_records") == 1 && f.Count("marriage_active_members") == 2,
                "同账号与跨账号替换失败均不留下单边关系");
            f.Sql("DROP TRIGGER reject_new_partner");
            f.Sql("CREATE TRIGGER reject_replace_mail BEFORE INSERT ON mailbox_messages BEGIN SELECT RAISE(ABORT,'replacement refund rollback'); END");
            Reject<SqliteException>(() => f.Repository.CommitMarriageReplacement(actors, before, after, [f.Delivery("replace", f.Second)]),
                "退款末段失败回滚两次关系CAS及索引");
            That(f.Repository.FindMarriage(f.Second.Id)?.Id == before.Id && f.Count("marriage_records") == 1 && f.Count("mailbox_messages") == 0,
                "失败退款不遗失原婚姻且不残留邮件");
            f.Sql("DROP TRIGGER reject_replace_mail");
            var committed = f.Repository.CommitMarriageReplacement(actors, before, after, []);
            That(committed.Id == after.Id && f.Repository.FindMarriage(f.First.Id)?.Id == after.Id &&
                f.Repository.FindMarriage(target.Id)?.Id == after.Id && f.Repository.FindMarriage(f.Second.Id) is null &&
                f.Repository.FindMarriage(before.Id) is { State: 0, Revision: 2, EndedAt: 2000 },
                "替换原子建立新双方、释放原伴侣并保留历史");
            That(f.ReadFirst().Revision == f.First.Revision && f.ReadSecond().Revision == f.Second.Revision &&
                f.ReadFirst().Inventory.Gold == 1000 && f.ReadSecond().Inventory.Gold == 1000,
                "GM关系替换不伪造资产扣费或角色版本");
            Reject<InvalidOperationException>(() => f.Repository.CommitMarriageReplacement(actors, before, after, []), "迟到替换请求不能重放或再解除新关系");
        }
        using (var f = new Fixture())
        {
            var before = MarriageDirectRules.Create(Guid.NewGuid(), 903, f.First.Id, f.Second.Id, false, true, 1000);
            f.Repository.CommitDirectMarriage(f.FirstOwner, f.SecondOwner, f.First, f.Second, before);
            var after = MarriageDirectRules.Create(Guid.NewGuid(), 904, f.First.Id, f.Guest.Id, false, true, 2000);
            MarriageReplacementActor[] actors = [new(f.FirstOwner, f.ReadFirst()), new(f.SecondOwner, f.ReadSecond()), new(f.GuestOwner, f.ReadGuest())];
            using var replacement = f.Owners.Acquire(f.SecondOwner.Account, static () => { });
            Reject<InvalidOperationException>(() => f.Repository.CommitMarriageReplacement(actors, before, after, []), "原伴侣旧owner不得提交组合事务");
            That(f.Repository.FindMarriage(f.First.Id)?.Id == before.Id && f.Count("marriage_records") == 1, "旧owner拒绝保持原关系");
            foreach (var blocked in new[] {
                before with { Furniture = ImmutableDictionary<ushort, MarriageFurnitureStack>.Empty.Add(1, new(10002693, 1)) },
                before with { Storage = ImmutableDictionary<ushort, MarriageFurnitureStack>.Empty.Add(1, new(10002693, 1)) },
                before with { Tree = new() { Seed = 1 } },
                before with { Members = before.Members.SetItem(f.First.Id, new() { CapsulesOwned = 1 }) },
                before with { Members = before.Members.SetItem(f.Second.Id, new() { CapsulesPending = 1 }) } })
                Reject<InvalidOperationException>(() => MarriageReplacementRules.End(blocked, 2000), "共享及待领资产明确拒绝，不借原生清空冒充结清");
        }
    }

    static void ReplacementRefusals()
    {
        using var f = new Fixture();
        var before = MarriageDirectRules.Create(Guid.NewGuid(), 906, f.First.Id, f.Second.Id, false, true, 1000);
        f.Repository.CommitDirectMarriage(f.FirstOwner, f.SecondOwner, f.First, f.Second, before);
        var after = MarriageDirectRules.Create(Guid.NewGuid(), 907, f.First.Id, f.Guest.Id, false, true, 2000);
        MarriageReplacementActor[] Actors() => [new(f.FirstOwner, f.ReadFirst()), new(f.SecondOwner, f.ReadSecond()), new(f.GuestOwner, f.ReadGuest())];
        var stale = Actors();
        f.Sql($"UPDATE characters SET revision=revision+1 WHERE id={f.Guest.Id}");
        Reject<InvalidOperationException>(() => f.Repository.CommitMarriageReplacement(stale, before, after, []), "新对象角色revision变化整次拒绝");
        var other = f.Create(f.GuestOwner, "OtherBride", 1);
        var targetRelationship = MarriageDirectRules.Create(Guid.NewGuid(), 908, f.Guest.Id, other.Id, true, false, 1000);
        f.Repository.CommitDirectMarriage(f.GuestOwner, f.GuestOwner, f.ReadGuest(), other, targetRelationship);
        Reject<InvalidOperationException>(() => f.Repository.CommitMarriageReplacement(Actors(), before, after, []), "已有婚姻的新对象拒绝，不拆其关系");
        That(f.Repository.FindMarriage(f.First.Id)?.Id == before.Id && f.Repository.FindMarriage(f.Guest.Id)?.Id == targetRelationship.Id &&
            f.Count("marriage_records") == 2 && f.Count("marriage_active_members") == 4, "拒绝保留两边全部原关系和索引");
    }

    public static void RunReplacementResources(DevelopmentCatalog catalog)
    {
        foreach (bool sameAccount in new[] { false, true })
        {
            using var f = new Fixture();
            var target = sameAccount ? f.Create(f.FirstOwner, "NewPartner", 2) : f.Guest;
            string targetAccount = sameAccount ? f.FirstOwner.Account : f.GuestOwner.Account;
            var before = MarriageDirectRules.Create(Guid.NewGuid(), 905, f.First.Id, f.Second.Id, false, true, 1000);
            f.Repository.CommitDirectMarriage(f.FirstOwner, f.SecondOwner, f.First, f.Second, before);
            string line = $"account {f.FirstOwner.Account} marriage-replace {f.First.Name} {targetAccount} {target.Name} {f.First.Id} {f.First.Revision} {before.Id:N} {before.Revision} {target.Id} {target.Revision}";
            string Answer(string command) => DevelopmentGm.Answer(command, "unused", f.Repository, f.Owners, static _ => null, catalog: catalog);
            That(DevelopmentRequest.Parse(line, "unused").Writes && !DevelopmentRequest.Parse($"account {f.FirstOwner.Account} benefit-status {f.First.Name}", "unused").Writes,
                "替换为写操作而福利查询为只读");
            That(Answer(line).StartsWith("ERR ", StringComparison.Ordinal), "真实替换命令拒绝已有owner，不踢线");
            f.FirstOwner.Dispose(); f.SecondOwner.Dispose(); f.GuestOwner.Dispose();
            using (var busy = f.Owners.Acquire(f.SecondOwner.Account, static () => { }))
                That(Answer(line).StartsWith("ERR ", StringComparison.Ordinal) && f.Repository.FindMarriage(f.First.Id)?.Id == before.Id,
                    "原伴侣在线或忙时，真实命令不修改任何一方");
            var withStorage = before with { Revision = 2, Storage = ImmutableDictionary<ushort, MarriageFurnitureStack>.Empty.Add(0, new(10002693, 1)) };
            f.Repository.CommitMarriageSettlement(before, withStorage);
            string withAssets = line.Replace($"{before.Id:N} 1 ", $"{before.Id:N} 2 ", StringComparison.Ordinal);
            That(Answer(withAssets).StartsWith("ERR ", StringComparison.Ordinal) && f.Repository.FindMarriage(f.First.Id)?.Storage.Count == 1 &&
                f.Repository.FindMarriage(f.Second.Id)?.Id == before.Id && f.Repository.FindMarriage(target.Id) is null,
                "真实命令遇共享家具拒绝且没有提前解除或丢失资产");
            var cleared = withStorage with { Revision = 3, Storage = ImmutableDictionary<ushort, MarriageFurnitureStack>.Empty };
            f.Repository.CommitMarriageSettlement(withStorage, cleared);
            var reserved = cleared with { Revision = 4, State = MarriageWeddingRules.Reserved, Wedding = new()
            {
                Id = Guid.NewGuid(), State = 1, PayerId = f.Second.Id, PaidGold = 17,
                Gifts = [new() { Id = Guid.NewGuid(), CharacterId = target.Id, Name = target.Name, Gold = 23, SentAt = 1000 }]
            } };
            f.Repository.CommitMarriageSettlement(cleared, reserved);
            line = line.Replace($"{before.Id:N} 1 ", $"{before.Id:N} 4 ", StringComparison.Ordinal);
            string result = Answer(line);
            That(result.StartsWith("OK ", StringComparison.Ordinal) && f.Repository.FindMarriage(target.Id)?.Other(target.Id) == f.First.Id &&
                f.Repository.FindMarriage(f.Second.Id) is null, "真实资源性别、同账号组合owner和命令提交闭合: " + result);
            That(f.Count("mailbox_messages") == 2 && f.Repository.FindMarriage(before.Id)?.Wedding is { State: 3 } ended &&
                ended.Gifts.All(gift => gift.Settled), "原婚礼本金与未结礼金沿原退款键同事务托管，旧账标记结清");
            That(Answer(line).StartsWith("ERR ", StringComparison.Ordinal), "真实命令重放按原关系版本拒绝");
        }
    }
}
