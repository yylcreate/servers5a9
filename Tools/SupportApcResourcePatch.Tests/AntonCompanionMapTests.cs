using System.Text.Json;
using System.Text.Json.Nodes;
using PvfLib;

internal static class AntonCompanionMapTests
{
    internal static void Run(string pvf, string eligibility, string output)
    {
        int checks = 0;
        void Check(bool condition, string label)
        {
            checks++;
            if (!condition) throw new InvalidOperationException(label);
        }
        var root = JsonNode.Parse(File.ReadAllBytes(eligibility))!;
        var ids = root["definitions"]!.AsArray().Where(row => row!["source"]!.GetValue<string>() == "anton")
            .Select(row => row!["id"]!.GetValue<int>()).ToHashSet();
        Check(ids.Count == 14, "输入须有正式安徒恩14项来源");
        var originalAllowed = root["allowed"]!.AsObject();
        foreach (string path in originalAllowed.Where(row => !row.Value!.AsArray().Any(id => ids.Contains(id!.GetValue<int>())))
            .Select(row => row.Key).ToArray()) originalAllowed.Remove(path);
        Check(originalAllowed.Count > 0, "从完整资格材料收窄到正式安徒恩MAP");
        string scoped = output + ".eligibility.json";
        if (File.Exists(scoped)) throw new IOException("Scoped eligibility exists");
        File.WriteAllText(scoped, root.ToJsonString());
        using var source = PvfArchive.Open(pvf);
        PairedCompanionMapDelta.Write(source, pvf, scoped, output);
        using var delta = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "delta.json")));
        var entries = delta.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Check(entries.Length > 0, "实际输入产生非空资源差量");
        const string start = "map/210_close_blacksmoke/(0,0)32200_start.map";
        Check(entries.Any(row => row.GetProperty("path").GetString() == start), "补齐已取证的210起始房间");
        foreach (var entry in entries)
        {
            string path = entry.GetProperty("path").GetString()!;
            Check(originalAllowed.ContainsKey(path) && root["blocked"]![path] is null, "只改正式来源且不被禁止模式共用的MAP");
            var before = TemplateDelta.Read(source, path);
            var after = JsonSerializer.Deserialize<List<ScriptToken>>(entry.GetProperty("tokens"))!;
            var rows = MapMigration.Rows(source, path);
            int end = before.FindIndex(t => t is {Kind:3, Text:"[/ai character]"});
            var missing = new[] {74990, 19973}.Where(id => rows.All(row => row.Values[0] != id)).ToArray();
            Check(end >= 0 && after.Count == before.Count + missing.Length * 8, "只追加缺少的女性支援八字段行");
            Check(before.Take(end).SequenceEqual(after.Take(end)) && before.Skip(end).SequenceEqual(after.Skip(end + missing.Length * 8)), "所有原行ordinal和非演员token保留");
            var original = rows.First(row => row.Values[0] is 20900 or 9986);
            for (int n = 0; n < missing.Length; n++)
            {
                var added = after.Skip(end + n * 8).Take(8).ToArray();
                Check(added.Where(t => t.Kind == 0).Select(t => t.Value).SequenceEqual(new[] {missing[n]}.Concat(original.Values.Skip(1))) &&
                    added[4].Text == original.Faction && added[5].Text == original.Rank, "坐标、阵营和品级只克隆本图原支援行");
            }
            Check(entry.GetProperty("expected_before_sha256").GetString() == MapMigration.Hash(source.ReadRaw(path)), "逐MAP原raw摘要守卫");
        }
        // 真实缺块图保持不注入；共享禁止优先于allowed，均使用同一源归档。
        var guarded = root.DeepClone();
        guarded["allowed"]!["map/bordertown/292103105.map"] = new JsonArray(291100268);
        guarded["blocked"]![start] = new JsonArray(4000);
        using var guards = JsonDocument.Parse(guarded.ToJsonString());
        var guardedPaths = new List<string>();
        var result = PairedCompanionMapDelta.Prepare(source, guards.RootElement, [74990,19973], (path, _) => guardedPaths.Add(path));
        Check(!guardedPaths.Contains(start) && !guardedPaths.Contains("map/bordertown/292103105.map"), "共图禁止及本图无APC块时拒绝追加");
        Check(result.Skipped.Count > 0, "共享禁止保留跳过记录");
        Console.WriteLine($"PASS {checks} actual-resource Anton MAP checks; changedMaps={entries.Length}; delta only, no PVF writes");
    }
}
