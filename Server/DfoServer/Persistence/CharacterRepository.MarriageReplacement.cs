using DfoServer.Game.Accounts;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Marriage;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public MarriageRecord CommitMarriageReplacement(IReadOnlyList<MarriageReplacementActor> actors, MarriageRecord before,
        MarriageRecord after, IReadOnlyList<MailboxDelivery> mail)
    {
        if (actors.Count != 3 || actors.Select(row => row.Character.Id).Distinct().Count() != 3 ||
            !before.IsMember(after.FirstId) || before.IsMember(after.SecondId) ||
            !actors.Select(row => row.Character.Id).ToHashSet().SetEquals(new[] { before.FirstId, before.SecondId, after.SecondId }) ||
            after.State != MarriageWeddingRules.Married || after.Wedding is not null || after.MarriedAt != after.CreatedAt)
            throw new InvalidDataException("更换伴侣的原双方、新对象或关系计划无效");
        var ended = MarriageReplacementRules.End(before, after.CreatedAt);
        var members = actors.GroupBy(row => row.Owner.Account, StringComparer.Ordinal)
            .Select(group => (group.First().Owner, group.First().Character.Id)).ToArray();
        if (actors.Any(actor => !ReferenceEquals(actor.Owner, members.Single(row => row.Owner.Account == actor.Owner.Account).Owner)))
            throw new InvalidDataException("同账号参与角色必须复用原owner");
        return AccountOwners.Lease.ExecuteGroup(members, () =>
        {
            using var db = database.Open();
            using var write = db.BeginWrite("CharacterRepository.CommitMarriageReplacement");
            using var tx = write.Transaction;
            foreach (var actor in actors)
            {
                var current = Require(db, tx, actor.Owner.Account, actor.Character.Name);
                ValidateMarriageActor(current, actor.Character);
                if (current.Revision != actor.Character.Revision)
                    throw new InvalidOperationException("参与角色的存档版本已变化，请重新读取");
            }
            if (ReadMarriage(db, tx, after.SecondId) is not null)
                throw new InvalidOperationException("新对象已有有效婚姻关系，本次未修改");
            // 两次关系CAS、有效成员索引及退款同一提交；晚期失败恢复原婚姻。
            SaveMarriageInTransaction(db, tx, before, ended.Record);
            SaveMarriageInTransaction(db, tx, null, after);
            WriteMarriageMail(db, tx, mail);
            tx.Commit();
            return after;
        });
    }
}
