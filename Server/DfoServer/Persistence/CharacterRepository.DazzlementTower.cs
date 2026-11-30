using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public DazzlementTowerState LoadDazzlementTower(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();
        return ReadDazzlementTower(db, null, owner.Account);
    });

    public DazzlementTowerProgress LoadDazzlementTowerProgress(AccountOwners.Lease owner, ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();
        return ReadDazzlementTowerProgress(db, null, owner.Account, characterId);
    });

    public (DazzlementTowerState State, DazzlementTowerProgress Progress) LoadDazzlementTowerSnapshot(
        AccountOwners.Lease owner, ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = db.BeginRead();
        var state = ReadDazzlementTower(db, tx, owner.Account);
        var progress = ReadDazzlementTowerProgress(db, tx, owner.Account, characterId);
        tx.Commit();
        return (state, progress);
    });

    static DazzlementTowerState ReadDazzlementTower(SqliteConnection db, SqliteTransaction? tx, string account)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT b.slot,b.week,b.character_id,b.last_entry_day,c.name,c.job
            FROM account_dazzlement_tower_bindings b LEFT JOIN characters c ON c.id=b.character_id AND c.account=b.account
            WHERE b.account=$account ORDER BY b.slot
            """;
        query.Parameters.AddWithValue("$account", account);
        using var reader = query.ExecuteReader();
        int week = 0;
        var bindings = ImmutableArray.CreateBuilder<DazzlementTowerBinding>();
        while (reader.Read())
        {
            if (week != 0 && week != reader.GetInt32(1)) throw new InvalidDataException("眩惑绑定周不一致");
            week = reader.GetInt32(1);
            if (!reader.IsDBNull(2) && reader.IsDBNull(4)) throw new InvalidDataException("眩惑绑定角色归属损坏");
            bindings.Add(new(reader.GetInt32(0), reader.IsDBNull(2) ? null : checked((ushort)reader.GetInt32(2)), reader.GetInt32(3),
                reader.IsDBNull(4) ? "" : reader.GetString(4), reader.IsDBNull(5) ? (byte)0 : checked((byte)reader.GetInt32(5))));
        }
        return new(week, bindings.ToImmutable());
    }

    static DazzlementTowerProgress ReadDazzlementTowerProgress(
        SqliteConnection db, SqliteTransaction? tx, string account, ushort characterId)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json
            FROM character_dazzlement_tower_progress
            WHERE character_id=$id AND account=$account
            """;
        query.Parameters.AddWithValue("$id", characterId);
        query.Parameters.AddWithValue("$account", account);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return DazzlementTowerProgress.Initial(0);
        int week = reader.GetInt32(0);
        byte clearedFloors = checked((byte)reader.GetInt32(1));
        int basicCount = reader.GetInt32(2);
        bool basicClaimed = reader.GetInt32(3) != 0;
        var slots = JsonSerializer.Deserialize<DazzlementSelectSlot[]>(reader.GetString(4))
            ?? throw new InvalidDataException("眩惑槽位 JSON 损坏");
        var stash = JsonSerializer.Deserialize<DazzlementStashEntry[]>(reader.GetString(5))
            ?? throw new InvalidDataException("眩惑储物箱 JSON 损坏");
        if (slots.Length != DazzlementTowerProgress.SelectableSlotCount)
            throw new InvalidDataException("眩惑槽位数量损坏");
        return new DazzlementTowerProgress(week, clearedFloors, basicCount, basicClaimed, [.. slots], [.. stash]);
    }

    static void WriteDazzlementTowerProgress(
        SqliteConnection db, SqliteTransaction tx, string account, ushort characterId, DazzlementTowerProgress progress)
    {
        var normalized = progress.Normalized();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$week", normalized.Week);
        command.Parameters.AddWithValue("$cleared", normalized.ClearedFloors);
        command.Parameters.AddWithValue("$basicCount", normalized.BasicRewardCount);
        command.Parameters.AddWithValue("$basicClaimed", normalized.BasicRewardClaimed ? 1 : 0);
        command.Parameters.AddWithValue("$slots", JsonSerializer.Serialize(normalized.Slots));
        command.Parameters.AddWithValue("$stash", JsonSerializer.Serialize(normalized.Stash));
        command.CommandText = """
            INSERT INTO character_dazzlement_tower_progress(
              character_id,account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json)
            VALUES($id,$account,$week,$cleared,$basicCount,$basicClaimed,$slots,$stash)
            ON CONFLICT(character_id) DO UPDATE SET
              account=excluded.account,
              week=excluded.week,
              cleared_floors=excluded.cleared_floors,
              basic_reward_count=excluded.basic_reward_count,
              basic_reward_claimed=excluded.basic_reward_claimed,
              slots_json=excluded.slots_json,
              stash_json=excluded.stash_json
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑角色进度写入失败");
    }

    static void AdmitDazzlementTower(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        Character expected, DungeonEntryCharge charge)
    {
        if (charge.Dazzlement is not { } admission) return;
        if (admission.Week <= 0 || admission.Day < 0 || charge.Identity.QuestId != 0)
            throw new InvalidDataException("眩惑绑定需要正式入场及有效周期");
        var state = ReadDazzlementTower(db, tx, owner.Account);
        if (state.Rejection(expected.Id, admission) is { } reason) throw new InvalidOperationException(reason);
        var progress = ReadDazzlementTowerProgress(db, tx, owner.Account, expected.Id);
        if (charge.DazzlementCatalog is { } catalog)
        {
            if (progress.EntryRejection(admission, catalog) is { } progressReason)
                throw new InvalidOperationException(progressReason);
        }
        else if (progress.Week > admission.Week)
            throw new InvalidOperationException("dazzlement-period-rollback");
        else if (progress.Week != 0 && progress.Week < admission.Week && progress.HasUnclaimedUnlockedReward)
            throw new InvalidOperationException("dazzlement-unclaimed-weekly-reward");
        var effectiveProgress = progress.ForPeriod(admission.Week);
        if (progress != effectiveProgress)
            WriteDazzlementTowerProgress(db, tx, owner.Account, expected.Id, effectiveProgress);

        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$week", admission.Week);
        if (state.Week != admission.Week)
        {
            // 只在本账号首次新周入场时回收旧名单；删角留下的空槽本周仍占用名额。
            command.CommandText = "DELETE FROM account_dazzlement_tower_bindings WHERE account=$account AND week<$week";
            command.ExecuteNonQuery();
        }
        int slot = state.Week == admission.Week
            ? state.Bindings.SingleOrDefault(row => row.CharacterId == expected.Id)?.Slot ?? state.Bindings.Length + 1 : 1;
        command.Parameters.AddWithValue("$slot", slot);
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$day", admission.Day);
        command.CommandText = """
            INSERT INTO account_dazzlement_tower_bindings(account,slot,week,character_id,last_entry_day)
            VALUES($account,$slot,$week,$id,$day)
            ON CONFLICT(account,slot) DO UPDATE SET last_entry_day=excluded.last_entry_day
            WHERE account_dazzlement_tower_bindings.week=excluded.week
              AND account_dazzlement_tower_bindings.character_id=excluded.character_id
              AND account_dazzlement_tower_bindings.last_entry_day<excluded.last_entry_day
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("眩惑绑定或当日资格已变化");
    }

    static string DazzlementDropsJson(DazzlementFloorClear clear) =>
        JsonSerializer.Serialize(clear.StashDrops.Select(row => new DazzlementStashEntry(row.ItemId, row.Count)));

    static void ReadDazzlementClear(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        PreparedDungeonSettlement prepared)
    {
        if (prepared.Dazzlement is not { } clear) return;
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.Parameters.AddWithValue("$id", prepared.Fact.Identity.CharacterId);
        query.Parameters.AddWithValue("$instance", prepared.Fact.Identity.InstanceId.ToString("N"));
        query.CommandText = """
            SELECT account,event_id,task_attempt,week,game_day,floor,dungeon_id,basic_reward_count,unlocked_slot,drops_json
            FROM character_dazzlement_tower_clears
            WHERE character_id=$id AND instance_id=$instance
            """;
        using var reader = query.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != owner.Account ||
            reader.GetString(1) != prepared.EventId.ToString("N") ||
            reader.GetInt64(2) != prepared.Fact.Identity.TaskAttempt ||
            reader.GetInt32(3) != clear.Admission.Week ||
            reader.GetInt32(4) != clear.Admission.Day ||
            reader.GetInt32(5) != clear.ClearedFloor ||
            reader.GetInt32(6) != clear.DungeonId ||
            reader.GetInt32(7) != clear.BasicRewardCount ||
            reader.GetInt32(8) != (clear.UnlockedSlot ?? 0) ||
            reader.GetString(9) != DazzlementDropsJson(clear))
            throw new InvalidDataException("眩惑已提交通关回执的实例、层数或冻结奖励不一致");
    }

    static void CommitDazzlementClear(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        Character expected, PreparedDungeonSettlement prepared)
    {
        if (prepared.Dazzlement is not { } clear) return;
        var identity = prepared.Fact.Identity;
        if (clear.DungeonId != prepared.Fact.DungeonId || clear.ClearedFloor != clear.Before.ClearedFloors + 1 ||
            clear.After.ClearedFloors != clear.ClearedFloor)
            throw new InvalidDataException("眩惑通关层数与冻结计划不一致");
        var currentProgress = ReadDazzlementTowerProgress(db, tx, owner.Account, expected.Id)
            .ForPeriod(clear.Admission.Week);
        if (currentProgress != clear.Before.ForPeriod(clear.Admission.Week))
            throw new InvalidOperationException("眩惑通关前角色层数或储物箱已变化");
        var bindings = ReadDazzlementTower(db, tx, owner.Account);
        if (bindings.Week != clear.Admission.Week ||
            !bindings.Bindings.Any(row => row.CharacterId == expected.Id && row.LastEntryDay == clear.Admission.Day))
            throw new InvalidOperationException("眩惑通关缺少当日已提交入场绑定");

        WriteDazzlementTowerProgress(db, tx, owner.Account, expected.Id, clear.After);

        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.Parameters.AddWithValue("$id", expected.Id);
        insert.Parameters.AddWithValue("$instance", identity.InstanceId.ToString("N"));
        insert.Parameters.AddWithValue("$account", owner.Account);
        insert.Parameters.AddWithValue("$event", prepared.EventId.ToString("N"));
        insert.Parameters.AddWithValue("$attempt", identity.TaskAttempt);
        insert.Parameters.AddWithValue("$week", clear.Admission.Week);
        insert.Parameters.AddWithValue("$day", clear.Admission.Day);
        insert.Parameters.AddWithValue("$floor", clear.ClearedFloor);
        insert.Parameters.AddWithValue("$dungeon", clear.DungeonId);
        insert.Parameters.AddWithValue("$basic", clear.BasicRewardCount);
        insert.Parameters.AddWithValue("$slot", clear.UnlockedSlot ?? 0);
        insert.Parameters.AddWithValue("$drops", DazzlementDropsJson(clear));
        insert.CommandText = """
            INSERT INTO character_dazzlement_tower_clears(
              character_id,instance_id,account,event_id,task_attempt,week,game_day,floor,dungeon_id,
              basic_reward_count,unlocked_slot,drops_json)
            VALUES($id,$instance,$account,$event,$attempt,$week,$day,$floor,$dungeon,$basic,$slot,$drops)
            """;
        insert.ExecuteNonQuery();
        if (clear.UnlockedSlot is not null &&
            expected.ActiveMainQuests.Any(row => row.QuestId == 6402 && row.ConditionState != 0))
        {
            WriteQuestConditions(db, tx, expected.Id, expected.ActiveMainQuests,
                [.. expected.ActiveMainQuests.Select(row => row.QuestId == 6402 ? row with { ConditionState = 0 } : row)]);
        }
    }

    public DazzlementClaimResult ClaimDazzlementTowerRewards(
        AccountOwners.Lease owner,
        Character expected,
        DazzlementTowerAdmission period,
        DazzlementTowerCatalog catalog,
        IReadOnlyList<DazzlementRewardSelection> selections,
        ItemCatalog items,
        GoldLimitCatalog goldLimits,
        EpicPieceCatalog pieces,
        DateTimeOffset utcNow) => owner.Execute<DazzlementClaimResult>(() =>
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(selections);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(goldLimits);
        ArgumentNullException.ThrowIfNull(pieces);

        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ClaimDazzlementTowerRewards");
        using var tx = write.Transaction;
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Id != expected.Id || current.Revision != expected.Revision)
            throw new InvalidOperationException("眩惑领奖角色版本或身份已变化");

        var progress = ReadDazzlementTowerProgress(db, tx, owner.Account, current.Id);
        if (!progress.TryPlanClaim(period, catalog, selections, out var after, out var grants, out var claimedSlots, out ushort error))
        {
            tx.Commit();
            return new(false, error, current, null, progress, []);
        }

        var rewards = grants.Select(row => new InventoryReward(row.ItemId, row.Count)).ToArray();
        var grant = InventoryRewardGrantService.TryGrantBatch(current, rewards, items, goldLimits, pieces, utcNow, allowOverflowMail: false);
        if (!grant.Accepted || grant.Plan is not { } plan)
        {
            tx.Commit();
            return new(false, grant.Error == 0 ? (ushort)17 : grant.Error, current, null, progress, []);
        }

        if (plan.Changed)
            WriteInventory(db, tx, owner, current.Id, plan, plan.After);
        WriteDazzlementTowerProgress(db, tx, owner.Account, current.Id, after);
        if (claimedSlots.Length > 0 &&
            current.ActiveMainQuests.Any(row => row.QuestId == 6403 && row.ConditionState != 0))
        {
            WriteQuestConditions(db, tx, current.Id, current.ActiveMainQuests,
                [.. current.ActiveMainQuests.Select(row => row.QuestId == 6403 ? row with { ConditionState = 0 } : row)]);
        }
        var updated = Require(db, tx, owner.Account, expected.Name);
        tx.Commit();
        return new(true, 0, updated, plan.Changed ? plan : null, after, claimedSlots);
    });
}
