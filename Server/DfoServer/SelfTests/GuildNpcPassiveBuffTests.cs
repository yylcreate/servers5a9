using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Guilds;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GuildNpcPassiveBuffTests
{
    public static void RunCore()
    {
        int before = Count;
        string directory = Path.Combine(Path.GetTempPath(), "guild-passive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "game.db");
            var repository = new CharacterRepository(path);
            var owners = new AccountOwners();
            using var owner = owners.Acquire("guardian-member", static () => { });
            var location = new Location(38, 1, 450, 234, 0);
            var character = repository.Create(owner, new("Guardian", location, location));
            using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True");
            db.Open();
            void Sql(string sql) { using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
            Sql($"""
                INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix)
                VALUES(1,'守护公会','guardian',{character.Id},1000);
                INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES(1,{character.Id},1,1000);
                """);
            var towns = new TownCatalog([], location, location, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var session = new GameSession(repository, towns, owner);
            session.Select(character.Slot); session.MarkReady();
            using var invitations = new GuildInvitations();
            var clock = new PassiveClock();
            var management = new GuildManagementService(repository, new(), invitations, new(), clock: clock);
            var economy = new GuildEconomyService(repository, null!, null!, management, clock);
            using var npcs = new GuildNpcService(repository, GuildNpcTests.Synthetic(), GuildParameterTests.Synthetic(),
                management, clock: clock, benefits: Benefits());
            GuildBuffProjectionReceipt Plan(bool force = false) => session.PlanGuildBuffProjection(economy, force, npcs)!;
            That(npcs.GuardianBuff(session.CaptureGuildManagement()!) is { Value: 1276, ExpiresUnix: 0 },
                "守护石缺省一级按资源授予永久公会属性");
            var first = Plan();
            That(first.Added is [{ Value: 1276, ExpiresUnix: 0 }] && first.Deadline is null && first.IsCurrent(),
                "首次投影含守护石永久属性且不误用属性值作为期限");
            var unchanged = Plan();
            That(unchanged.Added.Length == 0 && unchanged.Removed.Length == 0 && first.IsCurrent(),
                "相同规划不重复发包也不撤销仍待发送的首次回执");
            var oldSnapshot = session.Selected;
            session.RefreshGuildManagement(repository, 1);
            That(!ReferenceEquals(oldSnapshot, session.Selected) && first.IsCurrent(),
                "无关不可变角色快照替换不丢弃已规划增益");
            Sql($"INSERT INTO guild_npc_progress(guild_id,npc_id,level,upgrade_target,upgrade_until,contract_until) VALUES(1,{GuildNpcCatalog.Guardian},2,0,0,0)");
            var upgraded = Plan();
            That(upgraded.Removed.Contains(1276u) && upgraded.Added is [{ Value: 1277 }] && !first.IsCurrent(),
                "守护石实际升级删除旧档并授予新档，旧回执不得迟到覆盖");
            var forced = Plan(true);
            That(forced.Added is [{ Value: 1277 }] && forced.Removed.Contains(1276u) &&
                forced.Removed.Contains(1277u) && !upgraded.IsCurrent(),
                "强制恢复覆盖中途未送达的档位变化，清除选角期间旧属性");
            session.ReturnToRoster(); session.Select(character.Slot); session.MarkReady();
            var reselected = Plan();
            That(reselected.Added is [{ Value: 1277 }] && !forced.IsCurrent(),
                "同角色重新选角按新epoch恢复永久属性");
            var alt = repository.Create(owner, new("GuardianAlt", location, location));
            const long now = 1700000000;
            Sql($"""
                INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix)
                VALUES(2,'小号公会','guardian-alt',{alt.Id},1000);
                INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES(2,{alt.Id},1,1000);
                INSERT INTO guild_benefits(guild_id,type,value,expires_unix) VALUES
                    (1,3,167,0),(2,1,10,0),(2,3,168,{now + 1}),(2,5,169,0);
                """);
            var selectedBefore = session.Selected;
            var epochBefore = session.SelectionEpoch;
            var captured = economy.CaptureCombatBenefits(owner, alt.Id, now, npcs);
            That(captured.Select(row => row.Value).SequenceEqual(new uint[] { 168, 169, 1276 }) &&
                captured[0].ExpiresUnix == now + 1 && captured[1].ExpiresUnix == 0,
                "未选中小号按自己的会籍冻结限时/永久属性及一级守护神，不继承主号二级档位或经验福利");
            That(ReferenceEquals(session.Selected, selectedBefore) && session.SelectionEpoch == epochBefore &&
                repository.LoadCharacter(owner, alt.Slot).Revision == alt.Revision,
                "小号公会来源查询不切换Selected、不改epoch或小号资产版本");
            That(economy.CaptureCombatBenefits(owner, alt.Id, now + 1, npcs).Select(row => row.Value)
                    .SequenceEqual(new uint[] { 169, 1276 }) && captured[0].Value == 168,
                "限时福利到期不再授予，新查询不修改已经冻结的本局来源");
            That(Plan().Added.Select(row => row.Value).SequenceEqual(new uint[] { 167, 1277 }),
                "小号读取后主号正常福利投影仍使用主号自己的公会和守护神等级");
            using (var stranger = owners.Acquire("guardian-stranger", static () => { }))
                That(repository.ReadGuildNpcs(stranger, alt.Id, GuildNpcTests.Synthetic(), now) is null &&
                    economy.CaptureCombatBenefits(stranger, alt.Id, now, npcs).IsEmpty,
                    "稳定角色ID不能越过账号owner读取其他账号的小号公会福利");
            Sql($"DELETE FROM guild_members WHERE character_id={alt.Id}");
            That(economy.CaptureCombatBenefits(owner, alt.Id, now, npcs).IsEmpty && captured.Length == 3,
                "无会籍小号没有公会增益，退会不回写本局已冻结来源");
            Sql($"DELETE FROM guild_members WHERE character_id={character.Id}");
            var left = Plan();
            That(left.Removed.Contains(1277u) && left.Added.Length == 0 && !reselected.IsCurrent() &&
                npcs.GuardianBuff(session.CaptureGuildManagement()!) is null,
                "退会清除守护石属性，不能沿角色旧快照继续授予");
        }
        finally { TestFiles.DeleteDirectory(directory, true); }
        Console.WriteLine($"PASS {Count - before} guild guardian passive assertions");
    }

    static GuildNpcBenefitCatalog Benefits()
    {
        var strings = new List<string>(); var tokens = new List<PvfToken>();
        void Text(byte type, string value) { strings.Add(value); tokens.Add(new(type, strings.Count - 1)); }
        Text(3, "[guild trainer buff interval time]"); tokens.Add(new(0, 180));
        Text(3, "[npc benefit info]");
        for (int level = 1; level <= 2; level++)
        {
            tokens.Add(new(0, 1003 + (level - 1) * 5)); tokens.Add(new(0, checked((int)GuildNpcCatalog.Guardian)));
            tokens.Add(new(0, level)); Text(7, "common"); Text(7, "guild various buff");
            Text(7, "none"); tokens.Add(new(0, 0)); Text(7, "none"); tokens.Add(new(0, 0));
            tokens.Add(new(0, 0)); tokens.Add(new(0, 2)); tokens.Add(new(0, 1275 + level)); tokens.Add(new(0, 120));
        }
        Text(3, "[/npc benefit info]");
        return new(tokens, id => strings[id], new HashSet<int> { 1276, 1277 });
    }

    sealed class PassiveClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(1700000000);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new PassiveTimer();
        sealed class PassiveTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
