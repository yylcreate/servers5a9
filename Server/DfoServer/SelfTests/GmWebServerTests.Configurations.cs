using System.Net.Http.Json;
using System.Text.Json;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    static async Task VerifyConfigurationsAsync(HttpClient http, FakeData data, string directory)
    {
        data.RaidStart = new(directory, new GameWorld.Raids.RaidCatalog(System.Collections.Immutable.ImmutableDictionary<byte, GameWorld.Raids.RaidDefinition>.Empty
            .Add(1, new(1, "test", 8, 4, 2))), new Game.Raids.RaidStartSettings());
        async Task<JsonElement> Save(string name, long revision, string json, bool confirm = true)
        {
            using var configuration = JsonDocument.Parse(json);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/configurations/" + name)
            {
                Content = JsonContent.Create(new { expectedRevision = revision, configuration = configuration.RootElement, confirm })
            };
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        const string ai = """{"Enabled":true,"Rules":[{"DungeonId":0,"HitPoints":{"Multiplier":1.5}}]}""";
        var initial = (await http.GetFromJsonAsync<JsonElement>("/api/configurations/monster-ai")).GetProperty("data");
        var revision = initial.GetProperty("revision").GetInt64();
        TestCheck.That(!initial.GetProperty("enabled").GetBoolean() && initial.GetProperty("allDungeons").GetBoolean(),
            "运行配置从真实共享快照读取，包含全图能力");
        var missingConfirm = await Save("monster-ai", revision, ai, false);
        TestCheck.That(!missingConfirm.GetProperty("ok").GetBoolean() && !File.Exists(Path.Combine(directory, "monster-ai.json")),
            "缺少确认不能持久化或发布运行配置");
        var accepted = await Save("monster-ai", revision, ai);
        var after = accepted.GetProperty("data");
        var saved = File.ReadAllText(Path.Combine(directory, "monster-ai.json"));
        var snapshot = data.MonsterAi.Settings.Current;
        TestCheck.That(accepted.GetProperty("ok").GetBoolean() && after.GetProperty("revision").GetInt64() == revision + 1 &&
            snapshot.Enabled && snapshot.Rules.Single().HitPoints?.Multiplier == 1.5f,
            "配置通过服务端真实校验、持久化后发布游戏共用快照");
        var stale = await Save("monster-ai", revision, """{"Enabled":false,"Rules":[]}""");
        var invalid = await Save("monster-ai", revision + 1,
            """{"Enabled":true,"Rules":[{"DungeonId":0,"Warlike":{"Value":1,"Multiplier":2}}]}""");
        TestCheck.That(!stale.GetProperty("ok").GetBoolean() && !invalid.GetProperty("ok").GetBoolean() &&
            ReferenceEquals(snapshot, data.MonsterAi.Settings.Current) && File.ReadAllText(Path.Combine(directory, "monster-ai.json")) == saved,
            "过时版本及非法参数不改文件或游戏快照");
        var dropPath = Path.Combine(directory, "drop-control.json");
        Directory.CreateDirectory(dropPath);
        var beforeFailure = data.DropControl.Settings.Current;
        const string drop = """{"Enabled":true,"Rules":[{"Scope":"All","DungeonIds":[],"Multipliers":{"Gold":2}}]}""";
        var failed = await Save("drop-control", 0, drop);
        TestCheck.That(!failed.GetProperty("ok").GetBoolean() && ReferenceEquals(beforeFailure, data.DropControl.Settings.Current),
            "持久化失败不发布新掉落快照");
        Directory.Delete(dropPath);
        var activeDrop = await Save("drop-control", 0, drop);
        TestCheck.That(activeDrop.GetProperty("ok").GetBoolean() && data.DropControl.Settings.Current.Enabled &&
            data.DropControl.Settings.Current.Rules.Single().Multipliers.Gold == 2,
            "启用爆率调整后已配置规则直接生效，不依赖第二开关");
        var disabledDrop = await Save("drop-control", 1,
            """{"Enabled":false,"Rules":[{"Scope":"All","DungeonIds":[],"Multipliers":{"Gold":2}}]}""");
        TestCheck.That(disabledDrop.GetProperty("ok").GetBoolean() && !data.DropControl.Settings.Current.Enabled &&
            data.DropControl.Settings.Current.Rules.Length == 1, "关闭总开关保留规则并停用运行效果");
        var raidBefore = (await http.GetFromJsonAsync<JsonElement>("/api/configurations/raid-start")).GetProperty("data");
        var raidAfter = await Save("raid-start", raidBefore.GetProperty("revision").GetInt64(), "{\"Minimum\":1}");
        TestCheck.That(raidAfter.GetProperty("ok").GetBoolean() && raidAfter.GetProperty("data").GetProperty("minimum").GetInt32() == 1 &&
            raidAfter.GetProperty("data").GetProperty("effectiveMinimum").ValueKind == JsonValueKind.Null && raidAfter.GetProperty("data").GetProperty("restartRequired").GetBoolean(),
            "团本最小人数HTTP保存区分本次资源值与重启后值");
    }
}
