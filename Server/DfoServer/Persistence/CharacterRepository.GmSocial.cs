using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Marriage;
using DfoServer.GameWorld.Guilds;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ICharacterGmSocialStore
{
    public GmSocialSnapshot ReadGmSocial(string account, string name)
    {
        using var db = database.Open();using var tx = db.BeginRead();
        return ReadGmSocial(db, tx, account, name);
    }

    static GmSocialSnapshot ReadGmSocial(SqliteConnection db, SqliteTransaction tx, string account, string name)
    {
        var character = ReadGmProgress(db, tx, account, name);
        var management = ReadManagement(db, tx, account, character.CharacterId);
        GmGuildState? guild = null;
        if (management is not null)
        {
            using var query = ManagementCommand(db, tx, """
                SELECT g.address,g.public_funds,g.guild_crystal,g.experience,g.level,g.tier,m.contribution
                FROM guilds g JOIN guild_members m ON m.guild_id=g.guild_id
                WHERE g.guild_id=$guild AND m.character_id=$id
                """, ("$guild", management.Guild.Id), ("$id", character.CharacterId));
            using (var row = query.ExecuteReader())
            {
                if (!row.Read()) throw new InvalidOperationException("公会成员关系已变化");
                guild = new(management.Guild.Id, management.Revision, management.Guild.Name, row.GetString(0), management.MasterId,
                    row.GetInt32(5), row.GetInt32(4), row.GetInt64(3), row.GetInt64(1), row.GetInt64(2), row.GetInt64(6), management.Grade, management.Members, []);
            }
            query.CommandText = "SELECT npc_id,level,upgrade_target,upgrade_until,contract_until FROM guild_npc_progress WHERE guild_id=$guild ORDER BY npc_id";
            var npcs = new List<GmGuildNpc>();
            using (var row = query.ExecuteReader())
                while (row.Read()) npcs.Add(new(checked((uint)row.GetInt64(0)), row.GetInt32(1), row.GetInt32(2), row.GetInt64(3), row.GetInt64(4)));
            guild = guild with { Npcs = npcs.ToArray() };
        }
        return new(character, guild, ReadMarriage(db, tx, character.CharacterId));
    }

    static GmSocialSnapshot RequireGmSocial(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner, GmSocialSnapshot expected, bool guild)
    {
        var current = ReadGmSocial(db, tx, owner.Account, expected.Character.Name);
        RequireGmProgress(owner, expected.Character, current.Character);
        if (guild && (expected.Guild is null || current.Guild is not { } actual || actual.Id != expected.Guild.Id || actual.Revision != expected.Guild.Revision ||
            actual.Name != expected.Guild.Name || actual.Tier != expected.Guild.Tier || actual.Level != expected.Guild.Level || actual.Experience != expected.Guild.Experience ||
            actual.PublicFunds != expected.Guild.PublicFunds || actual.Crystal != expected.Guild.Crystal || actual.Contribution != expected.Guild.Contribution ||
            !actual.Npcs.SequenceEqual(expected.Guild.Npcs))) throw new InvalidOperationException("公会状态或成员关系已变化，请重新读取");
        return current;
    }

    public GmSocialSnapshot SetGmGuild(AccountOwners.Lease owner, GmSocialSnapshot expected, GmGuildState after) => owner.Execute(() =>
    {
        using var db = database.Open();using var write = db.BeginWrite("CharacterRepository.SetGmGuild");using var tx = write.Transaction;
        var current = RequireGmSocial(db, tx, owner, expected, true);
        if (after.Id != current.Guild!.Id || after.Level is < 1 or > 10 || after.Tier is < 0 or > 4 || after.Experience < 0 ||
            after.PublicFunds is < 0 or > int.MaxValue || after.Crystal is < 0 or > int.MaxValue || after.Contribution is < 0 or > int.MaxValue)
            throw new InvalidDataException("公会管理计划无效");
        if (after.Name != current.Guild.Name && GuildTextTaken(db, tx, "SELECT 1 FROM guilds WHERE name=$text LIMIT 1", after.Name))
            throw new InvalidOperationException("该公会名已被使用");
        using var update = ManagementCommand(db, tx, """
            UPDATE guilds SET name=$name,tier=$tier,level=$level,experience=$exp,public_funds=$funds,guild_crystal=$crystal WHERE guild_id=$guild;
            UPDATE guild_members SET contribution=$contribution WHERE guild_id=$guild AND character_id=$id;
            """, ("$name", after.Name), ("$tier", after.Tier), ("$level", after.Level), ("$exp", after.Experience), ("$funds", after.PublicFunds),
            ("$crystal", after.Crystal), ("$contribution", after.Contribution), ("$guild", after.Id), ("$id", current.Character.CharacterId));
        if (update.ExecuteNonQuery() != 2) throw new InvalidOperationException("公会写入目标已变化");
        TouchManagement(db, tx, after.Id);
        var result = ReadGmSocial(db, tx, owner.Account, expected.Character.Name);tx.Commit();return result;
    });

    public GmSocialSnapshot SetGmGuildNpcs(AccountOwners.Lease owner, GmSocialSnapshot expected, GuildNpcCatalog catalog) => owner.Execute(() =>
    {
        using var db = database.Open();using var write = db.BeginWrite("CharacterRepository.SetGmGuildNpcs");using var tx = write.Transaction;
        var current = RequireGmSocial(db, tx, owner, expected, true);
        foreach (var npc in catalog.Definitions)
        {
            using var update = ManagementCommand(db, tx, """
                INSERT INTO guild_npc_progress(guild_id,npc_id,level,upgrade_target,upgrade_until,contract_until) VALUES($guild,$npc,$level,0,0,0)
                ON CONFLICT(guild_id,npc_id) DO UPDATE SET level=excluded.level,upgrade_target=0,upgrade_until=0
                """, ("$guild", current.Guild!.Id), ("$npc", npc.Id), ("$level", npc.Levels.Max(level => level.Level)));
            update.ExecuteNonQuery();
        }
        TouchManagement(db, tx, current.Guild!.Id);
        var result = ReadGmSocial(db, tx, owner.Account, expected.Character.Name);tx.Commit();return result;
    });

    public GmSocialSnapshot SetGmMarriage(AccountOwners.Lease owner, AccountOwners.Lease partner, GmSocialSnapshot expected, MarriageRecord after)
    {
        GmSocialSnapshot Commit()
        {
            using var db = database.Open();using var write = db.BeginWrite("CharacterRepository.SetGmMarriage");using var tx = write.Transaction;
            var current = RequireGmSocial(db, tx, owner, expected, false);
            if (current.Marriage is not { } before || expected.Marriage is null || !SameMarriage(before, expected.Marriage))
                throw new InvalidOperationException("婚姻关系或版本已变化，请重新读取");
            var recipient = FindMailRecipientById(db, tx, before.Other(current.Character.CharacterId));
            if (recipient?.Account != partner.Account) throw new InvalidOperationException("配偶账号身份已变化");
            SaveMarriageInTransaction(db, tx, before, after);
            var result = ReadGmSocial(db, tx, owner.Account, expected.Character.Name);tx.Commit();return result;
        }
        return ReferenceEquals(owner, partner) ? owner.Execute(Commit) : AccountOwners.Lease.ExecuteTogether(owner, partner, Commit);
    }
}
