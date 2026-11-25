using DfoServer.Game.Accounts;
using DfoServer.Game.Auction;
using DfoServer.Game.Characters;
using DfoServer.Game.Mailbox;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 金额下调只发生在完整列表重载之前；无变化保持只读，普通邮件不参与。
    public void RebalanceAuctionGoldMails(AccountOwners.Lease owner, Character expected, int chunkLimit, long now) => owner.Execute<bool>(() =>
    {
        if (chunkLimit < 1) throw new InvalidDataException("本金分封上限无效");
        using var db = database.Open();
        RequireMailOwner(db, null, owner, expected.Id);
        using var command = db.CreateCommand();
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$limit", chunkLimit);
        command.Parameters.AddWithValue("$characterRevision", expected.Revision);
        command.Parameters.AddWithValue("$level", expected.Level);
        command.Parameters.AddWithValue("$carry", expected.Inventory.GoldCarryLimit);
        void RequireCurrent()
        {
            command.CommandText = """
                SELECT 1 FROM characters WHERE id=$id AND account=$account AND revision=$characterRevision
                  AND level=$level AND gold_carry_limit=$carry
                """;
            if (command.ExecuteScalar() is null) throw new InvalidOperationException("本金分封角色快照已变化");
        }
        const string candidates = """
            SELECT active_mail_id FROM auction_gold_deliveries
            WHERE recipient_id=$id AND recipient_account=$account AND pending_gold>$limit
            ORDER BY source_key
            """;
        using (var read = db.BeginRead())
        {
            command.Transaction = read;
            command.CommandText = candidates + " LIMIT 1";
            bool needed = command.ExecuteScalar() is not null;
            if (needed) RequireCurrent();
            read.Commit();
            if (!needed) return false;
        }
        using var write = db.BeginWrite("CharacterRepository.RebalanceAuctionGoldMails");
        using var tx = write.Transaction;
        command.Transaction = tx;
        RequireCurrent();
        command.CommandText = candidates;
        var ids = new List<uint>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(checked((uint)reader.GetInt64(0)));
        foreach (uint id in ids)
        {
            var mail = ReadMail(db, tx, expected.Id, id) ?? throw new InvalidOperationException("本金分封邮件不存在");
            var source = mail.GoldSource ?? throw new InvalidOperationException("本金分封来源不存在");
            if (!mail.Available(now) || !mail.System || mail.Expires is not null || !mail.Attachments.IsEmpty ||
                source.Pending != mail.Gold || source.Pending <= chunkLimit)
                throw new InvalidOperationException("本金分封邮件或来源已变化");
            long remaining = checked(source.Remaining + source.Pending - chunkLimit);
            command.Parameters.AddWithValue("$mail", id);
            command.Parameters.AddWithValue("$mailRevision", mail.Revision);
            command.Parameters.AddWithValue("$sourceRevision", source.Revision);
            command.Parameters.AddWithValue("$key", source.Key);
            command.Parameters.AddWithValue("$pending", source.Pending);
            command.Parameters.AddWithValue("$remaining", remaining);
            command.Parameters.AddWithValue("$body", GoldContinuationText(source.Total, checked((uint)chunkLimit), remaining, mail.Text));
            command.CommandText = """
                UPDATE mailbox_messages SET gold=$limit,body=$body,revision=revision+1
                WHERE mail_id=$mail AND recipient_id=$id AND recipient_account=$account AND revision=$mailRevision AND gold=$pending
                """;
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("本金分封邮件版本冲突");
            command.CommandText = """
                UPDATE auction_gold_deliveries SET pending_gold=$limit,remaining_gold=$remaining,revision=revision+1
                WHERE source_key=$key AND active_mail_id=$mail AND recipient_id=$id AND recipient_account=$account
                  AND revision=$sourceRevision AND pending_gold=$pending
                """;
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("本金分封来源版本冲突");
            AuditMail(db, tx, id, owner.Account, expected.Id, owner.Generation, "gold-rebalance", now,
                new { source.Key, Before = source.Pending, Pending = chunkLimit, Remaining = remaining });
            foreach (string name in new[] { "$mail", "$mailRevision", "$sourceRevision", "$key", "$pending", "$remaining", "$body" })
                command.Parameters.RemoveAt(name);
        }
        tx.Commit();
        return true;
    });

    static (MailboxError Error, uint MailId) DeliverAuctionCustody(SqliteConnection db, SqliteTransaction tx,
        AuctionCustodyMail mail, MailboxRecipient recipient)
    {
        if (mail.PrincipalGold == 0)
            return DeliverMailInTransaction(db, tx, new(mail.Key, recipient, mail.SenderName, mail.Text,
                mail.Gold, mail.Items, mail.Created, mail.Expires));
        if (mail.PrincipalGold is < 1 or > int.MaxValue || mail.PrincipalChunkLimit < 1 || mail.Gold != 0 ||
            !mail.Items.IsEmpty || mail.Expires is not null || mail.RecipientCharacterId != recipient.Id)
            throw new InvalidDataException("本金投递的来源形状不合法");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$key", mail.Key);
        command.CommandText = """
            SELECT d.recipient_id,d.recipient_account,d.total_gold,m.mail_id
            FROM auction_gold_deliveries d JOIN mailbox_messages m ON m.delivery_key=d.source_key
            WHERE d.source_key=$key
            """;
        using (var reader = command.ExecuteReader())
            if (reader.Read())
            {
                if (reader.GetInt64(0) != recipient.Id || reader.GetString(1) != recipient.Account || reader.GetInt64(2) != mail.PrincipalGold)
                    throw new InvalidOperationException("本金来源重放的资产或收件人变化");
                return (MailboxError.None, checked((uint)reader.GetInt64(3)));
            }
        uint gold = checked((uint)Math.Min(mail.PrincipalGold, mail.PrincipalChunkLimit));
        long remaining = mail.PrincipalGold - gold;
        var result = DeliverMailInTransaction(db, tx, new(mail.Key, recipient, mail.SenderName,
            GoldContinuationText(mail.PrincipalGold, gold, remaining, mail.Text), gold, [], mail.Created));
        if (result.Error != MailboxError.None) return result;
        command.CommandText = """
            INSERT INTO auction_gold_deliveries(source_key,recipient_id,recipient_account,total_gold,pending_gold,remaining_gold,active_mail_id)
            VALUES($key,$id,$account,$total,$pending,$remaining,$mail)
            """;
        command.Parameters.AddWithValue("$id", recipient.Id);
        command.Parameters.AddWithValue("$account", recipient.Account);
        command.Parameters.AddWithValue("$total", mail.PrincipalGold);
        command.Parameters.AddWithValue("$pending", gold);
        command.Parameters.AddWithValue("$remaining", remaining);
        command.Parameters.AddWithValue("$mail", result.MailId);
        command.ExecuteNonQuery();
        return result;
    }

    // 固定到期正文沿当前封传递；旧本金说明仍随本封金额重算，不把旧汇总数字永久保留。
    static string GoldContinuationText(long total, uint current, long remaining, string previousText) =>
        previousText.StartsWith(AuctionCustodyMail.ExpiryTitle, StringComparison.Ordinal) ? previousText :
            $"金币寄售：本来源合计 {total} 金币，本封 {current}，待续发 {remaining}。领取本封后自动续发下一封。";

    static AuctionGoldMailSource? ReadAuctionGoldSource(SqliteConnection db, SqliteTransaction tx, uint mailId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT source_key,revision,total_gold,claimed_gold,pending_gold,remaining_gold
            FROM auction_gold_deliveries WHERE active_mail_id=$mail
            """;
        command.Parameters.AddWithValue("$mail", mailId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5)) : null;
    }

    // 仅原批次实际成功领取的本金封进入这里；新封不会进入本次冻结前缀。
    static bool ContinueAuctionGold(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        ushort characterId, MailboxEntry mail, int chunkLimit, long now)
    {
        if (mail.GoldSource is not { } source) return false;
        if (source != ReadAuctionGoldSource(db, tx, mail.Id) || source.Pending != mail.Gold || mail.Gold == 0 ||
            mail.RecipientId != characterId || !mail.Attachments.IsEmpty || !mail.System || mail.Expires is not null || chunkLimit < 1)
            throw new InvalidOperationException("本金领取来源或当前封已变化");
        long claimed = checked(source.Claimed + mail.Gold);
        uint nextGold = checked((uint)Math.Min(source.Remaining, chunkLimit));
        long remaining = source.Remaining - nextGold;
        uint? nextMail = null;
        if (nextGold > 0)
        {
            var recipient = FindMailRecipientById(db, tx, characterId) ?? throw new InvalidOperationException("本金续封角色不存在");
            string key = source.Key + ":gold:" + claimed.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var result = DeliverMailInTransaction(db, tx, new(key, recipient, mail.SenderName,
                GoldContinuationText(source.Total, nextGold, remaining, mail.Text), nextGold, [], now));
            if (result.Error != MailboxError.None) throw new InvalidOperationException("本金续封投递失败：" + result.Error);
            nextMail = result.MailId;
        }
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE auction_gold_deliveries SET claimed_gold=$claimed,pending_gold=$pending,remaining_gold=$remaining,
              active_mail_id=$next,revision=revision+1 WHERE source_key=$key AND active_mail_id=$old AND revision=$revision
              AND recipient_id=$id AND recipient_account=$account
            """;
        command.Parameters.AddWithValue("$claimed", claimed);
        command.Parameters.AddWithValue("$pending", nextGold);
        command.Parameters.AddWithValue("$remaining", remaining);
        command.Parameters.AddWithValue("$next", (object?)nextMail ?? DBNull.Value);
        command.Parameters.AddWithValue("$key", source.Key);
        command.Parameters.AddWithValue("$old", mail.Id);
        command.Parameters.AddWithValue("$revision", source.Revision);
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$account", owner.Account);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("本金续封版本冲突");
        AuditMail(db, tx, mail.Id, owner.Account, characterId, owner.Generation, "gold-continue", now,
            new { source.Key, Claimed = claimed, Pending = nextGold, Remaining = remaining, NextMail = nextMail });
        return nextMail is not null;
    }

    static void VoidAuctionGold(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        ushort characterId, MailboxEntry mail, long now)
    {
        if (mail.GoldSource is not { } source) return;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE auction_gold_deliveries SET voided_gold=voided_gold+pending_gold+remaining_gold,
              pending_gold=0,remaining_gold=0,active_mail_id=NULL,revision=revision+1
            WHERE source_key=$key AND active_mail_id=$mail AND revision=$revision
              AND recipient_id=$id AND recipient_account=$account
            """;
        command.Parameters.AddWithValue("$key", source.Key);
        command.Parameters.AddWithValue("$mail", mail.Id);
        command.Parameters.AddWithValue("$revision", source.Revision);
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$account", owner.Account);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("本金强制销毁来源变化");
        AuditMail(db, tx, mail.Id, owner.Account, characterId, owner.Generation, "gold-void", now,
            new { source.Key, VoidedGold = source.Pending + source.Remaining });
    }
}
