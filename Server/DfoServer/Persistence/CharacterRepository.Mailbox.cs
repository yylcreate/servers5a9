using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public MailboxRecipient? FindMailRecipient(string name)
    {
        using var db = database.Open();
        return FindMailRecipient(db, null, name);
    }

    /// <summary>
    /// 收件人查询的列只有这一份：按**名字**（寄送 / 系统投递）与按**角色 id**（拍卖行一口价购买的托管行）
    /// 两条入口共用同一条 SELECT 与同一个读取器，避免两处列顺序漂移。
    /// </summary>
    const string RecipientColumns = "id,account,name,job,grow_type,level";

    static MailboxRecipient? FindMailRecipient(SqliteConnection db, SqliteTransaction? tx, string name) =>
        FindRecipient(db, tx, "name=$key", name);

    /// <summary>
    /// **在调用方的事务内**按角色 id 查收件人。拍卖行购买必须这样重查卖方角色行：
    /// 邮件表有指向 `characters(id,account)` 的外键，卖家是机器人（`seller_character_id IS NULL`）
    /// 或角色行已被删除时**不能插托管行** —— 先插再等约束报错会把整笔成交回滚。
    /// 查不到返回 null，由调用方按「机器人卖家 / 收件人缺失」跳过金币托管（成交照常）。
    /// </summary>
    internal static MailboxRecipient? FindMailRecipientById(SqliteConnection db, SqliteTransaction? tx, long characterId) =>
        FindRecipient(db, tx, "id=$key", characterId);

    static MailboxRecipient? FindRecipient(SqliteConnection db, SqliteTransaction? tx, string condition, object key)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT {RecipientColumns} FROM characters WHERE {condition}";
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(checked((ushort)reader.GetInt32(0)), reader.GetString(1), reader.GetString(2),
            checked((byte)reader.GetInt32(3)), checked((byte)reader.GetInt32(4)), checked((byte)reader.GetInt32(5))) : null;
    }

    static void RequireMailOwner(SqliteConnection db, SqliteTransaction? tx, AccountOwners.Lease owner, ushort characterId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT 1 FROM characters WHERE id=$id AND account=$account";
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$account", owner.Account);
        if (command.ExecuteScalar() is null)
            throw new InvalidOperationException("邮箱角色不属于当前账号");
    }

    public MailboxPage LoadMailbox(AccountOwners.Lease owner, ushort characterId, long now) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = db.BeginRead();
        RequireMailOwner(db, tx, owner, characterId);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$now", now);
        command.CommandText = """
            SELECT mail_id FROM mailbox_messages WHERE recipient_id=$id AND state>0
              AND (state=3 OR expires_at IS NULL OR expires_at>$now)
              AND (state=3 OR mail_id IN (
                SELECT mail_id FROM mailbox_messages WHERE recipient_id=$id AND state IN (1,2)
                  AND (expires_at IS NULL OR expires_at>$now) ORDER BY created_at,mail_id LIMIT 20))
            ORDER BY CASE WHEN state=3 THEN 1 ELSE 0 END,created_at DESC,mail_id DESC;
            """;
        var ids = new List<uint>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                ids.Add(checked((uint)reader.GetInt64(0)));
        var entries = ids.Select(id => ReadMail(db, tx, characterId, id)!).ToImmutableArray();
        command.CommandText = "SELECT count(*) FROM mailbox_messages WHERE recipient_id=$id AND state IN (1,2) AND (expires_at IS NULL OR expires_at>$now)";
        int total = checked((int)(long)command.ExecuteScalar()!);
        tx.Commit();
        return new MailboxPage(entries, total - entries.Count(entry => entry.State != 3));
    });

    public ImmutableArray<uint> PendingMailIds(AccountOwners.Lease owner, ushort characterId, long now) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = db.BeginRead();
        RequireMailOwner(db, tx, owner, characterId);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT m.mail_id " + PendingMailFilter + " ORDER BY m.created_at,m.mail_id";
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$now", now);
        var ids = ImmutableArray.CreateBuilder<uint>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(checked((uint)reader.GetInt64(0)));
        tx.Commit();
        return ids.ToImmutable();
    });

    const string PendingMailFilter = """
        FROM mailbox_messages m WHERE m.recipient_id=$id AND m.state>0
          AND (m.state=3 OR m.expires_at IS NULL OR m.expires_at>$now)
          AND (m.gold>0 OR EXISTS(SELECT 1 FROM mailbox_attachments a WHERE a.mail_id=m.mail_id AND a.claimed=0))
        """;

    static MailboxEntry? ReadMail(SqliteConnection db, SqliteTransaction tx, ushort characterId, uint id)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT mail_id,revision,recipient_id,sender_id,sender_name,body,gold,created_at,expires_at,state,system_mail,recipient_account
            FROM mailbox_messages WHERE mail_id=$mail AND recipient_id=$id;
            """;
        command.Parameters.AddWithValue("$mail", id);
        command.Parameters.AddWithValue("$id", characterId);
        MailboxEntry entry;
        string account;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
                return null;
            entry = new(checked((uint)reader.GetInt64(0)), reader.GetInt64(1), checked((ushort)reader.GetInt32(2)),
                checked((ushort)reader.GetInt32(3)), reader.GetString(4), reader.GetString(5), checked((uint)reader.GetInt64(6)),
                reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetInt64(8), checked((ushort)reader.GetInt32(9)), reader.GetInt32(10) != 0, []);
            account = reader.GetString(11);
        }
        command.CommandText = """
            SELECT m.attachment_id,i.item_uid,m.source_list,m.source_slot,i.item_core,a.detail,p.detail,
                   i.account,i.character_id,(SELECT count(*) FROM character_inventory_slots s WHERE s.item_uid=i.item_uid)+
                     (SELECT count(*) FROM character_title_book_slots b WHERE b.item_uid=i.item_uid)
            FROM mailbox_attachments m JOIN character_inventory_items i ON i.item_uid=m.item_uid
            LEFT JOIN inventory_avatar_details a ON a.item_uid=i.item_uid
            LEFT JOIN inventory_creature_details p ON p.item_uid=i.item_uid
            WHERE m.mail_id=$mail AND m.claimed=0 ORDER BY m.ordinal;
            """;
        var attachments = ImmutableArray.CreateBuilder<MailboxAttachment>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var core = JsonSerializer.Deserialize<ItemCore>(reader.GetString(4)) ?? throw new InvalidDataException("邮件核心缺失");
                var item = new InventoryItem(reader.GetInt64(1), new((InventoryListType)reader.GetInt32(2), checked((short)reader.GetInt32(3))), core)
                {
                    Avatar = reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<AvatarDetail>(reader.GetString(5)),
                    Creature = reader.IsDBNull(6) ? null : JsonSerializer.Deserialize<CreatureDetail>(reader.GetString(6))
                };
                core.Validate();
                item.ValidateDetails(false);
                if (reader.GetString(7) != account || reader.GetInt32(8) != characterId || reader.GetInt32(9) != 0)
                    throw new InvalidDataException("邮件附件所有权失配或同时存在真实库存槽位");
                attachments.Add(new(checked((uint)reader.GetInt64(0)), item));
            }
        return entry with { Attachments = attachments.ToImmutable(), GoldSource = ReadAuctionGoldSource(db, tx, id) };
    }

    public ImmutableArray<MailboxClaim> LoadMailClaims(AccountOwners.Lease owner, ushort characterId, ImmutableArray<uint> ids, long now, bool allPending = false) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = db.BeginRead();
        RequireMailOwner(db, tx, owner, characterId);
        var claims = ReadClaims(db, tx, characterId, ids, now, allPending);
        tx.Commit();
        return claims;
    });

    static ImmutableArray<MailboxClaim> ReadClaims(SqliteConnection db, SqliteTransaction tx, ushort characterId, ImmutableArray<uint> ids, long now, bool allPending = false)
    {
        ValidateMailIds(ids, allPending);
        var mails = new Dictionary<uint, MailboxEntry?>();
        var claims = ImmutableArray.CreateBuilder<MailboxClaim>();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT mail_id FROM mailbox_attachments WHERE attachment_id=$attachment AND claimed=0";
        var attachmentId = command.Parameters.Add("$attachment", SqliteType.Integer);
        foreach (uint id in ids)
        {
            uint mailId = id;
            bool attachment = (id & MailboxAttachment.ClaimFlag) != 0;
            if (attachment)
            {
                attachmentId.Value = id & ~MailboxAttachment.ClaimFlag;
                if (command.ExecuteScalar() is not long value)
                    continue;
                mailId = checked((uint)value);
            }
            if (!mails.TryGetValue(mailId, out var mail))
                mails.Add(mailId, mail = ReadMail(db, tx, characterId, mailId));
            if (mail?.Available(now) != true)
                continue;
            var item = attachment ? mail.Attachments.SingleOrDefault(item => item.ClaimId == id) : null;
            if (!attachment || item is not null)
                claims.Add(new(id, mail, item));
        }
        return claims.ToImmutable();
    }

    static void ValidateMailIds(ImmutableArray<uint> ids, bool allPending = false)
    {
        // 普通请求维持原100条上限；GM全部领取只放行服务端枚举的真实邮件号，不接受附件引用。
        if (ids.IsDefaultOrEmpty || !allPending && ids.Length > 100 || allPending && ids.Any(id => id >= MailboxAttachment.ClaimFlag) ||
            ids.Any(id => id == 0 || id >= 0x80000000 || id == MailboxAttachment.ClaimFlag) ||
            ids.Distinct().Count() != ids.Length)
            throw new InvalidDataException("邮件对象列表无效");
    }

    public MailboxResult SendMail(AccountOwners.Lease owner, Character expected, MailboxSendPlan plan) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.SendMail");
        using var tx = write.Transaction;
        if (plan.Attachments.Any(item => item.IsExpired(ObservedUnixSeconds(plan.Created))))
            return MailboxResult.Reject(MailboxError.ExpiredItem);
        var recipient = FindMailRecipient(db, tx, plan.Request.Recipient);
        if (recipient is null || recipient.Id != plan.Recipient.Id || recipient.Account != plan.Recipient.Account)
            return MailboxResult.Reject(MailboxError.RecipientMissing);
        if (plan.Request.Gold != 0 && recipient.Level != plan.Recipient.Level)
            return MailboxResult.Reject(MailboxError.InvalidState);
        if (plan.Request.Gold > 0)
        {
            using var counter = db.CreateCommand();
            counter.Transaction = tx;
            counter.Parameters.AddWithValue("$id", expected.Id);
            counter.Parameters.AddWithValue("$day", plan.Day);
            counter.CommandText = "SELECT amount FROM mailbox_sent_gold WHERE character_id=$id AND day=$day";
            long sent = counter.ExecuteScalar() as long? ?? 0;
            if (sent + plan.Request.Gold > MailboxService.DailyGoldLimit(expected.Level))
                return MailboxResult.Reject(MailboxError.DailyGoldLimit);
            counter.Parameters.AddWithValue("$amount", sent + plan.Request.Gold);
            counter.CommandText = """
                INSERT INTO mailbox_sent_gold(character_id,day,amount) VALUES($id,$day,$amount)
                ON CONFLICT(character_id) DO UPDATE SET day=excluded.day,amount=excluded.amount;
                """;
            counter.ExecuteNonQuery();
        }
        var retained = plan.Attachments.Where(item => item.Uid != 0).Select(item => item.Uid).ToHashSet();
        var character = CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory, retained);
        uint id = InsertMail(db, tx, plan.Recipient, expected.Id, expected.Name, plan.Request.Text, plan.Request.Gold,
            plan.Created, plan.Created + 15 * 86400, null, null);
        var held = ImmutableArray.CreateBuilder<InventoryItem>();
        for (int index = 0; index < plan.Attachments.Length; index++)
        {
            var item = plan.Attachments[index];
            long sourceUid;
            if (MailboxService.MaterialCurrency(item.Core.ItemId) is { } currency)
            {
                if (item.Uid != 0 || item.Position.List != InventoryListType.Main ||
                    ItemSlotBoundService.CurrencySlot(currency) != item.Position.Index)
                    throw new InvalidDataException("邮件钱包来源不合法");
                sourceUid = 0;
            }
            else
                sourceUid = (plan.Inventory.BeforeIndex.Find(item.Position) ?? throw new InvalidDataException("邮件源实例缺失")).Uid;
            item = HoldMailItem(db, tx, plan.Recipient, item, owner.Account, expected.Id);
            InsertMailAttachment(db, tx, id, index, sourceUid, item);
            held.Add(item);
        }
        AuditMail(db, tx, id, owner.Account, expected.Id, owner.Generation, "send", plan.Created,
            new { Gold = plan.Request.Gold, plan.Fee, Items = held.ToImmutable() });
        tx.Commit();
        return new(MailboxError.None, character, id) { Recipient = plan.Recipient };
    });

    public MailboxResult ClaimMail(AccountOwners.Lease owner, Character expected, MailboxClaimPlan plan) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ClaimMail");
        using var tx = write.Transaction;
        RequireMailOwner(db, tx, owner, expected.Id);
        var ids = plan.Claims.Select(claim => claim.ClaimId).ToImmutableArray();
        long now = Math.Max(plan.Now, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var current = ReadClaims(db, tx, expected.Id, ids, now, plan.AllPending);
        if (current.Length != plan.Claims.Length || current.Where((claim, index) =>
            claim.Mail.Revision != plan.Claims[index].Mail.Revision || claim.Mail.Gold != plan.Claims[index].Mail.Gold ||
            claim.Mail.GoldSource != plan.Claims[index].Mail.GoldSource ||
            !claim.Mail.Attachments.SequenceEqual(plan.Claims[index].Mail.Attachments)).Any())
            return MailboxResult.Reject(MailboxError.MailMissing);
        if (plan.Items.Any(item => item.IsExpired(now)))
            return MailboxResult.Reject(MailboxError.ExpiredItem);

        // 写入前读取原库存时，邮箱引用仍需存在；入包与分离引用一起提交。
        using var command = db.CreateCommand();
        command.Transaction = tx;
        var incoming = plan.Items.ToDictionary(item => item.Uid);
        var character = CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory, incoming: incoming);
        foreach (var item in plan.Items)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$uid", item.Uid);
            command.CommandText = "UPDATE mailbox_attachments SET claimed=1,item_uid=NULL WHERE item_uid=$uid AND claimed=0";
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("邮件附件领取失去资格");
        }
        var successes = plan.Results.Where(change => change.Error == MailboxError.None).ToLookup(change => change.MailId);
        bool continuedGold = false;
        foreach (var group in current.GroupBy(claim => claim.Mail.Id))
        {
            var mail = group.First().Mail;
            if (!successes.Contains(mail.Id))
                continue;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$mail", mail.Id);
            command.Parameters.AddWithValue("$revision", mail.Revision);
            command.Parameters.AddWithValue("$gold", plan.GoldMails.Contains(mail.Id) ? 0 : mail.Gold);
            command.CommandText = "UPDATE mailbox_messages SET gold=$gold,state=CASE WHEN state=3 THEN 3 ELSE 2 END,revision=revision+1 WHERE mail_id=$mail AND revision=$revision";
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("邮件领取版本已变化");
            if (plan.GoldMails.Contains(mail.Id))
                continuedGold |= ContinueAuctionGold(db, tx, owner, expected.Id, mail, plan.GoldChunkLimit, plan.Now);
            AuditMail(db, tx, mail.Id, owner.Account, expected.Id, owner.Generation, "claim", plan.Now,
                new { Claims = successes[mail.Id].Select(change => change.ClaimId).ToArray(), Gold = plan.GoldMails.Contains(mail.Id) ? mail.Gold : 0,
                    Items = mail.Attachments.Where(attachment => incoming.ContainsKey(attachment.Item.Uid)).Select(attachment => attachment.Item).ToArray() });
        }
        var retained = character.Inventory.Items.Select(item => item.Uid).ToHashSet();
        foreach (var item in plan.Items.Where(item => !retained.Contains(item.Uid)))
            DeleteHeldItem(db, tx, owner.Account, expected.Id, item.Uid);
        // 原成功附件已真实入包并完成原认领/审计；来源随本笔原事务一起提交。
        ApplyBattlePassUndefeatedSongMail(db, tx, owner.Account, expected.Id, plan, DateTimeOffset.FromUnixTimeSeconds(now));
        var continuedRecipient = continuedGold ? FindMailRecipientById(db, tx, expected.Id) : null;
        int? pendingCount = null;
        if (plan.IncludePendingCount)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", character.Id);
            command.Parameters.AddWithValue("$now", now);
            command.CommandText = "SELECT COUNT(*) " + PendingMailFilter;
            pendingCount = checked((int)(long)command.ExecuteScalar()!);
        }
        tx.Commit();
        return new(MailboxError.None, character) { Claimed = plan.Results,
            Recipient = continuedRecipient, PendingCount = pendingCount };
    });

    // force：仅供开发 GM 强制删除（state=0）。跳过「未领取资产」「已过期」两条常规限制，
    // 附件行不单独清理——与过期邮件同一语义，状态置删除后邮箱不再列出。
    public MailboxResult ChangeMailState(AccountOwners.Lease owner, ushort characterId, ImmutableArray<uint> ids, ushort state, long now, bool force = false) => owner.Execute(() =>
    {
        ValidateMailIds(ids);
        if (state is not (0 or 2 or 3) || ids.Any(id => id >= MailboxAttachment.ClaimFlag))
            return MailboxResult.Reject(MailboxError.InvalidRequest);
        using var db = database.Open();
        RequireMailOwner(db, null, owner, characterId);
        // 已读的重复请求保持只读，不为相同状态申请 writer。
        using (var read = db.BeginRead())
        {
            var entries = ids.Select(id => ReadMail(db, read, characterId, id)).ToArray();
            if (entries.All(mail => mail is not null && (state == 0 && mail.State == 0 || mail.Available(now) &&
                (state == 2 && mail.State is 2 or 3 || state == 3 && mail.State == 3))))
            {
                read.Commit();
                return new() { Changes = entries.Select(mail => new MailboxStateChange(mail!.Id, mail.State)).ToImmutableArray() };
            }
        }
        using var write = db.BeginWrite("CharacterRepository.ChangeMailState");
        using var tx = write.Transaction;
        var mails = ids.Select(id => ReadMail(db, tx, characterId, id)).ToArray();
        if (mails.Any(mail => mail is null || !(state == 0 && mail.State == 0) && !mail.Available(now) && !force))
            return MailboxResult.Reject(MailboxError.MailMissing);
        // 未领金币或任一未到期附件仍整批拒绝。全部未领附件都已到期且没有金币时允许删除，含保存状态。
        if (state == 0 && !force && mails.Any(mail => RetainsUnclaimedAssets(mail!, now)))
            return MailboxResult.Reject(MailboxError.UnclaimedAssets);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$id", characterId);
        if (state == 3)
        {
            command.CommandText = "SELECT count(*) FROM mailbox_messages WHERE recipient_id=$id AND state=3";
            if ((long)command.ExecuteScalar()! + mails.Count(mail => mail!.State != 3) > MailboxService.StorageLimit)
                return MailboxResult.Reject(MailboxError.StorageFull);
        }
        foreach (var mail in mails.OfType<MailboxEntry>())
        {
            ushort next = state == 2 && mail.State == 3 ? (ushort)3 : state;
            if (next == mail.State)
                continue;
            if (state == 0 && force) VoidAuctionGold(db, tx, owner, characterId, mail, now);
            bool voidExpired = state == 0 && !force && mail.Attachments.Length != 0;
            if (voidExpired)
                VoidExpiredMailAttachments(db, tx, owner.Account, characterId, mail, now);
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$mail", mail.Id);
            command.Parameters.AddWithValue("$state", next);
            command.CommandText = voidExpired
                ? "UPDATE mailbox_messages SET state=$state,gold=0,revision=revision+1 WHERE mail_id=$mail AND gold=0"
                : state == 0 && force && mail.GoldSource is not null
                ? "UPDATE mailbox_messages SET state=$state,gold=0,revision=revision+1 WHERE mail_id=$mail"
                : "UPDATE mailbox_messages SET state=$state,revision=revision+1 WHERE mail_id=$mail";
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException(voidExpired ? "过期附件邮件状态已变化" : "邮件状态已变化");
            if (voidExpired)
                AuditMail(db, tx, mail.Id, owner.Account, characterId, owner.Generation, "state", now,
                    new { Before = mail.State, After = next, Voided = mail.Attachments });
            else
                AuditMail(db, tx, mail.Id, owner.Account, characterId, owner.Generation, "state", now, new { Before = mail.State, After = next });
        }
        tx.Commit();
        return new() { Changes = mails.Select(mail => new MailboxStateChange(mail!.Id, state == 2 && mail.State == 3 ? (ushort)3 : state)).ToImmutableArray() };
    });

    static bool RetainsUnclaimedAssets(MailboxEntry mail, long now) =>
        mail.Gold != 0 || mail.Attachments.Any(attachment => !attachment.Item.IsExpired(now));

    /// <summary>
    /// 到期附件随普通删除作废：不入包。资格、托管实例和邮件状态在调用方事务里一起提交或一起回滚。
    /// </summary>
    static void VoidExpiredMailAttachments(SqliteConnection db, SqliteTransaction tx, string account, ushort characterId, MailboxEntry mail, long now)
    {
        if (mail.Gold != 0 || mail.Attachments.Length == 0 || mail.Attachments.Any(attachment => !attachment.Item.IsExpired(now)))
            throw new InvalidOperationException("只有全部到期且没有金币的附件可以随邮件作废");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$mail", mail.Id);
        command.CommandText = "UPDATE mailbox_attachments SET claimed=1,item_uid=NULL WHERE mail_id=$mail AND claimed=0";
        if (command.ExecuteNonQuery() != mail.Attachments.Length)
            throw new InvalidOperationException("过期邮件附件资格已变化");
        foreach (var attachment in mail.Attachments)
            DeleteHeldItem(db, tx, account, characterId, attachment.Item.Uid);
    }

    /// <summary>
    /// GM 强制删除：不检查未领取资产、不过滤过期，直接把邮件移出收件箱（state=0）。
    /// 附件按到期回收的同一条路径销毁：claimed=1 + item_uid=NULL + 删除 held 实例，
    /// 全程写 mailbox_audit_log（action=gm-delete），金币与附件在审计里可追溯。
    /// </summary>
    public MailboxResult ForceDeleteMails(AccountOwners.Lease owner, ushort characterId, ImmutableArray<uint> ids, long now) => owner.Execute(() =>
    {
        ValidateMailIds(ids);
        if (ids.Any(id => id >= MailboxAttachment.ClaimFlag))
            return MailboxResult.Reject(MailboxError.InvalidRequest);
        using var db = database.Open();
        RequireMailOwner(db, null, owner, characterId);
        using var write = db.BeginWrite("CharacterRepository.ForceDeleteMails");
        using var tx = write.Transaction;
        var mails = ids.Select(id => ReadMail(db, tx, characterId, id)).ToArray();
        if (mails.Any(mail => mail is null))
            return MailboxResult.Reject(MailboxError.MailMissing);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        foreach (var mail in mails.OfType<MailboxEntry>())
        {
            AuditMail(db, tx, mail.Id, owner.Account, characterId, owner.Generation, "gm-delete", now,
                new { mail.State, mail.Gold, mail.Attachments });
            VoidAuctionGold(db, tx, owner, characterId, mail, now);
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$mail", mail.Id);
            command.CommandText = "UPDATE mailbox_attachments SET claimed=1,item_uid=NULL WHERE mail_id=$mail AND claimed=0";
            command.ExecuteNonQuery();
            foreach (var attachment in mail.Attachments)
            {
                // held 实例按不变式必在且无槽位引用；历史脏数据缺行时跳过而不是整批回滚。
                try { DeleteHeldItem(db, tx, owner.Account, characterId, attachment.Item.Uid); }
                catch (InvalidOperationException) { }
            }
            command.CommandText = "UPDATE mailbox_messages SET state=0,gold=0,revision=revision+1 WHERE mail_id=$mail";
            command.ExecuteNonQuery();
        }
        tx.Commit();
        return new() { Changes = mails.Select(mail => new MailboxStateChange(mail!.Id, (ushort)0)).ToImmutableArray() };
    });

    public void ExpireMailbox(AccountOwners.Lease owner, ushort characterId, long now) => owner.Execute(() =>
    {
        using var db = database.Open();
        RequireMailOwner(db, null, owner, characterId);
        using var command = db.CreateCommand();
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$now", now);
        command.CommandText = "SELECT mail_id FROM mailbox_messages WHERE recipient_id=$id AND state IN (1,2) AND expires_at<=$now ORDER BY expires_at,mail_id LIMIT 200";
        var ids = new List<uint>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                ids.Add(checked((uint)reader.GetInt64(0)));
        if (ids.Count == 0)
            return true;
        using var write = db.BeginWrite("CharacterRepository.ExpireMailbox");
        using var tx = write.Transaction;
        command.Transaction = tx;
        foreach (uint id in ids)
        {
            var mail = ReadMail(db, tx, characterId, id);
            if (mail is null || mail.State is not (1 or 2) || mail.Expires > now || mail.Expires is null)
                continue;
            AuditMail(db, tx, id, owner.Account, characterId, owner.Generation, "expire", now, new { mail.Gold, mail.Attachments });
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$mail", id);
            command.CommandText = "UPDATE mailbox_attachments SET claimed=1,item_uid=NULL WHERE mail_id=$mail AND claimed=0";
            command.ExecuteNonQuery();
            foreach (var attachment in mail.Attachments)
                DeleteHeldItem(db, tx, owner.Account, characterId, attachment.Item.Uid);
            command.CommandText = "UPDATE mailbox_messages SET state=0,gold=0,revision=revision+1 WHERE mail_id=$mail";
            command.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    });

    public MailboxResult DeliverMail(MailboxDelivery delivery)
    {
        // 形状校验在开库之前（与既有行为一致）：非法请求不申请 writer、不开事务。
        if (!ValidDelivery(delivery))
            return MailboxResult.Reject(MailboxError.InvalidRequest);
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.DeliverMail");
        using var tx = write.Transaction;
        var (error, mailId) = DeliverMailInTransaction(db, tx, delivery);
        if (error != MailboxError.None)
            return MailboxResult.Reject(error);  // 未提交：using 释放事务即回滚，不留半封邮件
        tx.Commit();
        return new(MailboxError.None, MailId: mailId) { Recipient = delivery.Recipient };
    }

    /// <summary>
    /// 托管投递的**事务内**实现：与 <see cref="DeliverMail"/> 共用同一份 SQL、同一条幂等键规则与同一份校验，
    /// **不自己开连接、不申请 writer、不提交** —— 由调用方拥有事务。
    ///
    /// 为什么必须能这样复用：拍卖行一口价购买要把「买方扣款 + 挂牌置为已成交 + 两封托管邮件」放进
    /// **同一个外层事务**，而 <see cref="DeliverMail"/> 自己 `BeginTransaction`，在那个事务里再调它
    /// 会等自己的 writer 直到超时。跨账号资产不允许出现半成品，因此不另写第二份 INSERT。
    ///
    /// 幂等键命中时**只读**：内容不同直接抛异常（同一 key 不可能有两种资产），内容相同返回既有邮件 id。
    /// </summary>
    internal static (MailboxError Error, uint MailId) DeliverMailInTransaction(SqliteConnection db, SqliteTransaction tx, MailboxDelivery delivery)
    {
        if (!ValidDelivery(delivery))
            return (MailboxError.InvalidRequest, 0);
        // 幂等键比对用的内容串由 `MailDeliveryContent` 统一产出（字段与顺序与既有行完全一致）。
        string content = MailDeliveryContent(delivery);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$key", delivery.Key);
        command.CommandText = "SELECT mail_id,delivery_content FROM mailbox_messages WHERE delivery_key=$key";
        using (var reader = command.ExecuteReader())
            if (reader.Read())
            {
                if (reader.GetString(1) != content)
                    throw new InvalidOperationException("同一系统邮件 key 的资产或接收者已变化");
                return (MailboxError.None, checked((uint)reader.GetInt64(0)));
            }
        // 按角色 id 重查收件人：查不到就返回 RecipientMissing（购买路径据此跳过托管行，而不是让外键回滚整笔）。
        if (FindMailRecipientById(db, tx, delivery.Recipient.Id) != delivery.Recipient)
            return (MailboxError.RecipientMissing, 0);
        uint firstId = 0;
        foreach (var message in delivery.NativeMessages())
        {
            // 首封保存整批原始内容；分封保留稳定key和系统邮件约束，整批重试不再次创建后续邮件。
            uint id = InsertMail(db, tx, message.Recipient, 0, message.SenderName, message.Text, message.Gold,
                message.Created, message.Expires, message.Key, firstId == 0 ? content : MailDeliveryContent(message));
            if (firstId == 0) firstId = id;
            var held = ImmutableArray.CreateBuilder<InventoryItem>();
            for (int index = 0; index < message.Items.Length; index++)
            {
                var item = HoldMailItem(db, tx, message.Recipient, message.Items[index], message.Recipient.Account, message.Recipient.Id);
                InsertMailAttachment(db, tx, id, index, 0, item);
                held.Add(item);
            }
            AuditMail(db, tx, id, message.Recipient.Account, message.Recipient.Id, 0, "system", message.Created,
                new { delivery.Key, message.Gold, Items = held.ToImmutable() });
        }
        return (MailboxError.None, firstId);
    }

    /// <summary>
    /// 托管投递的形状校验（字段上限、物品核心与详情）。**非法核心会抛异常**（与既有 DeliverMail 一致）：
    /// 那是调用方给了坏物品，不是「请求非法」，不能静默当成一次被拒绝的投递。
    /// </summary>
    static bool ValidDelivery(MailboxDelivery delivery)
    {
        if (string.IsNullOrWhiteSpace(delivery.Key) || delivery.Key.Length > 128 || delivery.Items.IsDefault || delivery.Items.Length > 10 ||
            delivery.Items.Any(item => item.Uid != 0) || delivery.Gold > int.MaxValue || delivery.Created < 0 || delivery.Expires <= delivery.Created ||
            delivery.SenderName.Contains('\0') || CharacterName.Encoding.GetByteCount(delivery.SenderName) > 29 ||
            delivery.Text.Contains('\0') || CharacterName.Encoding.GetByteCount(delivery.Text) > 511)
            return false;
        foreach (var item in delivery.Items)
        {
            item.Core.Validate();
            item.ValidateDetails(true);
            if (CurrencyWallet.TokenKind(item.Core.ItemId).HasValue &&
                (item.Core.Kind != GameWorld.Items.ItemKind.Material || item.ExpireTime != 0)) return false;
        }
        return true;
    }

    static void WriteOverflowMail(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        Character character, InventoryPlan plan)
    {
        if (plan.OverflowItems.IsEmpty)
            return;
        var recipient = new MailboxRecipient(character.Id, owner.Account, character.Name,
            character.Job, character.GrowType, character.Level);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // 复用真实邮件及附件存储，参与库存事务；不另开连接、事务或平行暂存表。
        for (int offset = 0; offset < plan.OverflowItems.Length; offset += 10)
        {
            var items = plan.OverflowItems.Skip(offset).Take(10).ToImmutableArray();
            foreach (var item in items)
            {
                if (item.Uid != 0)
                    throw new InvalidDataException("溢出奖励必须是本次规划的新实例");
                item.Core.Validate();
                item.ValidateDetails(allocating: true);
            }
            string key = $"inventory-overflow:{character.Id}:{character.Revision + 1}:{offset / 10}";
            string content = JsonSerializer.Serialize(new { plan.Reason, Items = items });
            string sender = string.IsNullOrWhiteSpace(plan.OverflowMailSender) ? "奖励发放" : plan.OverflowMailSender;
            string text = string.IsNullOrWhiteSpace(plan.OverflowMailText) ? "背包空间不足，奖励已通过邮件发放。" : plan.OverflowMailText;
            uint id = InsertMail(db, tx, recipient, 0, sender, text, 0,
                now, null, key, content);
            var held = ImmutableArray.CreateBuilder<InventoryItem>(items.Length);
            for (int index = 0; index < items.Length; index++)
            {
                var item = HoldMailItem(db, tx, recipient, items[index], owner.Account, character.Id);
                InsertMailAttachment(db, tx, id, index, 0, item);
                held.Add(item);
            }
            AuditMail(db, tx, id, owner.Account, character.Id, owner.Generation, "inventory_overflow", now,
                new { Key = key, plan.Reason, Items = held.ToImmutable() });
        }
    }
    static string MailDeliveryContent(MailboxDelivery delivery) => JsonSerializer.Serialize(new
    {
        delivery.Recipient.Id, delivery.Recipient.Account, delivery.SenderName,
        delivery.Text, delivery.Gold, delivery.Expires, delivery.Items
    });

    static uint InsertMail(SqliteConnection db, SqliteTransaction tx, MailboxRecipient recipient, ushort senderId, string sender,
        string text, uint gold, long created, long? expires, string? key, string? content)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO mailbox_messages(recipient_id,recipient_account,sender_id,sender_name,body,gold,created_at,expires_at,system_mail,delivery_key,delivery_content)
            VALUES($id,$account,$senderId,$sender,$text,$gold,$created,$expires,$system,$key,$content) RETURNING mail_id;
            """;
        command.Parameters.AddWithValue("$id", recipient.Id);
        command.Parameters.AddWithValue("$account", recipient.Account);
        command.Parameters.AddWithValue("$senderId", senderId);
        command.Parameters.AddWithValue("$sender", sender);
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$gold", (long)gold);
        command.Parameters.AddWithValue("$created", created);
        command.Parameters.AddWithValue("$expires", (object?)expires ?? DBNull.Value);
        command.Parameters.AddWithValue("$system", key is null ? 0 : 1);
        command.Parameters.AddWithValue("$key", (object?)key ?? DBNull.Value);
        command.Parameters.AddWithValue("$content", (object?)content ?? DBNull.Value);
        return checked((uint)(long)command.ExecuteScalar()!);
    }

    static InventoryItem HoldMailItem(SqliteConnection db, SqliteTransaction tx, MailboxRecipient recipient,
        InventoryItem item, string sourceAccount, ushort sourceCharacter)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$id", recipient.Id);
        command.Parameters.AddWithValue("$account", recipient.Account);
        command.Parameters.AddWithValue("$core", JsonSerializer.Serialize(item.Core));
        if (item.Uid == 0)
        {
            command.CommandText = "INSERT INTO character_inventory_items(character_id,account,item_core) VALUES($id,$account,$core) RETURNING item_uid";
            item = item with { Uid = (long)command.ExecuteScalar()! };
            if (item.Avatar is not null || item.Creature is not null)
                item = item with { Core = item.Core with { Value = checked((int)item.Uid) } };
        }
        command.Parameters.AddWithValue("$uid", item.Uid);
        command.Parameters.AddWithValue("$sourceAccount", sourceAccount);
        command.Parameters.AddWithValue("$sourceCharacter", sourceCharacter);
        command.Parameters["$core"].Value = JsonSerializer.Serialize(item.Core);
        // 新建行的 owner 已是接收者；整件转移只允许原发送者拥有且已脱离真实槽位的 UID。
        command.CommandText = """
            UPDATE character_inventory_items SET character_id=$id,account=$account,item_core=$core,updated_at=CURRENT_TIMESTAMP
            WHERE item_uid=$uid AND ((account=$sourceAccount AND character_id=$sourceCharacter) OR
              (account=$account AND character_id=$id))
              AND NOT EXISTS(SELECT 1 FROM character_inventory_slots WHERE item_uid=$uid)
              AND NOT EXISTS(SELECT 1 FROM character_title_book_slots WHERE item_uid=$uid);
            """;
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("邮件转移实例失去所有权或仍位于库存");
        if (item.Avatar is not null)
        {
            command.Parameters.AddWithValue("$detail", JsonSerializer.Serialize(item.Avatar));
            command.CommandText = "INSERT INTO inventory_avatar_details(item_uid,detail) VALUES($uid,$detail) ON CONFLICT(item_uid) DO UPDATE SET detail=excluded.detail";
            command.ExecuteNonQuery();
        }
        if (item.Creature is not null)
        {
            command.Parameters.AddWithValue("$detail", JsonSerializer.Serialize(item.Creature));
            command.CommandText = "INSERT INTO inventory_creature_details(item_uid,detail) VALUES($uid,$detail) ON CONFLICT(item_uid) DO UPDATE SET detail=excluded.detail";
            command.ExecuteNonQuery();
        }
        return item;
    }

    static void InsertMailAttachment(SqliteConnection db, SqliteTransaction tx, uint id, int ordinal, long sourceUid, InventoryItem item)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO mailbox_attachments(mail_id,ordinal,item_uid,source_uid,source_list,source_slot) VALUES($mail,$ordinal,$uid,$source,$list,$slot)";
        command.Parameters.AddWithValue("$mail", id);
        command.Parameters.AddWithValue("$ordinal", ordinal);
        command.Parameters.AddWithValue("$uid", item.Uid);
        command.Parameters.AddWithValue("$source", sourceUid);
        command.Parameters.AddWithValue("$list", (byte)item.Position.List);
        command.Parameters.AddWithValue("$slot", item.Position.Index);
        command.ExecuteNonQuery();
    }

    static void DeleteHeldItem(SqliteConnection db, SqliteTransaction tx, string account, ushort characterId, long uid)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "DELETE FROM character_inventory_items WHERE item_uid=$uid AND account=$account AND character_id=$id AND NOT EXISTS(SELECT 1 FROM character_inventory_slots WHERE item_uid=$uid) AND NOT EXISTS(SELECT 1 FROM character_title_book_slots WHERE item_uid=$uid)";
        command.Parameters.AddWithValue("$uid", uid);
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$id", characterId);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("已领取或到期的邮件实例仍被库存引用");
    }

    static void AuditMail(SqliteConnection db, SqliteTransaction tx, uint mailId, string account, ushort id, long generation, string action, long now, object assets)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO mailbox_audit_log(mail_id,account,character_id,generation,action_name,created_at,assets) VALUES($mail,$account,$id,$generation,$action,$now,$assets)";
        command.Parameters.AddWithValue("$mail", mailId);
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$generation", generation);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$assets", JsonSerializer.Serialize(assets));
        command.ExecuteNonQuery();
    }
}
