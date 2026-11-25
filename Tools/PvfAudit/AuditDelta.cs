using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PvfLib;

internal sealed record TokenSpec(byte Type, int Value, string? NewWideText);
internal sealed record TokenEdit(int Index, int DeleteCount, TokenSpec[] Tokens);
internal sealed record DeltaEntry(string Path, string BeforeSha256, string Reason, TokenEdit[] Edits)
{
    public string? AfterSha256 { get; set; }
    public int BeforeBytes { get; set; }
    public int AfterBytes { get; set; }
}
internal sealed record DeltaPlan(string SourceAnsiSha256, string SourceWideSha256, string[] RequiredPaths, DeltaEntry[] Entries)
{
    public string? TargetWideSha256 { get; set; }
}

internal static class AuditDelta
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly PvfReadOptions ReadOptions = new() { ChunkCacheBytes = 16 * 1024 * 1024, TextCacheBytes = 0 };
    public static string Sha(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("清单为空");
    static void Save(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Json));
    static void NewDirectory(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException("输出目录已存在，拒绝覆盖: " + path);
        Directory.CreateDirectory(path);
    }

    public static void Apply(string input, string output, string planPath)
    {
        if (Path.GetFullPath(input).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)) throw new IOException("不能覆盖输入");
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("输出已存在");
        var plan = Read<DeltaPlan>(planPath);
        var packer = new ProtectedPacker(File.ReadAllBytes(input));
        if (Sha(packer.Ansi) != plan.SourceAnsiSha256 || Sha(packer.Wide) is var poolSha && poolSha != plan.SourceWideSha256 && poolSha != plan.TargetWideSha256)
            throw new InvalidDataException("字符串池身份不匹配；不能跨包盲复制 raw");
        using var archive = PvfArchive.Open(input, ReadOptions);
        foreach (string path in plan.RequiredPaths) if (!archive.Contains(path)) throw new InvalidDataException("缺少依赖: " + path);
        if (plan.Entries.Length == 0 || plan.Entries.Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Entries.Length)
            throw new InvalidDataException("差量为空或包含重复路径");

        var wanted = plan.Entries.SelectMany(e => e.Edits).SelectMany(e => e.Tokens).Where(t => t.NewWideText is not null).Select(t => t.NewWideText!).ToHashSet(StringComparer.Ordinal);
        if (wanted.Any(t => t.Contains('\0'))) throw new InvalidDataException("新增字符串含 NUL");
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        var strictWide = new UnicodeEncoding(false, false, true);
        for (int at = 0; at < packer.Wide.Length;)
        {
            int end = at;
            while (end + 2 <= packer.Wide.Length && (packer.Wide[end] != 0 || packer.Wide[end + 1] != 0)) end += 2;
            if (end + 2 > packer.Wide.Length) throw new InvalidDataException("原 Unicode 池未终止");
            string text = strictWide.GetString(packer.Wide, at, end - at);
            if (wanted.Contains(text)) values.TryAdd(text, at + 1);
            at = end + 2;
        }
        using var wide = new MemoryStream(); wide.Write(packer.Wide);
        int StringValue(string text)
        {
            if (values.TryGetValue(text, out int value)) return value;
            value = checked((int)wide.Length + 1); wide.Write(strictWide.GetBytes(text)); wide.WriteByte(0); wide.WriteByte(0);
            values.Add(text, value); return value;
        }
        var replacements = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var before = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int already = 0;
        foreach (var entry in plan.Entries)
        {
            byte[] raw = archive.ReadRaw(entry.Path); string hash = Sha(raw);
            if (hash == entry.AfterSha256) { already++; continue; }
            if (hash != entry.BeforeSha256 || raw.Length % 5 != 0) throw new InvalidDataException("目标资源发生冲突: " + entry.Path);
            using var result = new MemoryStream(); int at = 0;
            foreach (var edit in entry.Edits.OrderBy(e => e.Index))
            {
                if (edit.Index < at || edit.DeleteCount < 0 || (long)edit.Index + edit.DeleteCount > raw.Length / 5)
                    throw new InvalidDataException("token 编辑越界或重叠");
                result.Write(raw.AsSpan(at * 5, (edit.Index - at) * 5));
                foreach (var token in edit.Tokens)
                {
                    if (token.NewWideText is not null && token.Type is not (3 or 6)) throw new InvalidDataException("新增字符串 token 类型无效");
                    int value = token.NewWideText is null ? token.Value : StringValue(token.NewWideText);
                    if (token.Type is 3 or 6 && token.NewWideText is null) _ = archive.ResolveString(value);
                    result.WriteByte(token.Type); result.Write(BitConverter.GetBytes(value));
                }
                at = edit.Index + edit.DeleteCount;
            }
            result.Write(raw.AsSpan(at * 5)); byte[] changed = result.ToArray();
            if (changed.AsSpan().SequenceEqual(raw)) throw new InvalidDataException("差量没有改变目标");
            before.Add(entry.Path, raw); replacements.Add(entry.Path, changed);
            entry.BeforeBytes = raw.Length; entry.AfterBytes = changed.Length; entry.AfterSha256 = Sha(changed);
        }
        NewDirectory(output);
        if (replacements.Count == 0)
        {
            Save(Path.Combine(output, "idempotence.json"), new { passed = true, changed = 0, alreadyApplied = already });
            Console.WriteLine("PASS_IDEMPOTENCE changed=0 already=" + already); return;
        }
        string candidate = Path.Combine(output, "Script.fixed.pvf");
        byte[] targetWide = wide.ToArray();
        byte[] packed = packer.Repack(replacements, targetWide);
        using (var file = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(packed);
        // 落盘回读与清单逐项对应；完整保持审计由 compare 命令独立执行。
        using (var reread = PvfArchive.Open(candidate, ReadOptions))
        {
            foreach (var (path, expected) in replacements)
                if (!reread.ReadRaw(path).AsSpan().SequenceEqual(expected)) throw new InvalidDataException("候选回读不符: " + path);
        }
        Directory.CreateDirectory(Path.Combine(output, "raw"));
        foreach (var (path, raw) in replacements)
        {
            string name = path.Replace('/', '_');
            File.WriteAllBytes(Path.Combine(output, "raw", name + ".before.raw"), before[path]);
            File.WriteAllBytes(Path.Combine(output, "raw", name + ".after.raw"), raw);
        }
        plan.TargetWideSha256 = Sha(targetWide);
        Save(Path.Combine(output, "applied-plan.json"), plan);
        Save(Path.Combine(output, "pack-receipt.json"), new { input = Path.GetFullPath(input), candidate, changes = replacements.Count, alreadyApplied = already,
            fileCount = archive.FileCount, groupCount = archive.GroupCount, candidateBytes = packed.Length,
            originalWideBytes = packer.Wide.Length, targetWideBytes = targetWide.Length,
            splitOverlappingEntries = packer.SplitOverlappingEntries, overlapSamples = packer.OverlapSamples, wholePvfDigestComputed = false });
        Console.WriteLine("PASS_PACK changes=" + replacements.Count + " candidate=" + candidate);
    }

    public static void Compare(string input, string output, string candidate, string planPath)
    {
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("审计输出已存在");
        var plan = Read<DeltaPlan>(planPath);
        var expected = plan.Entries.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        using var source = PvfArchive.Open(input, ReadOptions);
        using var target = PvfArchive.Open(candidate, ReadOptions);
        if (source.Format != target.Format || source.FileCount != target.FileCount || source.GroupCount != target.GroupCount)
            throw new InvalidDataException("归档目录计数或格式变化");
        var leftPool = new ProtectedPacker(File.ReadAllBytes(input));
        var rightPool = new ProtectedPacker(File.ReadAllBytes(candidate));
        int touchedGroups = leftPool.VerifyPreservation(rightPool, expected.Keys);
        if (!leftPool.Ansi.AsSpan().SequenceEqual(rightPool.Ansi) || rightPool.Wide.Length < leftPool.Wide.Length ||
            !leftPool.Wide.AsSpan().SequenceEqual(rightPool.Wide.AsSpan(0, leftPool.Wide.Length))) throw new InvalidDataException("旧字符串池改变");
        int total = 0, changed = 0; long bytes = 0; var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        source.ScanRawFiles(source.Files, (file, read) =>
        {
            var other = target.FindFile(file.Path) ?? throw new InvalidDataException("资源缺失: " + file.Path);
            if (other.DataType != file.DataType) throw new InvalidDataException("资源类型改变");
            byte[] before = read(), after = target.ReadRaw(file.Path); bytes += before.Length; total++;
            if (expected.TryGetValue(file.Path, out var entry))
            {
                if (Sha(before) != entry.BeforeSha256 || Sha(after) != entry.AfterSha256) throw new InvalidDataException("清单资源内容不符: " + file.Path);
                found.Add(file.Path);
            }
            if (!before.AsSpan().SequenceEqual(after))
            {
                if (!expected.ContainsKey(file.Path)) throw new InvalidDataException("清单外资源改变: " + file.Path);
                changed++;
            }
            if (total % 400000 == 0) Console.WriteLine($"COMPARE {total} changed={changed}");
        });
        if (changed != expected.Count || found.Count != expected.Count) throw new InvalidDataException("差量条目计数不符");
        NewDirectory(output);
        Save(Path.Combine(output, "full-raw-comparison.json"), new { passed = true, total, changed, unchanged = total - changed, bytesCompared = bytes,
            samePathSetAndTypes = true, originalAnsiUnchanged = true, originalWidePrefixUnchanged = true,
            touchedGroups, untouchedCompressedGroups = source.GroupCount - touchedGroups, metadataIdentityPreserved = true,
            hashSectionUnchanged = true, ansiCompressedRecordUnchanged = true, nameTailUnchanged = true, wholePvfDigestComputed = false });
        Console.WriteLine($"PASS_COMPARE total={total} changed={changed} unchanged={total - changed}");
    }
}
