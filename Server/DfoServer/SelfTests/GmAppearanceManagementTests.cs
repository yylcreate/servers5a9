using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GmAppearanceManagementTests
{
    public static void RunResources(TownCatalog towns, PvfArchive pvf, ItemResources resources)
    {
        int checks = Count;
        string path = Path.Combine(Path.GetTempPath(), "gm-appearance-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var repository = new CharacterRepository(path);var owners = new AccountOwners();
            var management = new GmAppearanceManagement(repository, owners, resources.Items, resources.Skins, resources.GoldLimits, resources.EpicPieces);
            using (var owner = owners.Acquire("appearance-gm", static () => { }))
                repository.Create(owner, new NewCharacter("AppearHero", towns.Room, towns.InitialReturn));
            Character Current()
            {
                using var owner = owners.Acquire("appearance-gm", static () => { });return repository.LoadCharacter(owner, 0);
            }
            GmAppearanceChange Change(string mode, int[]? weapons = null, int[]? avatars = null)
            {
                var current = Current();
                return new("appearance-gm", current.Name, current.Id, current.Revision, mode, weapons ?? [], avatars ?? [], true, new([], [], []));
            }
            int weapon = resources.Skins.Weapons.Keys.First(id => resources.Items.Get(id) is { Kind: ItemKind.Equipment, Jobs: var jobs } && (jobs & 1) != 0);
            var first = Change("job", [weapon]);var firstReceipt = JsonSerializer.SerializeToElement(management.Write(first));
            var saved = Current();
            That(saved.Inventory.Skins.Owned.Contains(weapon) && saved.Revision > first.Revision && saved.Revision == firstReceipt.GetProperty("Revision").GetInt64(), "武器幻化和角色版本经原库存事务一次提交");
            Reject<InvalidOperationException>(() => management.Write(first), "外观旧角色版本不得覆盖新存档");
            Reject<InvalidOperationException>(() => management.Write(Change("extra") with { CharacterId = 65535 }), "同名角色仍需核对真实角色编号");
            Reject<InvalidDataException>(() => management.Write(Change("job", [int.MaxValue])), "本地伪造或过期外观编号由服务端模板拒绝");
            Reject<ArgumentException>(() => management.Write(Change("extra") with { Cosmetics = null }), "缺少计划不得退回到全目录发放");
            Reject<InvalidDataException>(() => management.Write(Change("extra") with { Cosmetics = new([1], [], []) }), "拒绝原生默认字体");
            Reject<ArgumentException>(() => management.Write(Change("expand") with { Cosmetics = new([], [30000], []) }), "扩容不能携带外观编号");
            int font = resources.Skins.DamageFonts.First(id => id > 1);
            int cutscene = resources.Skins.Cutscenes.First(id => id != 30000);
            management.Write(Change("extra") with { Cosmetics = new([font], [cutscene], []) });
            That(Current().Inventory.Skins.DamageFonts.Select(row => row.SkinId).SequenceEqual([font]) &&
                Current().Inventory.Skins.Cutscenes.Select(row => row.SkinId).SequenceEqual([cutscene]),
                "只发放计划内字体与插画，保留已选外观");
            using (var online = owners.Acquire("appearance-gm", static () => { }))
                Reject<InvalidOperationException>(() => management.Read("appearance-gm", "AppearHero"), "外观路径不能顶掉在线账号owner");
            using (var owner = owners.Acquire("appearance-gm", static () => { }))
            {
                var before = repository.LoadCharacter(owner, 0);var skins = before.Inventory.Skins with { Selected = weapon };
                if (resources.Skins.PartyFrames.FirstOrDefault(id => id != 20000) is > 0 and var frame)
                    skins = skins with { PartyFrames = [new(frame, 123456789)], SelectedPartyFrame = frame };
                var after = before.Inventory with { Skins = skins };
                repository.Save(owner, before, before.Position, before.Return, new(before.Inventory, after, "seed_appearance"));
            }
            management.Write(Change("reset"));var reset = Current();
            That(reset.Inventory.Skins.Owned.Contains(weapon) && reset.Inventory.Skins.Selected == weapon, "清理重复外观始终保留当前已选武器");
            int frameId = reset.Inventory.Skins.SelectedPartyFrame;
            management.Write(Change("partyFrames") with { Cosmetics = new([], [], [frameId]) });var frames = Current();
            That(frames.Inventory.Skins.PartyFrames.All(row => !resources.Skins.PartyFrames.Contains(row.SkinId) || row.ExpiresAt == 0) &&
                frames.Inventory.Skins.SelectedPartyFrame == reset.Inventory.Skins.SelectedPartyFrame, "边框限时所有权升级永久并保持当前选择");
            management.Write(Change("emoticons"));management.Write(Change("expand"));
            That(Current().Inventory.AvatarExpansion == 315, "装扮栏按原库存扩容上限提交");
            long revision = Current().Revision;management.Write(Change("expand"));
            That(Current().Revision == revision, "重复扩容无变化时不推进角色版本");
            int avatar = PvfScript.List(pvf.ReadText("equipment/equipment.lst")).Where(row => row.Value.Contains("swordman/avatar/weapon/", StringComparison.OrdinalIgnoreCase))
                .Select(row => row.Key).First(id => resources.Items.Get(id) is { Kind: ItemKind.Avatar, EquipmentSlot: 10, Jobs: var jobs } && (jobs & 1) != 0);
            management.Write(Change("avatar", avatars: [avatar]));var granted = Current();
            That(granted.Inventory.Items.Count(item => item.Core.ItemId == avatar) == 1 &&
                granted.Inventory.Items.Single(item => item.Core.ItemId == avatar).Avatar is not null, "武器装扮使用真实模板详情和持久UID发放");
            management.Write(Change("avatar", avatars: [avatar]));
            That(Current().Inventory.Items.Count(item => item.Core.ItemId == avatar) == 1, "已经拥有的武器装扮不重复发放");
            var priorStorage = Current();
            using (var online = owners.Acquire("appearance-gm", static () => { }))
                Reject<InvalidOperationException>(() => management.Write(new("appearance-gm", priorStorage.Name, priorStorage.Id,
                    priorStorage.Revision, "clearStorage", [], [], true)), "清空幻化不能顶掉在线账号");
            var clear = Change("clearStorage");
            management.Write(clear);
            var cleared = Current();
            That(cleared.Inventory.Skins.Same(SkinStorageState.Empty) &&
                cleared.Inventory.AccountSkins.Same(priorStorage.Inventory.AccountSkins) &&
                cleared.Inventory.Items.Count(item => item.Core.ItemId == avatar) == 1 && cleared.Inventory.AvatarExpansion == 315,
                "清空整个角色幻化仓后回读无所有权或已选外观，账号仓和实体装扮保持");
            management.Write(Change("clearStorage"));
            That(Current().Revision == cleared.Revision, "重复清空幻化无需写盘");
            using var db = new SqliteConnection("Data Source=" + path);db.Open();using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER reject_appearance BEFORE UPDATE OF revision ON characters BEGIN SELECT RAISE(ABORT,'injected appearance failure'); END";command.ExecuteNonQuery();
            var beforeFailure = Current();
            Reject<SqliteException>(() => management.Write(Change("job", [resources.Skins.Weapons.Keys.First(id => id != weapon && resources.Items.Get(id) is { Kind: ItemKind.Equipment, Jobs: var jobs } && (jobs & 1) != 0)])), "角色版本提交失败必须回滚外观更改");
            That(Current().Revision == beforeFailure.Revision && Current().Inventory.Skins.Same(beforeFailure.Inventory.Skins), "失败后外观和角色版本整体保持");
            Console.WriteLine($"PASS {Count - checks} 外观GM模板、owner、CAS、永久所有权、装扮详情与原库存回滚断言");
        }
        finally { SqliteConnection.ClearAllPools();foreach (string suffix in new[] { "", "-wal", "-shm" }) if (File.Exists(path + suffix)) File.Delete(path + suffix); }
    }
    static void Reject<T>(Action action, string message) where T : Exception
    {
        bool rejected = false;try { action(); } catch (T) { rejected = true; }That(rejected, message);
    }
}
