using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static ImmutableSortedSet<int> ReadEpicCollection(SqliteConnection db, string account, SqliteTransaction? transaction)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT item_id FROM account_epic_collection WHERE account=$account ORDER BY item_id";
        command.Parameters.AddWithValue("$account", account);
        using var reader = command.ExecuteReader();
        var entries = ImmutableSortedSet.CreateBuilder<int>();
        while (reader.Read())
            entries.Add(reader.GetInt32(0));
        return entries.ToImmutable();
    }

    InventorySnapshot RecordEpicAcquisitions(SqliteConnection db, SqliteTransaction transaction, string account,
        InventoryPlan plan, InventorySnapshot result, IEnumerable<InventoryItem> written)
    {
        if (epicCollection is null)
            return result;
        var acquired = written.Where(item => (item.Position.List is InventoryListType.Main or InventoryListType.Equipment or
                InventoryListType.PersonalCargo or InventoryListType.AccountCargo) &&
                item.Core.Kind == ItemKind.Equipment && !item.Core.IsRental &&
                plan.BeforeIndex.FindUid(item.Uid)?.Core.ItemId != item.Core.ItemId)
            .Select(item => epicCollection.Resolve(item.Core.ItemId))
            .Where(id => id != 0 && !result.EpicCollection.Contains(id))
            .Distinct().ToArray();
        if (acquired.Length == 0)
            return result;

        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO account_epic_collection(account,item_id)
            VALUES($account,$item) ON CONFLICT(account,item_id) DO NOTHING
            """;
        command.Parameters.AddWithValue("$account", account);
        var itemParameter = command.Parameters.Add("$item", SqliteType.Integer);
        foreach (int id in acquired)
        {
            itemParameter.Value = id;
            command.ExecuteNonQuery();
        }
        return result with { EpicCollection = result.EpicCollection.Union(acquired) };
    }

    internal int BackfillEpicCollection()
    {
        if (epicCollection is null)
            return 0;
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.BackfillEpicCollection");
        using var tx = write.Transaction;
        using var audit = db.CreateCommand();
        audit.Transaction = tx;
        string openingKey = "epic_collection_opening_v2:" + epicCollection.OpeningRevision;
        audit.CommandText = "SELECT value FROM schema_metadata WHERE key=$opening";
        audit.Parameters.AddWithValue("$opening", openingKey);
        if (audit.ExecuteScalar() is not null)
            return 0;
        audit.Parameters.Clear();

        // 历史日志只有槽差量。只采纳已核实的取得动作，保留已离包及已删角色的记录。
        audit.CommandText = """
            SELECT account,item_id_after,created_at
            FROM inventory_audit_log a
            WHERE list_type=$main AND item_kind_after=$equipment AND item_uid_after>0
                AND (item_uid_before IS NOT item_uid_after OR item_id_before IS NOT item_id_after)
                AND NOT EXISTS (
                    SELECT 1 FROM character_inventory_items owned
                    WHERE owned.item_uid=a.item_uid_after AND owned.account=a.account
                        AND coalesce(json_extract(owned.item_core,'$.IsRental'),0)<>0
                )
                AND action_name IN (
                    'reward_grant','reward_grant_core','dungeon_direct_pickup','dungeon_card_reward',
                    'raid_reward','clear_reward','special_dungeon_clear_reward','boss_rush_reward',
                    'altar_clear_reward','grief_tower_reward','despair_clear_reward','operation_hope_reward',
                    'mail_claim','auction_buy','npc_shop_buy','cash_shop_buy','secret_shop_buy',
                    'recipe_craft','epic_production_complete','epic_book_craft','reward_epic_exchange',
                    'epic_piece_shop_exchange','epic_exchange','quest_complete','booster_open','lottery_open',
                    'battle_pass_reward','expedition_claim','monster_mock_battle_reward','privilege_login_reward'
                )
            ORDER BY audit_id
            """;
        audit.Parameters.AddWithValue("$main", (int)InventoryListType.Main);
        audit.Parameters.AddWithValue("$equipment", (int)ItemKind.Equipment);
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO account_epic_collection(account,item_id,acquired_at)
            VALUES($account,$item,$acquired) ON CONFLICT(account,item_id) DO NOTHING
            """;
        var account = insert.Parameters.Add("$account", SqliteType.Text);
        var item = insert.Parameters.Add("$item", SqliteType.Integer);
        var acquired = insert.Parameters.Add("$acquired", SqliteType.Text);
        int added = 0;
        using (var rows = audit.ExecuteReader())
            while (rows.Read())
            {
                int id = epicCollection.Resolve(rows.GetInt32(1));
                if (id == 0)
                    continue;
                account.Value = rows.GetString(0);
                item.Value = id;
                acquired.Value = rows.GetString(2);
                added += insert.ExecuteNonQuery();
            }
        audit.Parameters.Clear();
        audit.CommandText = "INSERT INTO schema_metadata(key,value) VALUES($opening,'complete')";
        audit.Parameters.AddWithValue("$opening", openingKey);
        audit.ExecuteNonQuery();
        tx.Commit();
        return added;
    }

    internal int BackfillEpicOwnedCollection()
    {
        if (epicCollection is null)
            return 0;
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.BackfillEpicOwnedCollection");
        using var tx = write.Transaction;
        using var warehouse = db.CreateCommand();
        warehouse.Transaction = tx;
        string openingKey = "epic_collection_owned_opening_v2:" + epicCollection.OpeningRevision;
        warehouse.CommandText = "SELECT value FROM schema_metadata WHERE key=$opening";
        warehouse.Parameters.AddWithValue("$opening", openingKey);
        if (warehouse.ExecuteScalar() is not null)
            return 0;
        warehouse.Parameters.Clear();

        // 所有真实持有槽位证明现存归属。账号仓用 NULL 角色归属，仍按槽位账号登记。
        warehouse.CommandText = """
            SELECT s.account,json_extract(i.item_core,'$.ItemId')
            FROM character_inventory_slots s
            JOIN character_inventory_items i ON i.item_uid=s.item_uid AND i.account=s.account
                AND i.character_id IS s.character_id
            WHERE s.list_type IN ($main,$equipmentList,$personal,$account)
                AND json_extract(i.item_core,'$.Kind')=$equipment
                AND coalesce(json_extract(i.item_core,'$.IsRental'),0)=0
            """;
        warehouse.Parameters.AddWithValue("$personal", (int)InventoryListType.PersonalCargo);
        warehouse.Parameters.AddWithValue("$account", (int)InventoryListType.AccountCargo);
        warehouse.Parameters.AddWithValue("$main", (int)InventoryListType.Main);
        warehouse.Parameters.AddWithValue("$equipmentList", (int)InventoryListType.Equipment);
        warehouse.Parameters.AddWithValue("$equipment", (int)ItemKind.Equipment);
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO account_epic_collection(account,item_id)
            VALUES($account,$item) ON CONFLICT(account,item_id) DO NOTHING
            """;
        var account = insert.Parameters.Add("$account", SqliteType.Text);
        var item = insert.Parameters.Add("$item", SqliteType.Integer);
        int added = 0;
        using (var rows = warehouse.ExecuteReader())
            while (rows.Read())
            {
                int id = epicCollection.Resolve(rows.GetInt32(1));
                if (id == 0)
                    continue;
                account.Value = rows.GetString(0);
                item.Value = id;
                added += insert.ExecuteNonQuery();
            }
        warehouse.Parameters.Clear();
        warehouse.CommandText = "INSERT INTO schema_metadata(key,value) VALUES($opening,'complete')";
        warehouse.Parameters.AddWithValue("$opening", openingKey);
        warehouse.ExecuteNonQuery();
        tx.Commit();
        return added;
    }

    internal (int Returned, int Accounts) ReturnLegacyCollectBoxes(ItemCatalog items, DateTimeOffset now)
    {
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ReturnLegacyCollectBoxes");
        using var tx = write.Transaction;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT account,character_id,box_index,slot_index,item_id
            FROM character_collectbox_slots ORDER BY account,character_id,box_index,slot_index
            """;
        var slots = new List<(string Account, ushort Character, byte Box, ushort Slot, int Item)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                slots.Add((reader.GetString(0), checked((ushort)reader.GetInt32(1)), checked((byte)reader.GetInt32(2)),
                    checked((ushort)reader.GetInt32(3)), reader.GetInt32(4)));

        foreach (var slot in slots)
        {
            var recipient = FindMailRecipientById(db, tx, slot.Character);
            if (recipient is null || recipient.Account != slot.Account)
                throw new InvalidDataException("旧收集箱宝珠归属无效");
            var template = items.Get(slot.Item);
            var core = InventoryRewardGrantService.Create(template, 1, now, shopExpiration: true);
            if (!core.IsStackable)
                throw new InvalidDataException("旧收集箱返还的物品不是堆叠宝珠: " + slot.Item);
            var asset = new InventoryItem(0, new(InventoryListType.Main, 0), core);
            // 信件与清槽一起提交。每次退役使用独立键，旧模式恢复后再存的实物仍可正常返还。
            string key = FormattableString.Invariant($"epic-collection-retire:{slot.Character}:{slot.Box}:{slot.Slot}:{Guid.NewGuid():N}");
            var delivery = new MailboxDelivery(key, recipient, "收集箱", "旧收集箱返还", 0, [asset], now.ToUnixTimeSeconds());
            var (error, mailId) = DeliverMailInTransaction(db, tx, delivery);
            if (error != MailboxError.None || mailId == 0)
                throw new InvalidOperationException("旧收集箱宝珠返还失败: " + error);
        }
        command.CommandText = """
            DELETE FROM character_collectbox_slots;
            DELETE FROM character_collectbox_expirations;
            DELETE FROM character_collectbox_state;
            """;
        command.ExecuteNonQuery();
        tx.Commit();
        return (slots.Count, slots.Select(slot => slot.Account).Distinct(StringComparer.Ordinal).Count());
    }
}
