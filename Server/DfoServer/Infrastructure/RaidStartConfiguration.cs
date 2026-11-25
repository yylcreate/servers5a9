using System.Text.Json;
using System.Text.Json.Serialization;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;

namespace DfoServer.Infrastructure;

// 人数固定，保留旧 GM 读写协议与配置版本检查。
internal sealed class RaidStartConfiguration(string directory, RaidCatalog native, RaidStartSettings active)
{
    readonly object gate = new();
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    sealed record Change(int? Minimum);
    RaidStartSettings configured = active;
    readonly RaidStartSettings running = active;
    string? lastText;
    bool initialized;
    long revision;
    string FilePath => Path.Combine(directory, "raid-start.json");

    void Refresh()
    {
        string? text = null;
        try
        {
            using var stream = File.OpenRead(FilePath);
            if (stream.Length > 65536) throw new InvalidDataException("团本开战配置不能超过64KiB");
            using var reader = new StreamReader(stream);text = reader.ReadToEnd();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        if (initialized && text == lastText) return;
        var next = text is null ? new RaidStartSettings() : JsonSerializer.Deserialize<RaidStartSettings>(text, Json)
            ?? throw new InvalidDataException("团本配置不能为空");
        configured = next with { StartMinimumOverride = RaidStartSettings.Minimum };
        lastText = text;initialized = true;revision++;
    }
    public object Read()
    {
        lock (gate)
        {
            Refresh();
            return new { revision, minimum = RaidStartSettings.Minimum, effectiveMinimum = RaidStartSettings.Minimum,
                maximum = native.Definitions.Count == 0 ? 0 : RaidStartSettings.Minimum,
                restartRequired = configured != (running with { StartMinimumOverride = RaidStartSettings.Minimum }), effective = "fixed",
                raids = native.Definitions.Values.OrderBy(row => row.Type).Select(row => new { row.Type, StartMinimum = RaidStartSettings.Minimum, row.MemberMax }) };
        }
    }
    public object Save(long expectedRevision, JsonElement configuration)
    {
        lock (gate)
        {
            Refresh();
            if (expectedRevision != revision) throw new InvalidOperationException("团本配置已变化，请重新读取");
            var change = configuration.Deserialize<Change>(Json) ?? throw new InvalidDataException("团本人数配置不能为空");
            if (native.Definitions.Count == 0) throw new InvalidOperationException("当前资源没有可用攻坚队定义");
            if (change.Minimum is { } value && value != RaidStartSettings.Minimum)
                throw new InvalidDataException("团本开战最低人数固定为 1");
            string text = JsonSerializer.Serialize(configured, Json);
            if (lastText == text) return Read();
            RuntimeConfigurationFile.Write(directory, "raid-start.json", text);
            lastText = text;revision++;
            return Read();
        }
    }
}
