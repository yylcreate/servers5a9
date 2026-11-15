using System.Text.Json;
using PvfLib;
using static TemplateDelta;

// 在当前固定念皇上补齐念气罩，保留已发布的输出KEY序号及所有模板数值。
internal static class NenEmperorUtilityDelta
{
    const string Root = "aicharacter/support/nenemperor/";
    internal static void Write(PvfArchive source, string output)
    {
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Output already exists: " + output);
        var definition = NenEmperorDelta.Definition;
        var registry = Read(source, "aicharacter/aicharacter.lst");
        if (registry.Count % 2 != 0) throw new InvalidDataException("Malformed AIC registry");
        var paths = Enumerable.Range(0, registry.Count / 2).ToDictionary(i => registry[2 * i].Value,
            i => PvfArchive.NormalizePath("aicharacter/" + registry[2 * i + 1].Text));
        var index = SkillIndex(source, definition.Job);
        if (index.GetValueOrDefault(42) != "skill/atfighter/nenguard.skl") throw new InvalidDataException("Unexpected shield skill identity");
        var shield = Read(source, index[42]);
        var maximum = Section(source, shield, "maximum level");
        var prerequisite = Section(source, shield, "pre required skill");
        if (maximum.Count != 1 || maximum[0].Value != 20 || prerequisite.Count != 2 ||
            prerequisite[0].Value != 8 || prerequisite[1].Value != 1)
            throw new InvalidDataException("Unexpected native shield learning contract");
        var entries = new List<object>();
        Dictionary<int, int>? ordinals = null;
        int attack = -1;
        foreach (int id in Enumerable.Range(NenEmperorDelta.BaseId, 26))
        {
            if (!paths.TryGetValue(id, out string? path) || !path.StartsWith(Root, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected support identity: " + id);
            var tokens = Read(source, path);
            var minimum = Section(source, tokens, "minimum info");
            if (minimum.Count < 6 || minimum[1].Value != 7 || minimum[2].Value != 1 || minimum[5].Value != 95)
                throw new InvalidDataException("Unexpected support profession: " + id);
            var skills = Pairs(source, tokens, "skill");
            skills[42] = Math.Max(skills.GetValueOrDefault(42), maximum[0].Value);
            skills[8] = Math.Max(skills.GetValueOrDefault(8), 1);
            Replace(source, tokens, "skill", skills.OrderBy(p => p.Key).SelectMany(p => new[] { ScriptToken.Int(p.Key), ScriptToken.Int(p.Value) }));
            var keys = Section(source, tokens, "key stream");
            if (keys.Count % 2 != 0 || keys.Any(t => t.Kind != 6)) throw new InvalidDataException("Malformed support KEY stream");
            var map = new Dictionary<int, int>();
            int currentAttack = -1;
            for (int i = 0; i < keys.Count; i += 2)
            {
                if (keys[i].Text != "") throw new InvalidDataException("Unexpected support KEY directory");
                string leaf = keys[i + 1].Text ?? "";
                if (leaf == "support_attack.key") currentAttack = i / 2;
                else if (leaf.StartsWith("support_", StringComparison.Ordinal) && leaf.EndsWith(".key", StringComparison.Ordinal) &&
                    int.TryParse(leaf[8..^4], out int skill)) map.Add(skill, i / 2);
                else throw new InvalidDataException("Unexpected support KEY: " + leaf);
            }
            if (!map.ContainsKey(42))
            {
                map.Add(42, keys.Count / 2);
                keys.AddRange([ScriptToken.String(""), ScriptToken.String("support_42.key")]);
            }
            if (currentAttack < 0 || !map.Keys.Order().SequenceEqual(definition.Active.Order()))
                throw new InvalidDataException("Unexpected support active KEY set");
            if (ordinals is not null && (attack != currentAttack || !ordinals.OrderBy(p => p.Key).SequenceEqual(map.OrderBy(p => p.Key))))
                throw new InvalidDataException("Support variants disagree on KEY ordinals");
            ordinals = map; attack = currentAttack;
            Replace(source, tokens, "key stream", keys);
            Add(path, tokens);
        }
        foreach (var (leaf, program) in AiPrograms.Action(definition, skillOrdinals: ordinals, basicAttackOrdinal: attack))
            Add(Root + "ai/" + leaf, program);
        Add(Root + "key/support_42.key", [ScriptToken.Tag("[input]"), ScriptToken.String("target current direction"),
            ScriptToken.Int(30), ScriptToken.String("time"), ScriptToken.Int(30), ScriptToken.Tag("[input]"),
            ScriptToken.String("skill:42"), ScriptToken.Int(30), ScriptToken.String("time"), ScriptToken.Int(100)]);
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "delta.json"), JsonSerializer.Serialize(new { schema = "support-profile-delta-v1", entries }, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(output, "utilities-report.json"), JsonSerializer.Serialize(new { templates = 26, shieldSkill = 42,
            shieldLearnedLevel = 20, prerequisiteSkill = 8, basicAttackOrdinal = attack, activeOrdinals = ordinals,
            resources = entries.Count, nativeCooldownsPreserved = true, wholePvfHashComputed = false }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"NEN_UTILITIES templates=26 shield=42 attackOrdinal={attack} resources={entries.Count}; source read-only");

        void Add(string path, List<ScriptToken> tokens)
        {
            if (source.Contains(path) && Equivalent(Read(source, path), tokens)) return;
            entries.Add(new { path, data_type = 1, append = !source.Contains(path),
                expected_before_sha256 = source.Contains(path) ? MapMigration.Hash(source.ReadRaw(path)) : null, tokens });
        }
    }
    static bool Equivalent(List<ScriptToken> left, List<ScriptToken> right) => left.Count == right.Count &&
        left.Zip(right).All(pair => pair.First.Kind == pair.Second.Kind && (pair.First.Kind is 3 or 6
            ? pair.First.Text == pair.Second.Text : pair.First.Value == pair.Second.Value));
}
