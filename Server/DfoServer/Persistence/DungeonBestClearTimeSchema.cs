using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal static class DungeonBestClearTimeSchema
{
    internal const string Table = "character_dungeon_best_clear_times";

    // 按 (character_id, dungeon_id, difficulty) 保存角色正式副本最快通关毫秒数及最近一次写入实例身份（供同实例重放精确恢复新纪录位）。
    internal const string Definition = """
        CREATE TABLE character_dungeon_best_clear_times(
          character_id INTEGER NOT NULL CHECK(typeof(character_id)='integer' AND character_id BETWEEN 1 AND 65535),
          account TEXT NOT NULL CHECK(typeof(account)='text' AND length(account)>0),
          dungeon_id INTEGER NOT NULL CHECK(typeof(dungeon_id)='integer' AND dungeon_id BETWEEN 1 AND 4294967295),
          difficulty INTEGER NOT NULL CHECK(typeof(difficulty)='integer' AND difficulty BETWEEN 0 AND 255),
          best_clear_time_ms INTEGER NOT NULL CHECK(typeof(best_clear_time_ms)='integer' AND best_clear_time_ms BETWEEN 0 AND 4294967295),
          updated_instance_id TEXT NOT NULL CHECK(typeof(updated_instance_id)='text' AND length(updated_instance_id)=32 AND updated_instance_id NOT GLOB '*[^0-9a-f]*'),
          updated_is_new_record INTEGER NOT NULL CHECK(typeof(updated_is_new_record)='integer' AND updated_is_new_record IN(0,1)),
          PRIMARY KEY(character_id,dungeon_id,difficulty),
          FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
        ) STRICT;
        """;

    internal static void Upgrade(SqliteConnection db, SqliteTransaction tx)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT type,sql FROM sqlite_schema WHERE name='character_dungeon_best_clear_times'";
        using (var row = query.ExecuteReader())
        {
            if (row.Read())
            {
                if (row.GetString(0) != "table" || row.IsDBNull(1) ||
                    SqliteMigrations.NormalizeTable(row.GetString(1), Table) != SqliteMigrations.NormalizeTable(Definition, Table))
                    throw new InvalidDataException("最佳通关时间迁移拒绝未知同名结构");
                return;
            }
        }
        SqliteMigrations.Execute(db, tx, Definition);
    }
}
