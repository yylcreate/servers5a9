using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using PvfLib;

internal static class EncodingAudit
{
    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    sealed record Finding(string Kind, string Text, string Hex);

    public static void Scan(string input, string output)
    {
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("编码审计目录已存在");
        Directory.CreateDirectory(output);
        using var archive = PvfArchive.Open(input, new PvfReadOptions { ChunkCacheBytes = 0, TextCacheBytes = 0 });
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pool = typeof(PvfArchive).GetField("strings", flags)!.GetValue(archive)!;
        byte[] ansi = (byte[])pool.GetType().GetField("ansi", flags)!.GetValue(pool)!;
        byte[] wide = (byte[])pool.GetType().GetField("wide", flags)!.GetValue(pool)!;
        var utf8 = new UTF8Encoding(false, true);
        var gb = Encoding.GetEncoding("gb18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var utf16 = new UnicodeEncoding(false, false, true);
        var seen = new HashSet<int>();
        var findings = new Dictionary<int, Finding>();
        var tags = new Dictionary<int, string>();
        var byTag = new Dictionary<string, long>(StringComparer.Ordinal);
        var byRoot = new Dictionary<string, long>(StringComparer.Ordinal);
        var byKind = new Dictionary<string, long>(StringComparer.Ordinal);
        using var eligible = new StreamWriter(Path.Combine(output, "eligible.jsonl"), false, new UTF8Encoding(false));
        using var unresolved = new StreamWriter(Path.Combine(output, "unresolved.jsonl"), false, new UTF8Encoding(false));
        using var placeholders = new StreamWriter(Path.Combine(output, "placeholder-names.jsonl"), false, new UTF8Encoding(false));
        int total = 0, scripts = 0, wideTextFiles = 0, filesWithEligible = 0, eligibleReferences = 0, unresolvedReferences = 0, placeholderReferences = 0;
        long stringReferences = 0;
        void Classify(int value)
        {
            if (value < 0) return;
            bool unicode = (value & 1) != 0;
            byte[] bytes = unicode ? wide : ansi;
            int start = unicode ? value - 1 : value / 2, step = unicode ? 2 : 1, end = start;
            if (start >= bytes.Length || unicode && (start & 1) != 0) throw new InvalidDataException("字符串引用越界或未对齐");
            while (end + step <= bytes.Length && (bytes[end] != 0 || unicode && bytes[end + 1] != 0)) end += step;
            if (end + step > bytes.Length) throw new InvalidDataException("字符串未终止");
            ReadOnlySpan<byte> raw = bytes.AsSpan(start, end - start);
            string text;
            try { text = (unicode ? (Encoding)utf16 : utf8).GetString(raw); }
            catch (DecoderFallbackException)
            {
                if (unicode) { findings.Add(value, new("invalid-utf16", archive.ResolveString(value), Convert.ToHexString(raw))); return; }
                try
                {
                    text = gb.GetString(raw);
                    if (gb.GetBytes(text).AsSpan().SequenceEqual(raw) && text == archive.ResolveString(value) && !text.Contains('\uFFFD'))
                        findings.Add(value, new("reversible-gb18030", text, Convert.ToHexString(raw)));
                    else findings.Add(value, new("non-roundtrip-gb18030", text, Convert.ToHexString(raw)));
                }
                catch (DecoderFallbackException) { findings.Add(value, new("invalid-ansi-bytes", archive.ResolveString(value), Convert.ToHexString(raw))); }
                return;
            }
            if (text.Contains('\uFFFD')) findings.Add(value, new("stored-replacement-character", text, Convert.ToHexString(raw)));
            else if (Regex.IsMatch(text, @"\Aname_\d+\z", RegexOptions.CultureInvariant)) findings.Add(value, new("placeholder-name", text, Convert.ToHexString(raw)));
        }
        archive.ScanRawFiles(archive.Files, (file, read) =>
        {
            total++;
            if (file.DataType == 1)
            {
                scripts++; byte[] raw = read();
                if (raw.Length % 5 != 0) throw new InvalidDataException("不完整token: " + file.Path);
                string tag = ""; var edits = new List<object>();
                for (int at = 0; at < raw.Length; at += 5)
                {
                    byte type = raw[at];
                    if (type is not (3 or 6)) continue;
                    int value = BitConverter.ToInt32(raw, at + 1); stringReferences++;
                    if (seen.Add(value)) Classify(value);
                    if (type == 3)
                    {
                        if (!tags.TryGetValue(value, out tag!)) tags.Add(value, tag = archive.ResolveString(value));
                    }
                    if (!findings.TryGetValue(value, out var finding)) continue;
                    if (finding.Kind == "reversible-gb18030" && type == 6)
                    {
                        eligibleReferences++;
                        byTag[tag] = byTag.GetValueOrDefault(tag) + 1;
                        string root = file.Path.Split('/')[0]; byRoot[root] = byRoot.GetValueOrDefault(root) + 1;
                        edits.Add(new { index = at / 5, type, value, field = tag, text = finding.Text, hex = finding.Hex });
                    }
                    else
                    {
                        var row = new { path = file.Path, index = at / 5, type, value, field = tag, kind = finding.Kind, text = finding.Text, hex = finding.Hex };
                        byKind[finding.Kind] = byKind.GetValueOrDefault(finding.Kind) + 1;
                        if (finding.Kind == "placeholder-name") { placeholderReferences++; placeholders.WriteLine(JsonSerializer.Serialize(row, Json)); }
                        else { unresolvedReferences++; unresolved.WriteLine(JsonSerializer.Serialize(row, Json)); }
                    }
                }
                if (edits.Count > 0)
                {
                    filesWithEligible++;
                    eligible.WriteLine(JsonSerializer.Serialize(new { path = file.Path, bytes = raw.Length, beforeSha256 = AuditDelta.Sha(raw), edits }, Json));
                }
            }
            else if (file.DataType == 3)
            {
                wideTextFiles++; byte[] raw = read();
                string? problem = null;
                try { if (utf16.GetString(raw).Contains('\uFFFD')) problem = "stored-replacement-character-in-text-file"; }
                catch (DecoderFallbackException) { problem = "invalid-utf16-text-file"; }
                if (problem is not null)
                {
                    unresolvedReferences++; byKind[problem] = byKind.GetValueOrDefault(problem) + 1;
                    unresolved.WriteLine(JsonSerializer.Serialize(new { path = file.Path, kind = problem, bytes = raw.Length, sha256 = AuditDelta.Sha(raw) }, Json));
                }
            }
            if (total % 400000 == 0) Console.WriteLine($"ENCODING {total} eligibleFiles={filesWithEligible} eligibleReferences={eligibleReferences}");
        });
        File.WriteAllText(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(new { archive.Format, archive.FileCount, total, scripts, wideTextFiles, stringReferences,
            uniqueReferences = seen.Count, uniqueFindings = findings.Values.GroupBy(x => x.Kind).ToDictionary(g => g.Key, g => g.Count()),
            filesWithEligible, eligibleReferences, unresolvedReferences, placeholderReferences, byKind, byTag, byRoot,
            sourceAnsiSha256 = AuditDelta.Sha(ansi), sourceWideSha256 = AuditDelta.Sha(wide), wholePvfDigestComputed = false }, new JsonSerializerOptions(Json) { WriteIndented = true }));
        Console.WriteLine($"PASS_ENCODING_SCAN total={total} eligibleFiles={filesWithEligible} eligibleReferences={eligibleReferences} unresolved={unresolvedReferences} placeholders={placeholderReferences}");
    }

    public static void Verify(string input, string output, string candidate, string planPath)
    {
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("语义审计输出已存在");
        var plan = JsonSerializer.Deserialize<DeltaPlan>(File.ReadAllText(planPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("差量清单为空");
        using var before = PvfArchive.Open(input, new PvfReadOptions { ChunkCacheBytes = 0, TextCacheBytes = 0 });
        using var after = PvfArchive.Open(candidate, new PvfReadOptions { ChunkCacheBytes = 16 * 1024 * 1024, TextCacheBytes = 0 });
        var expected = plan.Entries.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pool = typeof(PvfArchive).GetField("strings", flags)!.GetValue(before)!;
        byte[] ansi = (byte[])pool.GetType().GetField("ansi", flags)!.GetValue(pool)!;
        var gb = Encoding.GetEncoding("gb18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var utf8 = new UTF8Encoding(false, true);
        int files = 0, changedReferences = 0;
        before.ScanRawFiles(before.Files.Where(f => expected.ContainsKey(f.Path)), (file, read) =>
        {
            byte[] old = read(), next = after.ReadRaw(file.Path);
            var entry = expected[file.Path];
            if (old.Length != next.Length || old.Length % 5 != 0 || AuditDelta.Sha(old) != entry.BeforeSha256 || AuditDelta.Sha(next) != entry.AfterSha256)
                throw new InvalidDataException("编码修改长度或资源身份不符: " + file.Path);
            int changes = 0;
            for (int at = 0; at < old.Length; at += 5)
            {
                if (old[at] != next[at]) throw new InvalidDataException("token类型改变");
                int a = BitConverter.ToInt32(old, at + 1), b = BitConverter.ToInt32(next, at + 1);
                if (a == b) continue;
                if (old[at] != 6 || a < 0 || (a & 1) != 0 || (b & 1) != 1) throw new InvalidDataException("修改超出窄转宽引用范围");
                int start = a / 2, end = start;
                while (end < ansi.Length && ansi[end] != 0) end++;
                if (end == ansi.Length) throw new InvalidDataException("原始字符串未终止");
                var raw = ansi.AsSpan(start, end - start);
                bool validUtf8 = true;
                try { _ = utf8.GetCharCount(raw); } catch (DecoderFallbackException) { validUtf8 = false; }
                if (validUtf8) throw new InvalidDataException("原始引用不是旧编码");
                string recovered = gb.GetString(raw);
                if (!gb.GetBytes(recovered).AsSpan().SequenceEqual(raw) || recovered != before.ResolveString(a) || recovered != after.ResolveString(b))
                    throw new InvalidDataException("字符串内容没有严格保持");
                changes++;
            }
            if (changes != entry.Edits.Length) throw new InvalidDataException("实际引用变化数量不符");
            files++; changedReferences += changes;
        });
        if (files != expected.Count) throw new InvalidDataException("语义审计未覆盖全部差量");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "semantic-preservation.json"), JsonSerializer.Serialize(new { passed = true, files, changedReferences,
            sameTokenCountTypesOrderAndNonStringBits = true, exactStringTextPreserved = true, strictGb18030Roundtrip = true }, Json));
        Console.WriteLine($"PASS_ENCODING_SEMANTICS files={files} changedReferences={changedReferences}");
    }
}
