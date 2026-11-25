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
            string file = Path.Combine(directory, "raid-start.json");File.WriteAllText(file, JsonSerializer.Serialize(active with { StartMinimumOverride = 6 }));
            var configuration = new RaidStartConfiguration(directory, native, active);
            JsonElement Read() => JsonSerializer.SerializeToElement(configuration.Read());
            var first = Read();long revision = first.GetProperty("revision").GetInt64();
            That(first.GetProperty("minimum").GetInt32() == 1 && first.GetProperty("effectiveMinimum").GetInt32() == 1 &&
                !first.GetProperty("restartRequired").GetBoolean(), "旧人数配置不改变固定值或产生重启提示");
            configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = 1 }));var after = Read();
            var saved = JsonSerializer.Deserialize<RaidStartSettings>(File.ReadAllText(file))!;
            That(after.GetProperty("minimum").GetInt32() == 1 && after.GetProperty("effectiveMinimum").GetInt32() == 1 &&
                after.GetProperty("effective").GetString() == "fixed" && !after.GetProperty("restartRequired").GetBoolean(),
                "团本人数保存后仍报告固定值");
            That(saved is { StartMinimumOverride: 1, AntonFormalEntryEnabled: true, AntonRejoinEnabled: true, AntonPhaseProgressEnabled: false },
                "规范化旧配置时保留全部安徒恩开关");
            Reject<InvalidOperationException>(() => configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = 3 })), "旧团本配置版本不得覆盖");
            revision = after.GetProperty("revision").GetInt64();string before = File.ReadAllText(file);
            foreach (int invalid in new[] { 0, -1, 2, 9 }) Reject<InvalidDataException>(() => configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = invalid })), "拒绝修改固定人数");
            That(File.ReadAllText(file) == before, "非法人数拒绝不修改配置文件");
            File.WriteAllText(file, JsonSerializer.Serialize(saved with { StartMinimumOverride = 3 }));
            Reject<InvalidOperationException>(() => configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = 4 })), "外部修改文件推进版本，旧界面请求必须重读");
            revision = Read().GetProperty("revision").GetInt64();
            configuration.Save(revision, JsonSerializer.SerializeToElement(new { Minimum = (int?)null }));
            That(Read().GetProperty("minimum").GetInt32() == 1, "旧表单留空仍按固定人数");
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
