using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal static class ClearRewardDeliverySchema
{
    static readonly string[] Tables = ["account_tag_evildom_runs", "account_imperial_arena_challenge_claims",
        "account_strongway2019_rewards", "character_strongway2019_completions", "guild_dungeon_reward_receipts"];

    internal static string Definition(string definition, string table) => Tables.Contains(table)
        ? definition.Replace("mail_id>0", "mail_id>=0", StringComparison.Ordinal) : definition;

    internal static void Upgrade(SqliteConnection db, SqliteTransaction tx)
    {
        foreach (var table in Tables)
            SqliteMigrations.ReplaceTableConstraint(db, tx, table, "mail_id>0", "mail_id>=0");
    }
}
