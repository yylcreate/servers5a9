using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PvfLib;

if (args.Length == 2 && args[0] == "selftest") { PackerTests.Run(args[1]); return; }
if (args.Length < 3) throw new ArgumentException("用法：PvfAudit COMMAND INPUT OUTPUT [PATH ...]");
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
if (args[0] == "apply") { AuditDelta.Apply(args[1], args[2], args[3]); return; }
if (args[0] == "compare") { AuditDelta.Compare(args[1], args[2], args[3], args[4]); return; }
if (args[0] == "encoding-scan") { EncodingAudit.Scan(args[1], args[2]); return; }
if (args[0] == "verify-encoding") { EncodingAudit.Verify(args[1], args[2], args[3], args[4]); return; }
var json = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
using var archive = PvfArchive.Open(args[1], new PvfReadOptions { ChunkCacheBytes = 16 * 1024 * 1024, TextCacheBytes = 0 });
Directory.CreateDirectory(args[2]);
string Sha(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
void Save(string name, object value) => File.WriteAllText(Path.Combine(args[2], name), JsonSerializer.Serialize(value, json));
if (args[0] is "dump" or "pools")
{
    // 仅供取证：不修改库或字符串池；同时导出池内原始字节，避免把有损展示当作原始资源。
    var flags = BindingFlags.Instance | BindingFlags.NonPublic;
    var pool = typeof(PvfArchive).GetField("strings", flags)!.GetValue(archive)!;
    byte[] ansi = (byte[])pool.GetType().GetField("ansi", flags)!.GetValue(pool)!;
    byte[] wide = (byte[])pool.GetType().GetField("wide", flags)!.GetValue(pool)!;
    Save("string-pools.json", new { ansiBytes = ansi.Length, wideBytes = wide.Length, ansiSha256 = Sha(ansi), wideSha256 = Sha(wide) });
    object Describe(int value)
    {
        bool unicode = (value & 1) != 0;
        byte[] bytes = unicode ? wide : ansi;
        int at = value < 0 ? 0 : unicode ? value - 1 : value / 2, end = at, step = unicode ? 2 : 1;
        if (value >= 0) while (end + step <= bytes.Length && (bytes[end] != 0 || unicode && bytes[end + 1] != 0)) end += step;
        byte[] raw = bytes[at..end];
        var encodings = new Dictionary<string, string>();
        foreach (string encoding in unicode ? new[] { "utf-16LE" } : new[] { "utf-8", "gb18030", "ks_c_5601-1987", "shift_jis", "windows-1252" })
        {
            try { encodings[encoding] = Encoding.GetEncoding(encoding, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(raw); }
            catch (DecoderFallbackException) { encodings[encoding] = "<invalid>"; }
        }
        return new { value, unicode, hex = Convert.ToHexString(raw), text = archive.ResolveString(value), encodings };
    }
    var paths = new SortedSet<string>(StringComparer.Ordinal);
    foreach (string filter in args.Skip(3))
    {
        if (filter.StartsWith('@')) foreach (string path in File.ReadAllLines(filter[1..]).Where(x => x.Length > 0)) paths.Add(path);
        else if (filter.EndsWith('/')) foreach (var file in archive.Files.Where(f => f.Path.StartsWith(filter, StringComparison.OrdinalIgnoreCase) && f.DataType == 1)) paths.Add(file.Path);
        else paths.Add(filter);
    }
    foreach (string path in paths)
    {
        if (!archive.Contains(path)) { Console.WriteLine("MISSING " + path); continue; }
        byte[] raw = archive.ReadRaw(path);
        var tokens = archive.ReadTokens(path);
        string name = path.Replace('/', '_');
        File.WriteAllBytes(Path.Combine(args[2], name + ".raw"), raw);
        Save(name + ".json", new { path, sha256 = Sha(raw), bytes = raw.Length, tokens = tokens.Select((t, i) => new { index = i, type = t.Type, value = t.Value, str = t.Type is 3 or 6 ? Describe(t.Value) : null }) });
        File.WriteAllText(Path.Combine(args[2], name + ".txt"), archive.ReadText(path));
        Console.WriteLine("DUMP " + path + " bytes=" + raw.Length);
    }
}
else if (args[0] == "token-find")
{
    var wanted = args.Skip(4).Select(int.Parse).ToHashSet();
    var tokens = archive.ReadTokens(args[3]);
    var hits = new List<object>();
    for (int i = 0; i < tokens.Length; i++)
    {
        if (tokens[i].Type != 0 || !wanted.Contains(tokens[i].Value)) continue;
        hits.Add(new { index = i, match = tokens[i].Value, context = Enumerable.Range(Math.Max(0, i - 3), Math.Min(tokens.Length, i + 9) - Math.Max(0, i - 3))
            .Select(at => new { index = at, type = tokens[at].Type, value = tokens[at].Value, text = tokens[at].Type is 3 or 6 ? archive.ResolveString(tokens[at].Value) : null }).ToArray() });
    }
    Save("hits.json", new { path = args[3], totalTokens = tokens.Length, hits });
}
else if (args[0] == "catalog")
{
    var regex = new System.Text.RegularExpressions.Regex(args[3], System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    Save("files.json", archive.Files.Where(f => regex.IsMatch(f.Path)).ToArray());
}
else if (args[0] == "scan")
{
    var errors = new List<object>();
    var candidates = new List<object>();
    var strings = new HashSet<int>();
    int total = 0, scripts = 0, itemScripts = 0;
    long bytes = 0;
    archive.ScanRawFiles(archive.Files, (file, read) =>
    {
        total++;
        try
        {
            byte[] raw = read(); bytes += raw.Length;
            if (raw.Length != file.Size) throw new InvalidDataException("资源长度不符");
            if (file.DataType == 1)
            {
                scripts++;
                if (raw.Length % 5 != 0) throw new InvalidDataException("token长度不完整");
                var tokens = new PvfToken[raw.Length / 5];
                for (int i = 0; i < tokens.Length; i++)
                {
                    tokens[i] = new(raw[i * 5], BitConverter.ToInt32(raw, i * 5 + 1));
                    if (tokens[i].Type is 3 or 6 && strings.Add(tokens[i].Value)) _ = archive.ResolveString(tokens[i].Value);
                }
                if (file.Path.EndsWith(".equ", StringComparison.OrdinalIgnoreCase) || file.Path.EndsWith(".stk", StringComparison.OrdinalIgnoreCase))
                {
                    itemScripts++;
                    try
                    {
                        var doc = new PvfTokenDocument(tokens, archive.ResolveString);
                        if (!doc.Diagnostics.IsEmpty) candidates.Add(new { path = file.Path, kind = "diagnostic", sha256 = Sha(raw), bytes = raw.Length, diagnostics = doc.Diagnostics });
                    }
                    catch (InvalidDataException ex) { candidates.Add(new { path = file.Path, kind = "rejected", sha256 = Sha(raw), bytes = raw.Length, error = ex.Message }); }
                }
            }
        }
        catch (Exception ex) { errors.Add(new { path = file.Path, error = ex.ToString() }); }
        if (total % 400000 == 0) Console.WriteLine($"CHECKED {total} errors={errors.Count}");
    });
    Save("candidates.json", candidates);
    Save("errors.json", errors);
    Save("summary.json", new { archive.Format, archive.FileCount, archive.GroupCount, total, scripts, itemScripts, bytes, uniqueStringReferences = strings.Count, errors = errors.Count, candidates = candidates.Count });
    Console.WriteLine($"PASS_READ total={total} errors={errors.Count} candidates={candidates.Count}");
    if (errors.Count != 0) Environment.ExitCode = 1;
}
else throw new ArgumentException("未知命令");
