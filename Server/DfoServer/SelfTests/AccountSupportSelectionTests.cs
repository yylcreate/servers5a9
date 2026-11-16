using System.Collections.Immutable;
using DfoServer.Game.Settings;
using DfoServer.Development;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class AccountSupportSelectionTests
{
    internal static void RunCore()
    {
        var query = DevelopmentRequest.Parse("account support-owner account-support", "development-local");
        That(query.Action == DevelopmentAction.AccountSupport && !query.Writes && query.AccountSupportChange() is null,
            "账号支援查询复用账号作用域且保持纯读");
        var update = DevelopmentRequest.Parse("account-support 7 10,11", "support-owner");
        That(update.Writes && update.AccountSupportChange() is { Revision: 7 } parsed && parsed.CharacterIds.SequenceEqual(new ushort[] { 10, 11 }),
            "支援命令保留CAS版本和玩家顺序");
        That(DevelopmentRequest.Parse("account-support 8 off", "support-owner").AccountSupportChange() is
            { Revision: 8, CharacterIds.IsEmpty: true }, "清空支援使用显式off并携带版本");
        foreach (string command in new[] { "account-support 1", "account-support -1 off", "account-support 1 0",
            "account-support 1 10,10", "account-support 1 10,11,12,13", "account-support 1 65536", "account-support 1 10,", "account-support 1 +10" })
        {
            bool invalid = false;
            try { DevelopmentRequest.Parse(command, "support-owner"); } catch (InvalidDataException) { invalid = true; }
            That(invalid, "账号支援命令拒绝缺参、越界、重复、符号和空角色ID");
        }
        string directory = Path.Combine(Path.GetTempPath(), "s5a9-support-selection-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AccountSupportSelectionStore(directory);
            That(store.Read().IsEmpty && !Directory.Exists(directory), "首次读取账号支援不创建配置或玩家数据");
            var settings = new AccountSupportSelections(store.Read(), store.Write);
            var first = settings.Update("support-owner", 0, [10, 11]);
            That(first is { Revision: 1 } && first.CharacterIds.SequenceEqual(new ushort[] { 10, 11 }), "支援选择保持玩家顺序并提交新版本");
            That(settings.Update("support-owner", 0, [12]) is null && store.Read()["support-owner"] is { Revision: 1 } disk &&
                disk.CharacterIds.SequenceEqual(new ushort[] { 10, 11 }) && ReferenceEquals(settings.Read("support-owner"), first),
                "过期配置CAS拒绝且磁盘与内存保留已提交选择");
            That(new AccountSupportSelections(store.Read()).Read("support-owner").CharacterIds.SequenceEqual(new ushort[] { 10, 11 }),
                "重启读取稳定角色ID与顺序，不缓存战斗面板");
            That(settings.Read("support-other").Revision == 0 && settings.Read("SUPPORT-owner").CharacterIds.IsEmpty,
                "其他账号及不同稳定身份不会继承选择");
            var unchanged = settings.Update("support-owner", 1, [10, 11]);
            That(ReferenceEquals(unchanged, first), "相同选择不写盘或递增版本");
            foreach (ImmutableArray<ushort> invalid in new ImmutableArray<ushort>[] { default, [0], [10, 10], [10, 11, 12, 13] })
            {
                try { settings.Update("support-owner", 1, invalid); }
                catch (InvalidDataException) { That(settings.Read("support-owner") == first, "非法选择不得改变已提交快照"); continue; }
                throw new InvalidOperationException("非法支援选择未拒绝");
            }
            var failing = new AccountSupportSelections(store.Read(), _ => throw new IOException("injected write failure"));
            var beforeFailure = failing.Read("support-owner");
            bool failedWrite = false;
            try { failing.Update("support-owner", 1, [12]); }
            catch (IOException) { failedWrite = true; }
            That(failedWrite && ReferenceEquals(failing.Read("support-owner"), beforeFailure), "持久化失败不得先发布内存成功状态");
            var cleared = settings.Update("support-owner", 1, []);
            That(cleared is { Revision: 2, CharacterIds.IsEmpty: true } && store.Read()["support-owner"].Revision == 2,
                "清空仍保留版本，旧页面不能重新启用小号支援");
            File.WriteAllText(Path.Combine(directory, "account-support.json"), "[{\"Key\":\"a\",\"Value\":{\"Revision\":1,\"CharacterIds\":[1]}},{\"Key\":\"a\",\"Value\":{\"Revision\":2,\"CharacterIds\":[2]}}]");
            bool rejected = false;
            try { store.Read(); } catch (InvalidDataException) { rejected = true; }
            That(rejected, "磁盘重复账号不能静默覆盖任一选择");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
