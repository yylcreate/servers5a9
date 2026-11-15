using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.GameWorld.Pvp;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GmProgressManagementTests
{
    public static void RunResources(TownCatalog towns, PvfArchive pvf)
    {
        int checks = Count;
        string path = Path.Combine(Path.GetTempPath(), "gm-progress-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var repository = new CharacterRepository(path);var owners = new AccountOwners();
            var rules = new PvpRatingCatalog(pvf);var management = new GmProgressManagement(repository, owners, rules);
            using (var owner = owners.Acquire("progress-gm", static () => { }))
                repository.Create(owner, new NewCharacter("ProgressHero", towns.Room, towns.InitialReturn));
            var initial = repository.ReadGmProgress("progress-gm", "ProgressHero");
            Reject<InvalidOperationException>(() => repository.ReadGmProgress("other", "ProgressHero"), "只读投影不得跨账号定位角色");
            JsonElement Read() => JsonSerializer.SerializeToElement(management.Read("progress-gm", "ProgressHero"));
            var view = Read();
            That(view.GetProperty("honor").GetProperty("level").GetInt32() == 0 && view.GetProperty("pvp").GetProperty("revision").GetInt64() == 0,
                "无荣誉或决斗行时按游戏初始状态投影，不伪造已定级");
            management.Write("progress-gm", "ProgressHero", "honor", initial.CharacterId, initial.Revision, null, 289, null, null);
            var honor = repository.ReadGmProgress("progress-gm", "ProgressHero");
            That(honor.HonorLevel == 289 && honor.HonorExperience == 0 && honor.Revision == initial.Revision + 1,
                "荣誉等级及本级经验和角色版本在同一事务创建");
            Reject<InvalidOperationException>(() => management.Write("progress-gm", "ProgressHero", "honor", initial.CharacterId, initial.Revision, null, 1, null, null),
                "旧版本不得覆盖已提交荣誉进度");
            using (var online = owners.Acquire("progress-gm", static () => { }))
            {
                That(Read().GetProperty("honor").GetProperty("level").GetInt32() == 289, "在线账号允许只读管理投影");
                Reject<InvalidOperationException>(() => management.Write("progress-gm", "ProgressHero", "honor", honor.CharacterId, honor.Revision, null, 1, null, null),
                    "管理修改不能顶掉在线账号租约");
            }
            Reject<ArgumentException>(() => management.Write("progress-gm", "ProgressHero", "honor", honor.CharacterId, honor.Revision, null, 290, null, null),
                "荣誉等级上限在写入前拒绝");
            using (var owner = owners.Acquire("progress-gm", static () => { }))
            {
                var seeded = new PvpRatingState(0, 1500, 1700, 3, 10, 7, 2, 1, 0, 0, true) { PowerTitle = 2 };
                repository.SetGmPvp(owner, honor, seeded);
            }
            var before = repository.ReadGmProgress("progress-gm", "ProgressHero");
            management.Write("progress-gm", "ProgressHero", "pvp", before.CharacterId, before.Revision, before.Pvp!.Revision, 1, 1600, 4);
            var actual = repository.ReadGmProgress("progress-gm", "ProgressHero");
            That(actual.Pvp!.State.Experience == rules.Experience[1] && actual.Pvp.State.Rating == 1600 && actual.Pvp.State.PowerTitle == 4 &&
                actual.Pvp.State.Wins == 7 && actual.Pvp.State.Losses == 2 && actual.Pvp.State.Draws == 1 && actual.Pvp.State.HighestRating == 1700 && actual.Pvp.State.HighestGrade == 3,
                "决斗等级采用真实经验阈值，称谓生效且胜负和历史最高值保留");
            Reject<InvalidOperationException>(() => management.Write("progress-gm", "ProgressHero", "pvp", actual.CharacterId, actual.Revision, before.Pvp.Revision, 0, 1, 0),
                "角色版本相同时仍独立拒绝过期决斗版本");
            using var db = new SqliteConnection("Data Source=" + path);db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO pvp_arena_match_results(match_id,result_json,finished_at) VALUES('11111111111111111111111111111111','{}',0);
                INSERT INTO character_pvp_rating_claims(match_id,character_id,account,rating_mode,outcome)
                VALUES('11111111111111111111111111111111',$id,'progress-gm',0,0);
                """;
            command.Parameters.AddWithValue("$id", actual.CharacterId);command.ExecuteNonQuery();
            Reject<InvalidOperationException>(() => management.Write("progress-gm", "ProgressHero", "pvp", actual.CharacterId,
                actual.Revision, actual.Pvp.Revision, 0, 1, 0), "未结算战绩必须在修改决斗进度前拒绝");
            That(repository.ReadGmProgress("progress-gm", "ProgressHero") == actual, "待结算拒绝不推进角色或决斗版本及状态");
            command.CommandText = "DELETE FROM character_pvp_rating_claims; DELETE FROM pvp_arena_match_results";command.ExecuteNonQuery();
            command.CommandText = "CREATE TRIGGER reject_gm_progress BEFORE UPDATE ON characters BEGIN SELECT RAISE(ABORT,'injected character revision failure'); END";
            command.ExecuteNonQuery();
            using (var owner = owners.Acquire("progress-gm", static () => { }))
            {
                Reject<SqliteException>(() => repository.SetGmHonor(owner, actual, 20), "荣誉更新后的角色版本写失败必须回滚");
                That(repository.ReadGmProgress("progress-gm", "ProgressHero") == actual, "荣誉失败后完整进度及决斗版本保持");
                Reject<SqliteException>(() => repository.SetGmPvp(owner, actual, actual.Pvp.State with { Rating = 1 }), "决斗更新后的角色版本写失败必须回滚");
                That(repository.ReadGmProgress("progress-gm", "ProgressHero") == actual, "决斗失败后JSON状态和两份版本保持");
            }
            Console.WriteLine($"PASS {Count - checks} 荣誉与决斗GM身份、离线owner、CAS、真实资源及SQL整批回滚断言");
        }
        finally { SqliteConnection.ClearAllPools();foreach (string suffix in new[] { "", "-wal", "-shm" }) if (File.Exists(path + suffix)) File.Delete(path + suffix); }
    }
    static void Reject<T>(Action action, string message) where T : Exception
    {
        bool rejected = false;try { action(); } catch (T) { rejected = true; }That(rejected, message);
    }
}
