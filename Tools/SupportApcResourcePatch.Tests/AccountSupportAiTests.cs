using System.Globalization;
using System.Text.Json;

internal static class AccountSupportAiTests
{
    // 按生成的KEY实际顺序验证AI返回值，防止供体模板的普攻空位令技能串位。
    internal static void Run(string deltaPath, string reportPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(deltaPath));
        var entries = document.RootElement.GetProperty("entries").EnumerateArray()
            .ToDictionary(row => row.GetProperty("path").GetString()!, row => row.GetProperty("tokens").EnumerateArray().ToArray());
        int checks = 0, actors = 0;
        void Check(bool value, string name)
        {
            checks++;
            if (!value) throw new InvalidDataException(name);
        }
        static string? Text(JsonElement token) => token.GetProperty("Text").GetString();
        static int Number(JsonElement token) => token.GetProperty("Value").GetInt32();
        foreach (var (path, actor) in entries.Where(pair => pair.Key.EndsWith("/account.aic", StringComparison.Ordinal)))
        {
            actors++;
            string directory = path[..path.LastIndexOf('/')];
            int start = Array.FindIndex(actor, token => Text(token) == "[key stream]") + 1;
            Check(start > 0, path + ": KEY stream exists");
            var keys = new List<int>();
            for (int at = start; at < actor.Length && actor[at].GetProperty("Kind").GetInt32() != 3; at += 2)
            {
                Check(at + 1 < actor.Length, path + ": complete KEY pair");
                string key = Text(actor[at + 1])!;
                Check(entries.ContainsKey(directory + "/key/" + key), path + ": KEY resource exists");
                keys.Add(key == "support_attack.key" ? -1 :
                    int.Parse(key["support_".Length..^".key".Length], CultureInfo.InvariantCulture));
            }
            Check(keys.Count > 1 && keys[^1] == -1 && keys.Distinct().Count() == keys.Count, path + ": unique skill KEYs and final basic attack");
            var seen = new HashSet<int>();
            int jobOrdinal = directory.Split('/')[3] switch
            { "priest" => 0, "fighter" => 1, "atpriest" => 2, "mage" => 3, "atfighter" => 4,
                _ => throw new InvalidDataException("Unknown account support profession") };
            var automatic = AccountSupportDelta.Automatic[jobOrdinal].ToHashSet();
            var decisions = new List<(int Rule, int Skill)>();
            foreach (var (aiPath, tokens) in entries.Where(pair => pair.Key.StartsWith(directory + "/ai/", StringComparison.Ordinal)))
            {
                var stack = new Stack<int?>();
                int? skill = null;
                for (int at = 0; at < tokens.Length; at++)
                {
                    string? text = Text(tokens[at]);
                    if (text == "[think]")
                    {
                        stack.Push(skill);
                        if (at + 2 < tokens.Length && Text(tokens[at + 1]) == "[check use skill]")
                        {
                            skill = Number(tokens[at + 2]);
                            string leaf = aiPath[(aiPath.LastIndexOf('/') + 1)..];
                            if (leaf.StartsWith("support_rule_", StringComparison.Ordinal))
                                decisions.Add((int.Parse(leaf["support_rule_".Length..^3], CultureInfo.InvariantCulture), skill.Value));
                            if ((jobOrdinal, skill.Value) is (0, 84) or (2, 33) or (3, 343))
                                Check(!tokens.Any(token => Text(token) is "enemy number of in attack area()" or "is target in attack area()"),
                                    aiPath + ": chat support awakening can be prepared without enemies");
                        }
                    }
                    if (text == "[/think]")
                    {
                        Check(stack.Count > 0, aiPath + ": balanced decision graph");
                        skill = stack.Pop();
                    }
                    if (text == "[import ai]")
                        Check(at + 1 < tokens.Length && entries.ContainsKey(directory + "/ai/" + Text(tokens[at + 1])), aiPath + ": import resolves");
                    if (text != "[return]") continue;
                    Check(at + 1 < tokens.Length, aiPath + ": return value exists");
                    int ordinal = Number(tokens[at + 1]);
                    Check(ordinal >= -1 && ordinal < keys.Count, aiPath + ": return within KEY stream");
                    if (ordinal < 0 || !skill.HasValue) continue;
                    Check(keys[ordinal] == skill.Value, aiPath + ": ready skill matches actual KEY ordinal");
                    seen.Add(skill.Value);
                }
                Check(stack.Count == 0, aiPath + ": closed decision graph");
            }
            Check(keys.Where(key => key >= 0).All(seen.Contains), path + ": every active skill has a decision");
            int lastAutomatic = decisions.Where(pair => automatic.Contains(pair.Skill)).Max(pair => pair.Rule);
            int firstOutput = decisions.Where(pair => !automatic.Contains(pair.Skill)).Min(pair => pair.Rule);
            Check(lastAutomatic < firstOutput, path + ": all learned automatic utilities precede shortcut damage and awakenings");
            if (directory.EndsWith("/atfighter", StringComparison.Ordinal)) Check(seen.Contains(42), path + ": shield is reachable");

            int baseId = jobOrdinal switch { 0 => 20900, 1 => 9986, 2 => 74990, 3 => 19973, 4 => 36900, _ => throw new InvalidDataException() };
            var definition = baseId == 36900 ? new TemplateDefinition(36900, "账号男气功", "", "", "atfighter", 1, [], []) :
                TemplateDelta.Definitions.Single(row => row.Id == baseId);
            var programs = entries.Where(pair => pair.Key.StartsWith(directory + "/ai/", StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key[(pair.Key.LastIndexOf('/') + 1)..],
                    pair => pair.Value.Select(token => JsonSerializer.Deserialize<ScriptToken>(token)!).ToList());
            DecisionReplay Replay(int skill) => new(programs, definition) { Party = true, Enemy = new(50, 20, 2), Skills = [skill] };
            // 重放实际差量中的规则，区别于只核对返回序号；常驻状态不得被下一次思考关掉。
            int[][] toggles = [[175,176,180,258], [40,79,175,176,180], [175,176,180], [37,175,176,180], [30,36,40,79,175,176,180,241]];
            foreach (int skill in toggles[jobOrdinal])
            {
                Check(keys.Contains(skill) && automatic.Contains(skill), path + ": learned self utility is automatic");
                var replay = Replay(skill);
                Check(replay.Run() == keys.IndexOf(skill), path + ": inactive self utility is cast");
                replay.Active.Add(skill);
                Check(replay.Run() == keys.Count - 1, path + ": active self utility permits combat without toggling off");
                replay.Active.Clear(); replay.Skills.Clear();
                Check(replay.Run() == keys.Count - 1, path + ": unavailable self utility does not block combat");
                replay.Enemy = null;
                Check(replay.Run() == -1, path + ": empty room does not produce an attack");
            }
            (int Skill, int Hp)[][] heals = [[(51,70),(26,80),(239,60)], [], [(3,70),(32,55)], [(367,70),(339,50),(341,35)], []];
            foreach (var (skill, hp) in heals[jobOrdinal])
            {
                var replay = Replay(skill);
                Check(replay.Run() == keys.Count - 1, path + ": healthy party does not consume healing");
                replay.Hp = hp - 1;
                Check(replay.Run() == keys.IndexOf(skill), path + ": low health reaches learned healing");
                replay.Hp = hp;
                Check(replay.Run() == keys.Count - 1, path + ": healing threshold boundary is respected");
            }
            if (jobOrdinal == 0)
            {
                var replay = Replay(239); replay.Hp = 20; replay.Active.Add(239);
                Check(replay.Run() == keys.Count - 1, path + ": active holy sanctuary is not detonated by repeated healing");
                replay.Active.Clear();
                Check(replay.Run() == keys.IndexOf(239), path + ": completed holy sanctuary may heal again when ready");
            }
        }
        Check(actors == 5, "Five supported professions");
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new { status = "passed", checks, actors, gameStarted = false }));
        Console.WriteLine($"ACCOUNT_SUPPORT_AI_OK checks={checks} actors={actors}");
    }
}
