using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal static class DazzlementTowerSchema
{
    internal const string Table = "account_dazzlement_tower_bindings";
    internal const string Definition = """
        CREATE TABLE account_dazzlement_tower_bindings(
          account TEXT NOT NULL,
          slot INTEGER NOT NULL CHECK(typeof(slot)='integer' AND slot BETWEEN 1 AND 5),
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          character_id INTEGER UNIQUE REFERENCES characters(id) ON DELETE SET NULL,
          last_entry_day INTEGER NOT NULL CHECK(typeof(last_entry_day)='integer' AND last_entry_day>=0),
          PRIMARY KEY(account,slot)
        );
        """;

    internal const string ProgressTable = "character_dazzlement_tower_progress";
    internal const string ProgressDefinition = """
        CREATE TABLE character_dazzlement_tower_progress(
          character_id INTEGER PRIMARY KEY REFERENCES characters(id),
          account TEXT NOT NULL,
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          cleared_floors INTEGER NOT NULL CHECK(typeof(cleared_floors)='integer' AND cleared_floors>=0),
          basic_reward_count INTEGER NOT NULL CHECK(typeof(basic_reward_count)='integer' AND basic_reward_count>=0),
          basic_reward_claimed INTEGER NOT NULL CHECK(basic_reward_claimed IN(0,1)),
          slots_json TEXT NOT NULL,
          stash_json TEXT NOT NULL
        );
        """;

    internal const string ClearTable = "character_dazzlement_tower_clears";
    internal const string ClearDefinition = """
        CREATE TABLE character_dazzlement_tower_clears(
          character_id INTEGER NOT NULL REFERENCES characters(id),
          instance_id TEXT NOT NULL,
          account TEXT NOT NULL,
          event_id TEXT NOT NULL,
          task_attempt INTEGER NOT NULL,
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          game_day INTEGER NOT NULL CHECK(typeof(game_day)='integer' AND game_day>=0),
          floor INTEGER NOT NULL CHECK(typeof(floor)='integer' AND floor>=1),
          dungeon_id INTEGER NOT NULL CHECK(typeof(dungeon_id)='integer' AND dungeon_id>0),
          basic_reward_count INTEGER NOT NULL CHECK(typeof(basic_reward_count)='integer' AND basic_reward_count>=0),
          unlocked_slot INTEGER NOT NULL CHECK(typeof(unlocked_slot)='integer' AND unlocked_slot BETWEEN 0 AND 3),
          drops_json TEXT NOT NULL,
          PRIMARY KEY(character_id,instance_id)
        );
        """;

    internal static void Upgrade(SqliteConnection db, SqliteTransaction tx)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name=$table";
        query.Parameters.AddWithValue("$table", Table);
        var actual = query.ExecuteScalar();
        if (actual is null) SqliteMigrations.Execute(db, tx, Definition);
        else if (actual is not string sql || SqliteMigrations.NormalizeTable(sql, Table) != SqliteMigrations.NormalizeTable(Definition, Table))
            throw new InvalidDataException("眩惑之塔绑定结构不兼容");
    }

    internal static void UpgradeProgress(SqliteConnection db, SqliteTransaction tx)
    {
        EnsureTable(db, tx, ProgressTable, ProgressDefinition, "眩惑之塔角色进度结构不兼容");
        EnsureTable(db, tx, ClearTable, ClearDefinition, "眩惑之塔通关回执结构不兼容");
    }

    static void EnsureTable(SqliteConnection db, SqliteTransaction tx, string table, string definition, string mismatchMessage)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name=$table";
        query.Parameters.AddWithValue("$table", table);
        var actual = query.ExecuteScalar();
        if (actual is null) SqliteMigrations.Execute(db, tx, definition);
        else if (actual is not string sql || SqliteMigrations.NormalizeTable(sql, table) != SqliteMigrations.NormalizeTable(definition, table))
            throw new InvalidDataException(mismatchMessage);
    }
}
