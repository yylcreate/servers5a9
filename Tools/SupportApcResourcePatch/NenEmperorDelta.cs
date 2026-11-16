using System.Text.Json;
using PvfLib;
using static TemplateDelta;

// 独立男气功模板复用支援公共AI、KEY、地图审批与随机整套档案；不改原人偶及共享SKL。
internal static class NenEmperorDelta
{
    internal const int BaseId = 36900;
    internal const float InitialDamageRate = 2.5f, DamageRate = 25f;
    const string DirectoryPath = "aicharacter/support/nenemperor/";
    const string ProfilePath = "etc/support_companion_profiles.etc";
    internal static readonly TemplateDefinition Definition = new(BaseId, "高调的木木",
        "aicharacter/atfighter/grief_nenmaster1/grief_nenmaster.aic", DirectoryPath + "nenemperor.aic", "atfighter", 1,
        [36,40,79,243,67,239,240,120,117,90,16,15,112,111,241,42], [114,242,78]);

    internal static void Write(PvfArchive source, string sourcePath, string outfitsPath, string eligibilityPath, string output)
    {
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Output already exists: " + output);
        using var outfits = JsonDocument.Parse(File.ReadAllBytes(outfitsPath));
        var sets = outfits.RootElement.GetProperty("sets").EnumerateArray().ToArray();
        if (outfits.RootElement.GetProperty("job").GetString() != "at fighter" || sets.Length != 25 ||
            outfits.RootElement.GetProperty("count").GetInt32() != sets.Length)
            throw new InvalidDataException("Expected the approved 25 complete male fighter rare sets");
        var entries = new Dictionary<string, object>(StringComparer.Ordinal);
        var dependencies = new Dictionary<string, string>(StringComparer.Ordinal);
        var registry = Read(source, "aicharacter/aicharacter.lst");
        if (registry.Count % 2 != 0 || Enumerable.Range(0, registry.Count / 2).Any(i =>
            registry[2 * i].Kind != 0 || registry[2 * i + 1].Kind != 6 || registry[2 * i].Value is >= BaseId and <= BaseId + 64))
            throw new InvalidDataException("Reserved male support identity is occupied or registry is malformed");
        var equipmentIndex = PvfItemIndex.Equipment(source.ReadTokens("equipment/equipment.lst"), source.ResolveString,
            path => source.FindFile(path)?.DataType == 1);
        var skills = new SortedDictionary<int, int>();
        var skillEvidence = new List<object>();
        var skillIndex = SkillIndex(source, Definition.Job);
        foreach (int id in Definition.Active.Concat(Definition.Passive)) Learn(id, 1);
        var template = Dependency(Definition.Source);
        var minimum = Section(source, template, "minimum info");
        if (minimum.Count < 6 || minimum[1].Kind != 0 || minimum[1].Value != 7 ||
            minimum[2].Value != 1 || minimum[3].Value != 2)
            throw new InvalidDataException("Source must be the real awakened male nen master");
        minimum[0] = ScriptToken.String(Definition.Name);
        minimum[5] = ScriptToken.Int(95);
        Replace(source, template, "minimum info", minimum);
        var light = Dependency("aicharacter/support/guangbing/guangbing.aic");
        foreach (string tag in new[] { "party member", "additional character status", "character status rate" })
            Replace(source, template, tag, Section(source, light, tag));
        Replace(source, template, "skill", skills.SelectMany(x => new[] { ScriptToken.Int(x.Key), ScriptToken.Int(x.Value) }));
        Replace(source, template, "quick skill", Definition.Active.Take(6).SelectMany(id => new[] { ScriptToken.Int(id), ScriptToken.Int(skills[id]) }));
        Replace(source, template, "key stream", Definition.Active.SelectMany(id => new[] { ScriptToken.String(""), ScriptToken.String($"support_{id}.key") })
            .Concat([ScriptToken.String(""), ScriptToken.String("support_attack.key")]));
        Replace(source, template, "ai pattern", new[] { "Event.ai", "DestinationSelect.ai", "Action.ai", "MoveMethod.ai" }.Select(ScriptToken.String));
        foreach (string tag in new[] { "custom skill level", "skill correction", "quick item", "skill data up" })
            Drop(source, template, tag);
        foreach (string tag in new[] { "USE FSM AI", "team status rate", "speech on situation", "limit passiveobject" })
            Drop(source, template, tag);
        RestoreNativeCooldown(source, template);
        Set(source, template, "think term", ScriptToken.Int(200));
        Set(source, template, "vision", ScriptToken.Int(0));
        Set(source, template, "warlike", ScriptToken.Int(100));
        // 仅专用念皇模板增强为首版伤害的十倍，不修改共享技能或冷却。
        Set(source, template, "attack damage rate", ScriptToken.Float(DamageRate));
        var combat = new List<ScriptToken>();
        var originalWear = Section(source, light, "equipment");
        if (originalWear.Count % 3 != 0 || originalWear.Any(t => t.Kind != 0)) throw new InvalidDataException("Malformed donor equipment");
        for (int i = 0; i < originalWear.Count; i += 3)
        {
            int id = originalWear[i].Value;
            if (!equipmentIndex.TryGetValue(id, out string? path)) throw new InvalidDataException("Unregistered combat item: " + id);
            if (path.Contains("/avatar/", StringComparison.Ordinal) || path.Contains("/at_avatar/", StringComparison.Ordinal)) continue;
            ValidateEquipment(path, rareAvatar: false);
            combat.AddRange(originalWear.GetRange(i, 3));
        }
        if (combat.Count != 36) throw new InvalidDataException("Expected a complete twelve-piece combat kit");
        var profiles = Read(source, ProfilePath);
        if (profiles.Any(t => t.Kind == 0 && t.Value is >= BaseId and <= BaseId + 64))
            throw new InvalidDataException("Reserved identity already occurs in profiles");
        var completeSets = new HashSet<string>(StringComparer.Ordinal);
        var report = new List<object>();
        for (int ordinal = 0; ordinal < sets.Length; ordinal++)
        {
            var set = sets[ordinal];
            string[] slots = set.GetProperty("slotOrder").EnumerateArray().Select(x => x.GetString()!).ToArray();
            string[] wanted = ["cap", "hair", "face", "neck", "coat", "pants", "belt", "shoes"];
            var items = set.GetProperty("items").EnumerateArray().ToArray();
            if (!slots.SequenceEqual(wanted) || items.Length != 8) throw new InvalidDataException("Incomplete rare avatar set");
            var wear = new List<ScriptToken>(combat);
            var itemIds = new List<int>();
            for (int part = 0; part < items.Length; part++)
            {
                var item = items[part];
                int id = item.GetProperty("itemId").GetInt32();
                string path = PvfArchive.NormalizePath(item.GetProperty("path").GetString()!);
                if (item.GetProperty("grade").GetInt32() != 3 || item.GetProperty("clone").GetBoolean() ||
                    !item.GetProperty("jobs").EnumerateArray().Any(x => x.GetString() == "at fighter") ||
                    !equipmentIndex.TryGetValue(id, out string? registered) || registered != path ||
                    !path.Contains("/at_avatar/" + slots[part] + "/", StringComparison.Ordinal))
                    throw new InvalidDataException("Unregistered, clone or mismatched rare part: " + id);
                ValidateEquipment(path, rareAvatar: true);
                wear.AddRange([ScriptToken.Int(id), ScriptToken.Int(2), ScriptToken.Int(0)]);
                itemIds.Add(id);
            }
            if (itemIds.Distinct().Count() != 8 || !completeSets.Add(string.Join(',', itemIds)))
                throw new InvalidDataException("Duplicate complete set or avatar part");
            var actor = new List<ScriptToken>(template);
            Replace(source, actor, "equipment", wear);
            int identity = BaseId + ordinal + 1;
            string pathForSet = DirectoryPath + "set-" + identity + ".aic";
            Add(pathForSet, actor);
            Register(identity, pathForSet);
            if (ordinal == 0) { Add(Definition.Target, actor); Register(BaseId, Definition.Target); }
            string setName = set.GetProperty("sourceName").GetString()! + " #" + itemIds[0];
            if (string.IsNullOrWhiteSpace(setName) || setName.Length > 80) throw new InvalidDataException("Invalid set label");
            profiles.AddRange([ScriptToken.Tag("[profile]"), ScriptToken.Int(BaseId), ScriptToken.String("entry"),
                ScriptToken.Int(identity), ScriptToken.String(setName), ScriptToken.Tag("[/profile]")]);
            report.Add(new { template_id = identity, set_name = setName, item_ids = itemIds, source_package = set.GetProperty("sourcePackage").GetString() });
        }
        Add("aicharacter/aicharacter.lst", registry);
        Add(ProfilePath, profiles);
        foreach (int skill in Definition.Active)
        {
            var key = new List<ScriptToken> { ScriptToken.Tag("[input]"), ScriptToken.String("target current direction"),
                ScriptToken.Int(30), ScriptToken.String("time"), ScriptToken.Int(30),
                ScriptToken.Tag("[input]"), ScriptToken.String("skill:" + skill), ScriptToken.Int(30), ScriptToken.String("time"), ScriptToken.Int(100) };
            // 风雷失败后依旧衔接普攻回能；骑虎与二觉按原技能KEY的输入形式补连续攻击。
            if (skill is 241 or 67 or 243)
                key.AddRange([ScriptToken.Tag("[input]"), ScriptToken.String("x"), ScriptToken.Int(30), ScriptToken.String("time"), ScriptToken.Int(skill == 241 ? 600 : 2500)]);
            Add(DirectoryPath + "key/support_" + skill + ".key", key);
        }
        Add(DirectoryPath + "key/support_attack.key", AiPrograms.BasicAttack());
        Add(DirectoryPath + "ai/event.ai", Dependency("aicharacter/priest/heal_soldier/ai/event.ai"));
        foreach (var (name, program) in AiPrograms.Action(Definition)) Add(DirectoryPath + "ai/" + name, program);
        foreach (string leaf in new[] { "destinationselect.ai", "movemethod.ai" })
            Add(DirectoryPath + "ai/" + leaf, AiPrograms.Escort(source, "aicharacter/priest/heal_soldier/ai/" + leaf, Definition));
        using var eligibility = JsonDocument.Parse(File.ReadAllBytes(eligibilityPath));
        var (mapEvidence, skipped) = PairedCompanionMapDelta.Prepare(source, eligibility.RootElement, [BaseId], Add);
        Directory.CreateDirectory(output);
        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(Path.Combine(output, "delta.json"), JsonSerializer.Serialize(new { schema = "support-profile-delta-v1", entries = entries.Values }, options));
        File.WriteAllText(Path.Combine(output, "nen-emperor-report.json"), JsonSerializer.Serialize(new
        {
            source = Path.GetFullPath(sourcePath), source_read_only = true, whole_pvf_hash_computed = false,
            base_id = BaseId, templates = report, skills = skillEvidence, dependencies,
            map_approval_source = eligibility.RootElement.GetProperty("pvf").GetString(),
            map_approval_reused_paths = Path.GetFullPath(eligibilityPath), maps = mapEvidence, skipped,
            attack_damage_rate = DamageRate, damage_share_target = .20, runtime_gameplay = "pending"
        }, options));
        Console.WriteLine($"NEN_EMPEROR_DELTA templates={sets.Length + 1} completeSets={sets.Length} skills={skills.Count} maps={mapEvidence.Count} resources={entries.Count}; source read-only; gameplay pending");

        List<ScriptToken> Dependency(string path)
        {
            dependencies[path] = MapMigration.Hash(source.ReadRaw(path));
            return Read(source, path);
        }
        void Add(string path, List<ScriptToken> tokens)
        {
            if (!entries.TryAdd(path, new { path, data_type = 1, append = !source.Contains(path),
                expected_before_sha256 = source.Contains(path) ? MapMigration.Hash(source.ReadRaw(path)) : null, tokens }))
                throw new InvalidDataException("Duplicate generated resource: " + path);
        }
        void Register(int id, string path) => registry.AddRange([ScriptToken.Int(id), ScriptToken.String(path["aicharacter/".Length..])]);
        void Learn(int id, int prerequisite)
        {
            if (skills.TryGetValue(id, out int old) && old >= prerequisite) return;
            if (!skillIndex.TryGetValue(id, out string? path)) throw new InvalidDataException("Unknown male skill: " + id);
            var raw = Dependency(path);
            int Scalar(string tag, int fallback) => Section(source, raw, tag).FirstOrDefault(t => t.Kind == 0)?.Value ?? fallback;
            int required = Scalar("required level", 1), interval = Scalar("required level range", 0), maximum = Scalar("maximum level", 1);
            if (required > 95 || maximum < 1) throw new InvalidDataException("Skill exceeds supported level: " + path);
            int natural = interval > 0 ? Math.Max(1, (95 - required) / interval + 1) : 1;
            int learned = Math.Min(maximum, natural + (Definition.Active.Contains(id) ? 15 : 0));
            var table = Section(source, raw, "level info");
            if (table.Count > 1 && table[0].Kind == 0 && table[0].Value > 0)
            {
                int width = table[0].Value;
                if ((table.Count - 1) % width != 0) throw new InvalidDataException("Malformed skill table: " + path);
                learned = Math.Min(learned, (table.Count - 1) / width);
            }
            learned = Math.Max(learned, prerequisite);
            if (learned is < 1 or > 255 || learned > maximum) throw new InvalidDataException("Invalid learned level: " + path);
            skills[id] = learned;
            skillEvidence.Add(new { id, path, natural, learned, required, maximum });
            var requiredSkills = Section(source, raw, "pre required skill");
            if (requiredSkills.Count % 2 != 0 || requiredSkills.Any(t => t.Kind != 0)) throw new InvalidDataException("Malformed prerequisites: " + path);
            for (int i = 0; i < requiredSkills.Count; i += 2)
                if (requiredSkills[i].Value > 0) Learn(requiredSkills[i].Value, requiredSkills[i + 1].Value);
        }
        void ValidateEquipment(string path, bool rareAvatar)
        {
            var raw = Dependency(path);
            var jobs = Section(source, raw, "usable job");
            if (!jobs.Any(t => t.Text is "[all]" or "[at fighter]"))
                throw new InvalidDataException("Combat or avatar item excludes male fighter: " + path);
            if (rareAvatar)
            {
                var grade = Section(source, raw, "grade");
                if (grade.Count != 1 || grade[0].Kind != 0 || grade[0].Value != 3)
                    throw new InvalidDataException("Avatar item is not rare: " + path);
            }
        }
    }

    // NPC供体带无冷却标记及旧命名KEY的覆盖表，不能随专用支援模板继承。
    internal static void RestoreNativeCooldown(PvfArchive source, List<ScriptToken> tokens)
    {
        Drop(source, tokens, "no cooltime");
        Drop(source, tokens, "key cooltime");
    }

    internal static void WriteRepair(PvfArchive source, string output, bool boostDamage = false)
    {
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Output already exists: " + output);
        var registry = Read(source, "aicharacter/aicharacter.lst");
        if (registry.Count % 2 != 0) throw new InvalidDataException("Malformed AIC registry");
        var paths = Enumerable.Range(0, registry.Count / 2).ToDictionary(i => registry[2 * i].Value,
            i => PvfArchive.NormalizePath("aicharacter/" + registry[2 * i + 1].Text));
        var profiles = new PvfTokenDocument(source.ReadTokens(ProfilePath), source.ResolveString);
        if (!profiles.Diagnostics.IsEmpty || profiles.Sections.Where(row => row.Name == "profile").Any(row =>
            !row.IsBlock || row.Values.Length != 4 || row.Values[0].Type != 0 || row.Values[2].Type != 0))
            throw new InvalidDataException("Malformed support profiles");
        var ids = profiles.Sections.Where(row => row.Name == "profile" && row.Values[0].Value == BaseId)
            .Select(row => row.Values[2].Value).Order().ToArray();
        if (!ids.SequenceEqual(Enumerable.Range(BaseId + 1, 25))) throw new InvalidDataException("Expected the registered 25 complete male support variants");
        var entries = new List<object>();
        var audit = new List<object>();
        foreach (int id in ids.Prepend(BaseId))
        {
            if (!paths.TryGetValue(id, out string? path) || !path.StartsWith(DirectoryPath, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected male support path: " + id);
            var tokens = Read(source, path);
            var minimum = Section(source, tokens, "minimum info");
            if (minimum.Count < 6 || minimum[1].Value != 7 || minimum[2].Value != 1 || minimum[5].Value != 95)
                throw new InvalidDataException("Male support identity changed: " + id);
            bool noCooldown = tokens.Any(t => t.Kind == 3 && t.Text == "[no cooltime]");
            bool oldKeyCooldown = tokens.Any(t => t.Kind == 3 && t.Text == "[key cooltime]");
            float beforeRate = 0;
            bool changed;
            if (boostDamage)
            {
                if (noCooldown || oldKeyCooldown) throw new InvalidDataException("Native cooldown repair must precede damage boost: " + id);
                var rate = Section(source, tokens, "attack damage rate");
                if (rate.Count != 1 || rate[0].Kind != 2 ||
                    rate[0].Value != BitConverter.SingleToInt32Bits(InitialDamageRate) &&
                    rate[0].Value != BitConverter.SingleToInt32Bits(DamageRate))
                    throw new InvalidDataException("Unexpected male support damage rate: " + id);
                beforeRate = BitConverter.Int32BitsToSingle(rate[0].Value);
                changed = beforeRate != DamageRate;
                Set(source, tokens, "attack damage rate", ScriptToken.Float(DamageRate));
            }
            else
            {
                RestoreNativeCooldown(source, tokens);
                changed = noCooldown || oldKeyCooldown;
            }
            if (changed)
                entries.Add(new { path, data_type = 1, append = false,
                    expected_before_sha256 = MapMigration.Hash(source.ReadRaw(path)), tokens });
            audit.Add(new { id, path, removed_no_cooltime = !boostDamage && noCooldown,
                removed_old_key_cooltime = !boostDamage && oldKeyCooldown,
                before_damage_rate = beforeRate, target_damage_rate = boostDamage ? DamageRate : 0 });
        }
        var peerIds = profiles.Sections.Where(row => row.Name == "profile" && row.Values[0].Value != BaseId)
            .Select(row => row.Values[2].Value).Concat(TemplateDelta.Definitions.Select(d => d.Id)).Distinct().Order();
        var peers = peerIds.Select(id =>
        {
            string path = paths[id];
            var tokens = Read(source, path);
            return new { id, path, no_cooltime = tokens.Any(t => t.Kind == 3 && t.Text == "[no cooltime]") };
        }).ToArray();
        Directory.CreateDirectory(output);
        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(Path.Combine(output, "delta.json"), JsonSerializer.Serialize(new { schema = "support-profile-delta-v1", entries }, options));
        File.WriteAllText(Path.Combine(output, boostDamage ? "damage-report.json" : "cooldown-report.json"), JsonSerializer.Serialize(new { templates = audit, peers,
            resources = entries.Count, native_skill_cooldowns_preserved = true, whole_pvf_hash_computed = false }, options));
        Console.WriteLine($"NEN_{(boostDamage ? "DAMAGE_BOOST" : "COOLDOWN_REPAIR")} templates={audit.Count} changed={entries.Count} peers={peers.Length} peerNoCooldown={peers.Count(p => p.no_cooltime)}; source read-only");
    }
}
