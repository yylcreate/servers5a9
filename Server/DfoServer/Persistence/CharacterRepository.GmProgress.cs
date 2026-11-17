using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.GameWorld.Characters;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ICharacterGmProgressStore
{
    public GmProgressSnapshot ReadGmProgress(string account, string name)
    {
        using var db = database.Open();
        return ReadGmProgress(db, null, account, name);
    }

    static GmProgressSnapshot ReadGmProgress(SqliteConnection db, SqliteTransaction? tx, string account, string name)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT c.id,c.name,c.revision,coalesce(d.proficiency_level,0),coalesce(d.proficiency_experience,0),
              p.revision,p.state_json FROM characters c
            LEFT JOIN character_dungeon_state d ON d.character_id=c.id AND d.account=c.account
            LEFT JOIN character_pvp_ratings p ON p.character_id=c.id AND p.account=c.account
            WHERE c.account=$account AND c.name=$name COLLATE NOCASE
            """;
        query.Parameters.AddWithValue("$account", account);query.Parameters.AddWithValue("$name", name);
        using var row = query.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException("账号下不存在该角色，请重新读取");
        return new(checked((ushort)row.GetInt32(0)), account, row.GetString(1), row.GetInt64(2),
            checked((uint)row.GetInt64(3)), checked((ulong)row.GetInt64(4)), row.IsDBNull(5) ? null :
            new(row.GetInt64(5), DecodePvpRating<PvpRatingState>(row.GetString(6))));
    }

    public GmProgressSnapshot SetGmHonor(AccountOwners.Lease owner, GmProgressSnapshot expected, uint level) => owner.Execute(() =>
    {
        if (level > ProficiencyCatalog.MaximumLevel) throw new InvalidDataException("荣誉等级超出资源允许范围");
        using var db = database.Open();using var write = db.BeginWrite("CharacterRepository.SetGmHonor");using var tx = write.Transaction;
        var current = ReadGmProgress(db, tx, owner.Account, expected.Name);
        RequireGmProgress(owner, expected, current);
        if (current.HonorLevel != expected.HonorLevel || current.HonorExperience != expected.HonorExperience)
            throw new InvalidOperationException("荣誉进度已变化，请重新读取");
        var dungeon = ReadDungeonState(db, expected.CharacterId, tx);
        if (dungeon is null) CreateDungeonState(db, tx, owner.Account, expected.CharacterId,
            new(1, 0, 0, level, 0));
        else WriteProficiency(db, tx, owner.Account, expected.CharacterId,
            new(dungeon.ProficiencyLevel, dungeon.ProficiencyExperience), new(level, 0));
        AdvanceGmProgress(db, tx, owner.Account, expected);
        tx.Commit();
        return current with { Revision = checked(current.Revision + 1), HonorLevel = level, HonorExperience = 0 };
    });

    public GmProgressSnapshot SetGmPvp(AccountOwners.Lease owner, GmProgressSnapshot expected, PvpRatingState after) => owner.Execute(() =>
    {
        using var db = database.Open();using var write = db.BeginWrite("CharacterRepository.SetGmPvp");using var tx = write.Transaction;
        var current = ReadGmProgress(db, tx, owner.Account, expected.Name);
        RequireGmProgress(owner, expected, current);
        if (current.Pvp != expected.Pvp) throw new InvalidOperationException("决斗版本已变化，请重新读取");
        using var command = db.CreateCommand();command.Transaction = tx;
        command.Parameters.AddWithValue("$account", owner.Account);command.Parameters.AddWithValue("$id", expected.CharacterId);
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM character_pvp_rating_claims WHERE account=$account AND character_id=$id AND receipt_json IS NULL)";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new InvalidOperationException("仍有决斗战绩待结算，不能修改等级或战斗力");
        long before = current.Pvp?.Revision ?? 0, revision = checked(before + 1);
        command.CommandText = before == 0 ?
            "INSERT INTO character_pvp_ratings(character_id,account,revision,state_json) VALUES($id,$account,$revision,$state) ON CONFLICT DO NOTHING" :
            "UPDATE character_pvp_ratings SET revision=$revision,state_json=$state WHERE character_id=$id AND account=$account AND revision=$before";
        command.Parameters.AddWithValue("$revision", revision);command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(after));
        if (before != 0) command.Parameters.AddWithValue("$before", before);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("决斗数据写入冲突，请重新读取");
        AdvanceGmProgress(db, tx, owner.Account, expected);
        tx.Commit();
        return current with { Revision = checked(current.Revision + 1), Pvp = new(revision, after) };
    });

    static void RequireGmProgress(AccountOwners.Lease owner, GmProgressSnapshot expected, GmProgressSnapshot current)
    {
        if (owner.Account != expected.Account || current.CharacterId != expected.CharacterId || current.Revision != expected.Revision)
            throw new InvalidOperationException("角色身份或存档版本已变化，请重新读取");
    }

    static void AdvanceGmProgress(SqliteConnection db, SqliteTransaction tx, string account, GmProgressSnapshot expected)
    {
        using var update = db.CreateCommand();update.Transaction = tx;
        update.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=$id AND account=$account AND revision=$before";
        update.Parameters.AddWithValue("$id", expected.CharacterId);update.Parameters.AddWithValue("$account", account);update.Parameters.AddWithValue("$before", expected.Revision);
        if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("角色版本已变化，管理进度修改已回滚");
    }
}
