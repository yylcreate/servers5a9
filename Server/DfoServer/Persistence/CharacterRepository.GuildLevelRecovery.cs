using DfoServer.GameWorld.Guilds;

namespace DfoServer.Persistence;

internal sealed record GuildLevelRepair(uint GuildId, byte Tier, int PreviousLevel, byte Level, long Experience);

internal sealed partial class CharacterRepository
{
    // 旧结构允许 level=1..50，但当前字段是档内等级，不是五档累计等级。
    // 启动时仅修复越界值；保留已存档位和经验，不猜测旧编码或代替守护石晋阶。
    public GuildLevelRepair[] RepairGuildLevels(GuildParameterCatalog parameters)
    {
        using var db = database.Open();
        var pending = new List<GuildLevelRepair>();
        using (var query = db.CreateCommand())
        {
            query.CommandText = "SELECT guild_id,tier,level,experience FROM guilds WHERE level NOT BETWEEN 1 AND 10 ORDER BY guild_id";
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                byte tier = checked((byte)reader.GetInt32(1));
                long experience = reader.GetInt64(3);
                pending.Add(new(checked((uint)reader.GetInt64(0)), tier, reader.GetInt32(2),
                    parameters.LevelAtExperience(tier, experience), experience));
            }
        }
        // 正常启动只有只读检查，不申请无用的 SQLite writer。
        if (pending.Count == 0) return [];
        using var write = db.BeginWrite("CharacterRepository.RepairGuildLevels");
        using var tx = write.Transaction;
        var repaired = new List<GuildLevelRepair>();
        foreach (var row in pending)
        {
            using var update = ManagementCommand(db, tx, """
                UPDATE guilds SET level=$level
                WHERE guild_id=$guild AND tier=$tier AND level=$previous AND experience=$experience
                """, ("$level", row.Level), ("$guild", row.GuildId), ("$tier", row.Tier),
                ("$previous", row.PreviousLevel), ("$experience", row.Experience));
            if (update.ExecuteNonQuery() == 1) repaired.Add(row);
        }
        tx.Commit();
        return repaired.ToArray();
    }
}
