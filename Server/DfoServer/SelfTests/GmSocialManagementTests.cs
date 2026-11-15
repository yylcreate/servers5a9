using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.Game.Marriage;
using DfoServer.GameWorld.Guilds;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Marriage;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GmSocialManagementTests
{
    public static void RunResources(TownCatalog towns, PvfArchive pvf, ItemCatalog items)
    {
        int checks = Count;
        string path = Path.Combine(Path.GetTempPath(), "gm-social-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var repository = new CharacterRepository(path);var owners = new AccountOwners();
            var npcs = new GuildNpcCatalog(pvf);var wedding = MarriageCatalog.Load(pvf);var notices = new List<GuildManagementCommit>();
            var management = new GmSocialManagement(repository, repository, owners, npcs, wedding, items, notices.Add);
            Character hero, partner;
            using (var owner = owners.Acquire("social-a", static () => { })) hero = repository.Create(owner, new NewCharacter("SocialHero", towns.Room, towns.InitialReturn));
            using (var owner = owners.Acquire("social-b", static () => { })) partner = repository.Create(owner, new NewCharacter("SocialPair", towns.Room, towns.InitialReturn));
            GmSocialSnapshot Read() => repository.ReadGmSocial("social-a", "SocialHero");
            GmSocialChange Change(string operation, GmSocialSnapshot state) => new("social-a", "SocialHero", true, operation,
                state.Character.CharacterId, state.Character.Revision, state.Guild?.Id, state.Guild?.Revision, state.Marriage?.Id.ToString("N"),
                state.Marriage?.Revision, null, null, null, null, null, null, null, null);
            void Write(GmSocialChange change) => management.Write(change.Account, change.Name, change);
            using var db = new SqliteConnection("Data Source=" + path);db.Open();using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix) VALUES(1,'Before','socialguild',$hero,1);
                INSERT INTO guild_members(guild_id,character_id,grade,contribution,joined_at_unix) VALUES(1,$hero,1,10,1);
                INSERT INTO guild_npc_progress(guild_id,npc_id,level,contract_until) VALUES(1,$npc,1,123456);
                """;
            command.Parameters.AddWithValue("$hero", hero.Id);command.Parameters.AddWithValue("$npc", npcs.Definitions.First(row => row.Contract).Id);command.ExecuteNonQuery();
            var initial = Read();
            Reject<InvalidOperationException>(() => repository.ReadGmSocial("other", "SocialHero"), "公会婚姻只读投影不得跨账号读取");
            using (var online = owners.Acquire("social-a", static () => { }))
            {
                That(JsonSerializer.Serialize(management.Read("social-a", "SocialHero")).Contains("Before"), "公会婚姻投影允许在线读取且不装载背包");
                Reject<InvalidOperationException>(() => Write(Change("guild-values", initial) with { Mode = "set", PublicFunds = 1 }), "公会修改拒绝接管在线owner");
            }
            Write(Change("guild-values", initial) with { Mode = "set", Level = 10, Tier = 4, PublicFunds = 50, Crystal = 20, Contribution = 30 });
            var values = Read();
            That(values.Guild is { Level: 10, Tier: 4, PublicFunds: 50, Crystal: 20, Contribution: 30 } && values.Guild.Revision > initial.Guild!.Revision && notices.Count == 1,
                "公会数值与个人贡献整笔提交并推进共享公会版本，提交后发布刷新");
            Reject<InvalidOperationException>(() => Write(Change("guild-name", initial) with { NewName = "Stale" }), "过期公会版本不能改名");
            Write(Change("guild-name", values) with { NewName = "测试公会" });
            var renamed = Read();
            That(renamed.Guild!.Name == "测试公会" && renamed.Guild.Address == "socialguild" && renamed.Guild.Id == values.Guild!.Id, "公会改名保留编号地址和成员");
            Write(Change("guild-npcs-max", renamed));var maxed = Read();
            That(maxed.Guild!.Npcs.Length == npcs.Definitions.Count && maxed.Guild.Npcs.All(row => row.Level == npcs.Find(row.Id)!.Levels.Max(level => level.Level) && row.UpgradeTarget == 0 && row.UpgradeUntil == 0) &&
                maxed.Guild.Npcs.Single(row => row.Id == npcs.Definitions.First(npc => npc.Contract).Id).ContractUntil == 123456,
                "公会NPC满级使用各自真实上限并保留契约期限");
            command.CommandText = "CREATE TRIGGER reject_gm_social BEFORE UPDATE ON guild_settings BEGIN SELECT RAISE(ABORT,'injected guild revision failure'); END";command.ExecuteNonQuery();
            Reject<SqliteException>(() => Write(Change("guild-values", maxed) with { Mode = "add", PublicFunds = 1, Contribution = 2 }), "公会版本更新失败须整笔回滚");
            That(Read().Guild is { PublicFunds: 50, Contribution: 30 } && Read().Guild!.Revision == maxed.Guild.Revision, "SQL失败后公会资金贡献及版本保持");
            command.CommandText = "DROP TRIGGER reject_gm_social";command.ExecuteNonQuery();

            var candidates = wedding.RoomPositions.Keys.Select(position => new { Position = position,
                Rows = wedding.Furniture.Values.Where(row => row.Placements.Any(place => place.PositionId == position))
                    .OrderBy(row => items.Get(row.ItemId).ShopPrice.Materials.Sum(material => (long)material.Count)).ThenByDescending(row => row.ItemId).ToArray() })
                .First(row => row.Rows.Length > 1 && items.Get(row.Rows.First().ItemId).ShopPrice.Materials.Sum(material => (long)material.Count) <
                    items.Get(row.Rows.Last().ItemId).ShopPrice.Materials.Sum(material => (long)material.Count));
            int oldItem = candidates.Rows.First().ItemId;
            var marriage = MarriageDirectRules.Create(Guid.NewGuid(), 3001, hero.Id, partner.Id, true, false, 1000) with
            { Furniture = ImmutableDictionary<ushort, MarriageFurnitureStack>.Empty.Add(checked((ushort)candidates.Position), new(oldItem, 1)) };
            using (var first = owners.Acquire("social-a", static () => { }))
            using (var second = owners.Acquire("social-b", static () => { })) repository.CommitDirectMarriage(first, second, hero, partner, marriage);
            var married = Read();
            using (var online = owners.Acquire("social-b", static () => { }))
                Reject<InvalidOperationException>(() => Write(Change("marriage-max", married)), "配偶在线时婚房婚戒整次拒绝");
            That(Read().Marriage!.Revision == marriage.Revision, "配偶在线拒绝不推进婚姻聚合");
            command.CommandText = "CREATE TRIGGER reject_gm_marriage BEFORE UPDATE ON marriage_records BEGIN SELECT RAISE(ABORT,'injected marriage failure'); END";command.ExecuteNonQuery();
            Reject<SqliteException>(() => Write(Change("marriage-max", married)), "婚戒婚房SQL失败须整笔回滚");
            That(repository.FindMarriage(hero.Id)!.Revision == marriage.Revision && repository.FindMarriage(hero.Id)!.Storage.Count == 0, "婚姻SQL失败不残留婚房或储物变更");
            command.CommandText = "DROP TRIGGER reject_gm_marriage";command.ExecuteNonQuery();
            Write(Change("marriage-max", married));var decorated = Read().Marriage!;
            That(decorated.RingLevel == wedding.Rings.Keys.Max() && decorated.Revision == marriage.Revision + 1 &&
                decorated.Furniture.Count >= marriage.Furniture.Count && decorated.Storage.Values.Any(row => row.ItemId == oldItem),
                "婚戒和婚房按实际资源同笔提交，替换家具存回储物格");
            Reject<InvalidOperationException>(() => Write(Change("marriage-max", married)), "过期婚姻版本不能重放");
            var full = decorated with { Revision = decorated.Revision + 1, Furniture = marriage.Furniture,
                Storage = Enumerable.Range(0, MarriageCoupleRules.StorageSlots).ToImmutableDictionary(slot => checked((ushort)slot), _ => new MarriageFurnitureStack(candidates.Rows.Last().ItemId, 1)) };
            repository.CommitMarriageSettlement(decorated, full);
            Reject<InvalidOperationException>(() => Write(Change("marriage-max", Read())), "储物格满且无法保存替换家具时整次拒绝");
            That(repository.FindMarriage(hero.Id)!.Revision == full.Revision, "储物格满拒绝后婚戒家具及版本保持");
            Console.WriteLine($"PASS {Count - checks} 公会婚姻GM账号身份、CAS、原生资源、资产保持及SQL回滚断言");
        }
        finally { SqliteConnection.ClearAllPools();foreach (string suffix in new[] { "", "-wal", "-shm" }) if (File.Exists(path + suffix)) File.Delete(path + suffix); }
    }
    static void Reject<T>(Action action, string message) where T : Exception
    { bool rejected = false;try { action(); } catch (T) { rejected = true; }That(rejected, message); }
}
