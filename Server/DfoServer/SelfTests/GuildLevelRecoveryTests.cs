using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GuildLevelRecoveryTests
{
    public static void RunCore()
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "guild-level-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var repository = new CharacterRepository(path);
            var parameters = GuildParameterTests.Synthetic();
            var owners = new AccountOwners();
            using var owner = owners.Acquire("guild-level-recovery", static () => { });
            var location = new Location(38, 1, 450, 234, 0);
            var character = repository.Create(owner, new("LevelOwner", location, location));
            using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True");
            db.Open();
            void Sql(string sql)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
            string Snapshot(string columns)
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT " + columns + " FROM guilds ORDER BY guild_id";
                using var reader = command.ExecuteReader();
                var rows = new List<object[]>();
                while (reader.Read())
                {
                    var row = new object[reader.FieldCount];
                    reader.GetValues(row);
                    rows.Add(row);
                }
                return JsonSerializer.Serialize(rows);
            }
            for (int tier = 0; tier < 5; tier++)
            {
                // 包含截图中的初级50级、各档越界，以及新档经验不足/满档经验。
                long experience = tier == 1 ? 0 : tier == 4 ? uint.MaxValue : parameters.LevelExperience(tier, 4);
                Sql($"""
                    INSERT INTO guilds(guild_id,name,address,master_character_id,tier,level,experience,
                        public_funds,guild_crystal,notice,memo,created_at_unix)
                    VALUES({tier + 1},'恢复{tier}','recover-{tier}',{character.Id},{tier},{(tier == 0 ? 50 : 11)},
                        {experience},1234,56,'公告','备注',1600000000);
                    """);
            }
            Sql($"""
                INSERT INTO guilds(guild_id,name,address,master_character_id,tier,level,experience,created_at_unix)
                VALUES(6,'合法1','valid-1',{character.Id},0,1,0,1000),
                    (7,'合法10','valid-10',{character.Id},4,10,0,1000);
                INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix)
                VALUES(1,{character.Id},1,1000);
                INSERT INTO guild_npc_progress(guild_id,npc_id,level,upgrade_target,upgrade_until)
                VALUES(1,400001060,1,2,1700000000);
                """);
            string original = Snapshot("*");
            string preserved = Snapshot("guild_id,name,address,master_character_id,tier,experience,public_funds,guild_crystal,notice,memo,created_at_unix");
            Sql("CREATE TRIGGER recovery_fail BEFORE UPDATE OF level ON guilds WHEN OLD.guild_id=3 BEGIN SELECT RAISE(ABORT,'recovery rollback'); END");
            Reject<SqliteException>(() => repository.RepairGuildLevels(parameters), "等级修复中途SQL故障向上传播");
            That(Snapshot("*") == original, "后续公会修复失败时前两行也整体回滚");
            Sql("DROP TRIGGER recovery_fail");
            var repaired = repository.RepairGuildLevels(parameters);
            That(repaired.Length == 5 && repaired[0] is { GuildId: 1, Tier: 0, PreviousLevel: 50, Level: 5 },
                "初级50级按本档真实累计经验恢复，不凭异常level授予最高档");
            using (var output = new StringWriter())
            {
                using var log = new ServerLog(root, output, fileEnabled: false);
                var repair = repaired[0];
                log.Write("startup", new { Stage = "Guild level recovery", State = "complete", repair.GuildId,
                    repair.Tier, repair.PreviousLevel, repair.Level, repair.Experience });
                That(output.ToString().Contains("Guild level recovered. guild=1 tier=0 previous_level=50 level=5 experience=1004.") &&
                    !output.ToString().Contains('{'), "修复日志以英文纯文本保留原等级、实际新等级和经验");
            }
            That(repaired[1] is { Tier: 1, Level: 1 } && repaired[4] is { Tier: 4, Level: 10 } &&
                repaired.All(row => row.Level == parameters.LevelAtExperience(row.Tier, row.Experience)),
                "五档均按资源重算，覆盖不足新档经验、精确门槛及满档");
            That(Snapshot("guild_id,name,address,master_character_id,tier,experience,public_funds,guild_crystal,notice,memo,created_at_unix") == preserved,
                "等级修复保留档位、累计经验、资产及其它公会字段");
            using (var command = db.CreateCommand())
            {
                command.CommandText = "SELECT level,upgrade_target,upgrade_until FROM guild_npc_progress";
                using var reader = command.ExecuteReader();
                That(reader.Read() && reader.GetInt32(0) == 1 && reader.GetInt32(1) == 2 && reader.GetInt64(2) == 1700000000,
                    "修复不完成或改写正在进行的守护石升级");
            }
            string recovered = Snapshot("*");
            var reopened = new CharacterRepository(path);
            That(reopened.RepairGuildLevels(parameters).Length == 0 && Snapshot("*") == recovered,
                "重开再次修复幂等，合法1级与10级保持原值");
            using (var command = db.CreateCommand())
            {
                command.CommandText = "SELECT level FROM guilds WHERE guild_id IN (6,7) ORDER BY guild_id";
                using var reader = command.ExecuteReader();
                That(reader.Read() && reader.GetInt32(0) == 1 && reader.Read() && reader.GetInt32(0) == 10,
                    "合法等级不因资源经验不同而被修复逻辑重算");
            }
            using (var held = db.BeginTransaction())
                That(reopened.RepairGuildLevels(parameters).Length == 0,
                    "正常存档修复检查在外部writer持锁时仍可完成，不申请写事务");
            var membership = reopened.GuildMembershipOf(character.Id)!;
            var directory = reopened.FindApplicationGuild("恢复0")!;
            var search = reopened.SearchGuilds(new(0, "恢复0")).Guilds.Single();
            That(membership is { Tier: 0, Level: 5 } && directory.Tier == membership.Tier &&
                directory.Level == membership.Level && search == directory,
                "本人会籍、详情和搜索共享同一已修复档位等级");
            byte[] body = GuildPackets.Information(membership, 1);
            using var tail = new BinaryReader(new MemoryStream(body));
            tail.BaseStream.Position = body.Length - 29;
            That(tail.ReadUInt32() == 0 && tail.ReadUInt32() == 5 && tail.ReadUInt64() == membership.Experience,
                "NOTI70现代成长尾下发修复后的真实档内等级及原经验");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(root, true);
        }
        Console.WriteLine($"PASS {Count - before} guild level recovery assertions");
    }
}
