using System.Text;
using System.Text.Json;
using PvfLib;

internal static class NenEmperorUtilityTests
{
    internal static void Run(string beforePath, string afterPath, string output)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var before = PvfArchive.Open(beforePath);
        using var after = PvfArchive.Open(afterPath);
        int checks = 0;
        void Check(bool valid, string message) { ++checks; if (!valid) throw new InvalidDataException(message); }
        const string root = "aicharacter/support/nenemperor/";
        var registry = TemplateDelta.Read(before, "aicharacter/aicharacter.lst");
        var paths = Enumerable.Range(0, registry.Count / 2).ToDictionary(i => registry[2 * i].Value,
            i => PvfArchive.NormalizePath("aicharacter/" + registry[2 * i + 1].Text));
        foreach (int id in Enumerable.Range(36900, 26))
        {
            var old = TemplateDelta.Read(before, paths[id]);
            var current = TemplateDelta.Read(after, paths[id]);
            var learned = TemplateDelta.Pairs(after, current, "skill");
            Check(learned.GetValueOrDefault(42) == 20 && learned.GetValueOrDefault(8) >= 1, "Shield and prerequisite must be learned: " + id);
            var keys = TemplateDelta.Section(after, current, "key stream");
            var oldKeys = TemplateDelta.Section(before, old, "key stream");
            Check(keys.Count == oldKeys.Count + 2 && Equal(oldKeys, keys[..oldKeys.Count]), "Published output KEY ordinals must remain unchanged: " + id);
            Check(keys[^2].Text == "" && keys[^1].Text == "support_42.key", "Shield KEY must be appended: " + id);
            var oldSkills = TemplateDelta.Pairs(before, old, "skill");
            Check(oldSkills.All(pair => learned.GetValueOrDefault(pair.Key) == pair.Value), "Existing learned skills must remain unchanged: " + id);
            TemplateDelta.Replace(before, old, "skill", TemplateDelta.Section(after, current, "skill"));
            TemplateDelta.Replace(before, old, "key stream", keys);
            Check(Equal(old, current), "Unrelated template stats, cooldowns or appearance changed: " + id);
            Check(!current.Any(t => t.Text == "[no cooltime]"), "Native cooldown bypass must not return: " + id);
        }
        var definition = NenEmperorDelta.Definition;
        var ordinals = definition.Active.Where(skill => skill != 42).Select((skill, index) => (skill, index))
            .ToDictionary(pair => pair.skill, pair => pair.index);
        ordinals.Add(42, 16);
        var programs = AiPrograms.Action(definition, skillOrdinals: ordinals, basicAttackOrdinal: 15);
        foreach (var (leaf, expected) in programs)
            Check(Equal(expected, TemplateDelta.Read(after, root + "ai/" + leaf)), "Written AI differs from intended graph: " + leaf);
        // 按实际落盘的AI回放，覆盖空房、冷却、已有罩子及觉醒优先级。
        var replay = new DecisionReplay(programs.ToDictionary(pair => pair.Key,
            pair => TemplateDelta.Read(after, root + "ai/" + pair.Key)), definition) { Party = true };
        replay.Skills.UnionWith(definition.Active);
        replay.Active.UnionWith([36, 40, 79, 241]);
        Check(replay.Run() == -1, "Empty room must not waste shield or awakenings");
        replay.Enemy = new(50, 20, 3);
        Check(replay.Run() == 16, "Ready shield must precede offensive awakenings");
        replay.Skills.Remove(42);
        Check(replay.Run() == 3, "Shield on cooldown must allow second awakening");
        replay.Skills.Add(42); replay.Active.Add(42);
        Check(replay.Run() == 3, "Existing shield must not be recast");
        replay.Active.Remove(42);
        replay.Skills.Clear();
        Check(replay.Run() == 15, "Unavailable skills must preserve published basic attack ordinal");
        replay.Skills.UnionWith([36, 42]); replay.Active.Remove(36);
        Check(replay.Run() == 0, "Missing self BUFF must precede shield");
        foreach (string path in new[] { "skill/atfighter/nenguard.skl", "skill/atfighter/glancethehost.skl",
            "etc/support_companion_profiles.etc", "aicharacter/aicharacter.lst", root + "key/support_attack.key", root + "key/support_243.key" })
            Check(before.ReadRaw(path).AsSpan().SequenceEqual(after.ReadRaw(path)), "Shared skill or published identity changed: " + path);
        var key = TemplateDelta.Read(after, root + "key/support_42.key");
        Check(key.Any(token => token.Text == "skill:42"), "Shield KEY must request native skill42");
        Check(after.FileCount == before.FileCount + 2, "Only shield KEY and one added AI rule may be appended");
        File.WriteAllText(output, JsonSerializer.Serialize(new { passed = true, checks, templates = 26,
            shieldSkill = 42, shieldLevel = 20, outputOrdinalsPreserved = true, gameStarted = false,
            wholePvfHashComputed = false }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS male support shield: {checks} checks; 26 templates; native cooldowns and output ordinals preserved");
    }
    static bool Equal(List<ScriptToken> a, List<ScriptToken> b) => a.Count == b.Count &&
        a.Zip(b).All(pair => pair.First.Kind == pair.Second.Kind && (pair.First.Kind is 3 or 6
            ? pair.First.Text == pair.Second.Text : pair.First.Value == pair.Second.Value));
}
