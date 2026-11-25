using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DatabaseSchemaTests
{
    internal static void DungeonBestClearTimeUpgrade(string root)
    {
        Directory.CreateDirectory(root);
        foreach (string scenario in new[] { "fresh", "upgrade", "idempotent-table", "conflict-table", "conflict-view", "late-failure", "newer" })
        {
            string path = Path.Combine(root, scenario + ".db");
            _ = new CharacterRepository(path);
            if (scenario == "fresh")
            {
                using var freshDb = Open(path);
                Check(Query(freshDb, "PRAGMA user_version") is long freshVersion && freshVersion == SqliteMigrations.CurrentVersion &&
                    Query(freshDb, "SELECT sql FROM sqlite_schema WHERE type='table' AND name='character_dungeon_best_clear_times'") is string freshSql &&
                    SqliteMigrations.NormalizeTable(freshSql, DungeonBestClearTimeSchema.Table) ==
                        SqliteMigrations.NormalizeTable(DungeonBestClearTimeSchema.Definition, DungeonBestClearTimeSchema.Table),
                    "新库建表包含完整最佳通关时间定义与严格约束");
                continue;
            }
            using (var db = Open(path))
            {
                Execute(db, "INSERT INTO accounts(account_id,salt,password_hash,iterations) VALUES('best-clear-old',X'01020304',X'05060708',1)");
                Execute(db, "INSERT INTO characters(account,slot,name,revision,town,area,x,y,direction,gold) VALUES('best-clear-old',0,'BestClearOld',7,38,1,450,234,0,456)");
                if (scenario != "idempotent-table")
                    Execute(db, "DROP TABLE character_dungeon_best_clear_times");
                Execute(db, "PRAGMA user_version=215");
                if (scenario == "conflict-table")
                    Execute(db, "CREATE TABLE character_dungeon_best_clear_times(character_id INTEGER PRIMARY KEY,best_clear_time_ms INTEGER)");
                if (scenario == "conflict-view")
                    Execute(db, "CREATE VIEW character_dungeon_best_clear_times AS SELECT 1 AS character_id");
                if (scenario == "late-failure")
                    Execute(db, "ALTER TABLE accounts DROP COLUMN disabled");
                if (scenario == "newer")
                    Execute(db, $"PRAGMA user_version={SqliteMigrations.CurrentVersion + 1}");
            }
            string before = Snapshot(path);
            if (scenario is "conflict-table" or "conflict-view" or "late-failure" or "newer")
            {
                RejectDatabase(() => new CharacterRepository(path));
                Check(Snapshot(path) == before, "最佳通关时间迁移冲突、视图冒充、末段失败及较新版本均整笔回滚并保留原库：" + scenario);
                continue;
            }
            _ = new CharacterRepository(path);
            using (var db = Open(path))
            {
                Check(Query(db, "PRAGMA user_version") is long version && version == SqliteMigrations.CurrentVersion &&
                    Query(db, "SELECT count(*) FROM character_dungeon_best_clear_times") is 0L &&
                    Query(db, "SELECT revision||':'||gold FROM characters") is "7:456",
                    "v215升级建立空最佳通关时间表且不改既有角色资产：" + scenario);
                Execute(db, """
                    INSERT INTO character_dungeon_best_clear_times(
                      character_id,account,dungeon_id,difficulty,best_clear_time_ms,updated_instance_id,updated_is_new_record)
                    SELECT id,account,3,2,18500,'0123456789abcdef0123456789abcdef',0 FROM characters
                    """);
                foreach (string invalid in new[]
                {
                    "dungeon_id=0",
                    "difficulty=-1",
                    "difficulty=256",
                    "best_clear_time_ms=-1",
                    "best_clear_time_ms=4294967296",
                    "updated_instance_id='short'",
                    "updated_instance_id='0123456789ABCDEF0123456789ABCDEF'",
                    "updated_is_new_record=2",
                    "account='other-account'"
                })
                {
                    Reject<Microsoft.Data.Sqlite.SqliteException>(
                        () => Execute(db, "UPDATE character_dungeon_best_clear_times SET " + invalid),
                        "最佳通关时间约束及复合账号外键拒绝非法写入：" + invalid);
                }
            }
            string saved = Snapshot(path);
            _ = new CharacterRepository(path);
            Check(Snapshot(path) == saved, "重开数据库保持最佳通关时间记录、约束与版本号：" + scenario);
        }
    }
}
