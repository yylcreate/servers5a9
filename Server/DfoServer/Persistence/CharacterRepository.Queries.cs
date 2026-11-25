using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public CharacterRosterEntry[] ListRoster(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();
        // 延迟只读事务保证身份与外观属于同一数据库快照，不占用 writer。
        using var transaction = db.BeginRead();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$fiendwar_quest", CharacterRosterEntry.FiendWarEntryQuest);
        command.Parameters.AddWithValue("$anton_quest", CharacterRosterEntry.AntonEntryQuest);
        command.Parameters.AddWithValue("$luke_quest", CharacterRosterEntry.LukeEntryQuest);
        command.Parameters.AddWithValue("$prey_quest", CharacterRosterEntry.PreyEntryQuest);
        command.Parameters.AddWithValue("$beast_quest", BeastChannel.EntryQuest);
        // 选角前资格与完整角色同源：任务完成读 character_completed_quests（ReadProgress 的 CompletedQuests），公会读 guild_members。
        command.CommandText = """
            SELECT c.id,c.slot,c.name,c.job,c.grow_type,c.level,
                EXISTS(SELECT 1 FROM character_completed_quests q WHERE q.character_id=c.id AND q.quest_id=$fiendwar_quest),
                EXISTS(SELECT 1 FROM guild_members m WHERE m.character_id=c.id),
                EXISTS(SELECT 1 FROM character_completed_quests q WHERE q.character_id=c.id AND q.quest_id=$anton_quest),
                EXISTS(SELECT 1 FROM character_completed_quests q WHERE q.character_id=c.id AND q.quest_id=$luke_quest),
                EXISTS(SELECT 1 FROM character_completed_quests q WHERE q.character_id=c.id AND q.quest_id=$prey_quest),
                EXISTS(SELECT 1 FROM account_pvp_private_characters p WHERE p.character_id=c.id),c.clone_title_item_id,
                coalesce(json_extract(c.weapon_skin_state,'$.Selected'),0),
                EXISTS(SELECT 1 FROM character_rename_pending p WHERE p.character_id=c.id AND p.account=c.account),
                EXISTS(SELECT 1 FROM character_completed_quests q WHERE q.character_id=c.id AND q.quest_id=$beast_quest)
            FROM characters c WHERE c.account=$account ORDER BY c.slot
            """;
        var rows = new List<CharacterRosterEntry>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                byte level = checked((byte)reader.GetInt32(5));
                rows.Add(new(checked((ushort)reader.GetInt32(0)), checked((ushort)reader.GetInt32(1)), reader.GetString(2),
                    checked((byte)reader.GetInt32(3)), checked((byte)reader.GetInt32(4)), level, [],
                    FiendWarEligible: CharacterRosterEntry.IsFiendWarEligible(reader.GetInt64(6) != 0, reader.GetInt64(7) != 0),
                    AntonEligible: reader.GetInt64(8) != 0,
                    LukeEligible: reader.GetInt64(9) != 0,
                    PreyEligible: CharacterRosterEntry.IsPreyEligible(reader.GetInt64(10) != 0, level), IsPvpPrivate: reader.GetInt64(11)!=0, BeastEligible: BeastChannel.Eligible(level, reader.GetInt64(15)!=0))
                    { CloneTitleItemId = checked((uint)reader.GetInt64(12)), WeaponSkin = checked((int)reader.GetInt64(13)),
                        RenamePending = reader.GetInt64(14) != 0 });
            }
        if (rows.Count == 0)
            return [];
        // 从当前账号角色的穿戴槽索引取外观，避免先遍历账号全部库存。
        // CROSS JOIN 固定角色→穿戴槽→实例的顺序；每层仍校验账号与角色归属。
        command.CommandText = """
            SELECT i.item_uid,s.list_type,s.slot_index,i.item_core,a.detail,p.detail,i.character_id
            FROM characters c
            CROSS JOIN character_inventory_slots s ON s.character_id=c.id AND s.account=c.account
            CROSS JOIN character_inventory_items i ON i.item_uid=s.item_uid AND i.account=s.account AND i.character_id=s.character_id
            LEFT JOIN inventory_avatar_details a ON a.item_uid=i.item_uid
            LEFT JOIN inventory_creature_details p ON p.item_uid=i.item_uid
            WHERE c.account=$account AND s.list_type=3 ORDER BY c.slot,s.slot_index;
            """;
        var equipment = new Dictionary<ushort, ImmutableArray<InventoryItem>.Builder>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                ushort id = checked((ushort)reader.GetInt32(6));
                if (!equipment.TryGetValue(id, out var items))
                    equipment.Add(id, items = ImmutableArray.CreateBuilder<InventoryItem>());
                items.Add(ReadInventoryItem(reader));
            }
        return rows.Select(row =>
        {
            var items = equipment.TryGetValue(row.Id, out var builder) ? builder.ToImmutable() : [];
            new InventorySnapshot(items).Validate();
            return row with { Equipment = items };
        }).ToArray();
    });

    public Character LoadCharacter(AccountOwners.Lease owner, ushort slot) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var transaction = db.BeginRead();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM characters WHERE account=$account AND slot=$slot";
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$slot", slot);
        Character character;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
                throw new InvalidDataException("Slot not found");
            character = Read(reader);
        }
        return ReadProgress(db, character, transaction);
    });

    // 仅在一次完整列表读取中共享，不跨请求缓存账号余额、限购或仓库。
    sealed record AccountInventory(AccountWallet Wallet, AccountCargoState Cargo, EpicPieceBook Pieces,
        ImmutableArray<InventoryItem> Items, ImmutableArray<ShopPurchaseCount> Purchases, SkinStorageState Skins, ImmutableSortedSet<int> EpicCollection);

    static AccountInventory ReadAccountInventory(SqliteConnection db, string account, SqliteTransaction? transaction, bool includeItems = true,
        EpicPieceBook? reuseEpicPieces = null) =>
        new(ReadAccountWallet(db, account, transaction), ReadAccountCargo(db, account, transaction),
            ReadEpicPieces(db, account, transaction, reuseEpicPieces), includeItems ? ReadInventoryItems(db, account, null, transaction) : [],
            ReadShopPurchases(db, account, 0, transaction), ReadAccountSkins(db, account, transaction),
            ReadEpicCollection(db, account, transaction));
}
