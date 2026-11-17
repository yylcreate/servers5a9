using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    ClearRewardDelivery GrantClearRewardInTransaction(SqliteConnection db, SqliteTransaction tx,
        AccountOwners.Lease owner, ushort characterId, IReadOnlyList<InventoryItem> items,
        string source, string title, long created)
    {
        var recipient = FindMailRecipientById(db, tx, characterId);
        if (recipient is null || recipient.Account != owner.Account)
            throw new InvalidOperationException("通关奖励角色不属于当前账号");
        var current = Require(db, tx, owner.Account, recipient.Name);
        var planned = InventoryRewardGrantService.PlanPreMaterializedRewards(current, items,
            rewardItems ?? throw new InvalidOperationException("通关奖励缺少显式装配的物品目录"),
            DateTimeOffset.FromUnixTimeSeconds(created));
        // 溢出沿原业务来源键投递，不能同时触发通用库存溢出邮件。
        var direct = new InventoryPlan(planned.Before, planned.After, planned.Reason);
        var character = CommitInventoryInTransaction(db, tx, owner, current, direct);
        var mails = ImmutableArray.CreateBuilder<uint>();
        foreach (var batch in planned.OverflowItems.Chunk(10))
        {
            var delivery = new MailboxDelivery(source + ":overflow:" + mails.Count, recipient,
                title, "背包空间不足，未放入的通关奖励已保存，请领取附件。", 0, [..batch], created);
            var (error, id) = DeliverMailInTransaction(db, tx, delivery);
            if (error != MailboxError.None || id == 0) throw new InvalidOperationException("通关奖励溢出投递失败: " + error);
            mails.Add(id);
        }
        return new(character, direct, mails.ToImmutable());
    }
}
