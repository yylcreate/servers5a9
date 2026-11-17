using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using DfoServer.Infrastructure;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class RaidStartConfigurationTests
{
    public static void Run()
    {
        int checks = Count;string directory = Path.Combine(Path.GetTempPath(), "raid-start-gm-" + Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var native = new RaidCatalog(ImmutableDictionary<byte, RaidDefinition>.Empty.Add(0, new(0, "test", 20, 12, 2)).Add(1, new(1, "test", 8, 4, 2)));
            var active = new RaidStartSettings { AntonFormalEntryEnabled = true, AntonRejoinEnabled = true, StartMinimumOverride = 1 };
            string file = Path.Combine(directory, "raid-start.json");File.WriteAllText(file, JsonSerializer.Serialize(active));
            var configuration = new RaidStartConfiguration(directory, native, active);
            JsonElement Read() => JsonSerializer.SerializeToElement(configuration.Read());
            var first = Read();long revision = first.GetProperty("revision").GetInt64();
            configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = 2 }));var after = Read();
            var saved = JsonSerializer.Deserialize<RaidStartSettings>(File.ReadAllText(file))!;
            That(after.GetProperty("minimum").GetInt32() == 2 && after.GetProperty("effectiveMinimum").GetInt32() == 1 && after.GetProperty("restartRequired").GetBoolean(),
                "团本人数保存后明确区分当前生效值及下次启动值");
            That(saved is { AntonFormalEntryEnabled: true, AntonRejoinEnabled: true, AntonPhaseProgressEnabled: false }, "修改人数保留全部原安徒恩开关");
            Reject<InvalidOperationException>(() => configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = 3 })), "旧团本配置版本不得覆盖");
            revision = after.GetProperty("revision").GetInt64();string before = File.ReadAllText(file);
            foreach (int invalid in new[] { 0, -1, 9 }) Reject<InvalidDataException>(() => configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = invalid })), "最小人数须满足所有团本真实容量");
            That(File.ReadAllText(file) == before, "非法人数拒绝不修改配置文件");
            File.WriteAllText(file, JsonSerializer.Serialize(saved with { StartMinimumOverride = 3 }));
            Reject<InvalidOperationException>(() => configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = 4 })), "外部修改文件推进版本，旧界面请求必须重读");
            revision = Read().GetProperty("revision").GetInt64();
            configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = (int?)null }));
            That(Read().GetProperty("minimum").ValueKind == JsonValueKind.Null, "留空人数恢复按各团本原生资源");
            File.WriteAllText(file, "{\"unknown\":1}");
            Reject<JsonException>(() => configuration.Read(), "未知配置键明确拒绝，不覆盖异常文件");
            That(File.ReadAllText(file) == "{\"unknown\":1}", "读取损坏配置保持原文件便于修复");
            Console.WriteLine($"PASS {Count - checks} 团本人数当前值、持久化、CAS、资源上限及配置保持断言");
        }
        finally { Directory.Delete(directory, true); }
    }
    static void Reject<T>(Action action, string message) where T : Exception
    { bool rejected = false;try { action(); } catch (T) { rejected = true; }That(rejected, message); }
}
