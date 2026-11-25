using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Strongway2019;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IStrongway2019EventStore
{
    public Strongway2019EventState ReadStrongway2019Event(AccountOwners.Lease owner, DateTimeOffset at) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = db.BeginRead();
        return ReadStrongway2019Event(db, tx, owner.Account, at);
    });

    static Strongway2019EventState ReadStrongway2019Event(SqliteConnection db, SqliteTransaction tx, string account, DateTimeOffset at)
    {
        int week = Strongway2019RewardPeriod.At(at).Week;
        var schedule = ServerEventRepository.Read(db, tx, ServerEventService.Strongway2019Id);
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT count(DISTINCT CASE WHEN c.week=$week AND s.mode=0 THEN c.instance_id END),
              count(DISTINCT CASE WHEN s.mode=2 THEN c.instance_id END),
              count(DISTINCT CASE WHEN s.mode=3 THEN c.instance_id END),
              count(DISTINCT CASE WHEN s.mode=3 AND s.elapsed_ms<=420000 THEN c.instance_id END)
            FROM character_strongway2019_completions c
            JOIN character_strongway2019_statistics s ON s.account=c.account AND s.character_id=c.character_id AND s.instance_id=c.instance_id
            WHERE c.account=$account AND s.elapsed_ms IS NOT NULL AND c.created_at<=$at
            """;
        query.Parameters.AddWithValue("$account", account);
        query.Parameters.AddWithValue("$week", week);
        query.Parameters.AddWithValue("$at", at.ToUnixTimeSeconds());
        long[] progress;
        using (var reader = query.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidDataException("强者之路活动统计缺失");
            progress = [reader.GetInt64(0), reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)];
        }
        query.CommandText = "SELECT spec_id FROM account_strongway2019_event_claims WHERE account=$account AND period=CASE WHEN spec_id<2 THEN $week ELSE 0 END";
        var claimed = new bool[5];
        using (var reader = query.ExecuteReader())
            while (reader.Read()) claimed[reader.GetInt32(0)] = true;
        return new(week, schedule.Revision, schedule.IsActive(at), Enumerable.Range(0, 5).Select(id =>
            new Strongway2019EventRow((byte)id, (ushort)Math.Min(progress[id], Strongway2019EventService.Goal((byte)id)), claimed[id])).ToImmutableArray());
    }

    public Strongway2019EventCommit ClaimStrongway2019Event(AccountOwners.Lease owner, Character expected,
        Strongway2019EventPlan plan) => owner.Execute(() =>
    {
        if (plan.Id >= 5 || plan.Item.Uid != 0 || plan.Item.Core.ItemId != Strongway2019EventService.Reward(plan.Id) ||
            plan.Item.Core.Count != 1 || plan.Item.IsExpired(plan.At.ToUnixTimeSeconds()))
            throw new InvalidDataException("强者之路活动奖励计划无效");
        plan.Item.ValidateDetails(allocating: true);
        using var db = database.Open();
        using var write = db.BeginWrite("Strongway2019.EventClaim");
        using var tx = write.Transaction;
        RequireWeeklyAttendanceCharacter(db, tx, owner, expected);
        var state = ReadStrongway2019Event(db, tx, owner.Account, plan.At);
        if (!state.Active || state.Week != plan.State.Week || state.Revision != plan.State.Revision ||
            state.Rows[plan.Id].Claimed || state.Rows[plan.Id].Progress < Strongway2019EventService.Goal(plan.Id))
            return new Strongway2019EventCommit(state, 0);
        int period = plan.Id < 2 ? state.Week : 0;
        var delivery = new MailboxDelivery($"strongway312:{owner.Account}:{plan.Id}:{period}",
            new(expected.Id, owner.Account, expected.Name, expected.Job, expected.GrowType, expected.Level),
            "强者之路活动奖励", "挑战任务已完成，请查收强者之路奖励礼盒。", 0, [plan.Item], plan.At.ToUnixTimeSeconds());
        var (error, mail) = DeliverMailInTransaction(db, tx, delivery);
        if (error != MailboxError.None) throw new InvalidOperationException("强者之路活动邮件投递失败: " + error);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO account_strongway2019_event_claims(account,spec_id,period,character_id,claimed_at,mail_id) VALUES($account,$id,$period,$character,$at,$mail)";
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$id", plan.Id);
        command.Parameters.AddWithValue("$period", period);
        command.Parameters.AddWithValue("$character", expected.Id);
        command.Parameters.AddWithValue("$at", plan.At.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$mail", mail);
        command.ExecuteNonQuery();
        var result = ReadStrongway2019Event(db, tx, owner.Account, plan.At);
        tx.Commit();
        return new Strongway2019EventCommit(result, mail);
    });
}
