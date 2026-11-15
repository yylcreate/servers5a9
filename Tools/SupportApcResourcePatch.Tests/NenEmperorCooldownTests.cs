using System.Text;
using System.Text.Json;
using PvfLib;

internal static class NenEmperorCooldownTests
{
    internal static void Run(string beforePath, string afterPath, string output)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var before = PvfArchive.Open(beforePath);
        using var after = PvfArchive.Open(afterPath);
        int checks = 0;
        void Check(bool valid, string message) { ++checks; if (!valid) throw new InvalidDataException(message); }
        var registry = TemplateDelta.Read(before, "aicharacter/aicharacter.lst");
        var paths = Enumerable.Range(0, registry.Count / 2).ToDictionary(i => registry[2 * i].Value,
            i => PvfArchive.NormalizePath("aicharacter/" + registry[2 * i + 1].Text));
        foreach (int id in Enumerable.Range(36900, 26))
        {
            var old = TemplateDelta.Read(before, paths[id]);
            var current = TemplateDelta.Read(after, paths[id]);
            Check(!current.Any(t => t.Kind == 3 && t.Text is "[no cooltime]" or "[key cooltime]" or "[/key cooltime]"), "NPC cooldown bypass remains: " + id);
            NenEmperorDelta.RestoreNativeCooldown(before, old);
            Check(Equal(old, current), "Non-cooldown token changed: " + id);
            NenEmperorDelta.RestoreNativeCooldown(after, current);
            Check(Equal(old, current), "Cooldown repair must be idempotent: " + id);
        }
        var profiles = new PvfTokenDocument(before.ReadTokens("etc/support_companion_profiles.etc"), before.ResolveString);
        var peers = profiles.Sections.Where(s => s.Name == "profile" && s.Values[0].Value != 36900)
            .Select(s => s.Values[2].Value).Concat(TemplateDelta.Definitions.Select(d => d.Id)).Distinct().ToArray();
        foreach (int id in peers)
            Check(before.ReadRaw(paths[id]).AsSpan().SequenceEqual(after.ReadRaw(paths[id])), "Other support changed: " + id);
        foreach (string path in new[] { "aicharacter/aicharacter.lst", "etc/support_companion_profiles.etc",
            "aicharacter/atfighter/grief_nenmaster1/grief_nenmaster.aic", "skill/atfighter/glancethehost.skl",
            "skill/atfighter/nenflower.skl", "aicharacter/support/nenemperor/ai/action.ai",
            "aicharacter/support/nenemperor/key/support_243.key" })
            Check(before.ReadRaw(path).AsSpan().SequenceEqual(after.ReadRaw(path)), "Registry, NPC, skill, AI or KEY changed: " + path);
        Check(before.FileCount == after.FileCount, "Resource count changed");
        var second = TemplateDelta.Section(after, TemplateDelta.Read(after, "skill/atfighter/glancethehost.skl"), "cool time");
        Check(second.Count == 2 && second.All(t => t.Kind == 0 && t.Value == 180000), "Second awakening native cooldown must remain 180s");
        File.WriteAllText(output, JsonSerializer.Serialize(new { passed = true, checks, templates = 26, peers = peers.Length,
            secondAwakeningCooldownMs = 180000, gameStarted = false, wholePvfHashComputed = false }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS male support native cooldowns: {checks} checks; 26 templates; {peers.Length} peer templates preserved");
    }

    static bool Equal(List<ScriptToken> a, List<ScriptToken> b) => a.Count == b.Count &&
        a.Zip(b).All(pair => pair.First.Kind == pair.Second.Kind && (pair.First.Kind is 3 or 6
            ? pair.First.Text == pair.Second.Text : pair.First.Value == pair.Second.Value));
}
