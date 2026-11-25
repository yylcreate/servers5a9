using System.Collections.Frozen;
using System.Text;

namespace PvfLib;

// STR记录与通用UTF-16文本分开校验；读取不修复、不清洗原始资源。
public sealed class PvfStringTable
{
    public const int MaximumKeyCodeUnits = 40;
    public const int LineBufferCodeUnits = 10536;
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);
    public FrozenDictionary<string, string> Entries { get; }
    public bool HasBom { get; }
    internal long RetainedBytes { get; }

    private PvfStringTable(Dictionary<string, string> entries, bool hasBom)
    {
        Entries = entries.ToFrozenDictionary(StringComparer.Ordinal);
        HasBom = hasBom;
        RetainedBytes = 64L + entries.Sum(row => 80L + (row.Key.Length + row.Value.Length) * 2L);
    }

    public static PvfStringTable Parse(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 2 || raw.Length % 2 != 0 || raw[^2] != 0 || raw[^1] != 0)
            throw new InvalidDataException("STR需要偶数字节UTF-16LE记录及末尾NUL");
        string text;
        try { text = Unicode.GetString(raw[..^2]); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("STR包含无效UTF-16LE码元", ex); }
        if (text.Contains('\0')) throw new InvalidDataException("STR包含嵌入或重复NUL");
        bool bom = text.StartsWith('\uFEFF');
        int at = bom ? 1 : 0, line = 0;
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        while (at < text.Length)
        {
            int start = at;
            while (at < text.Length && text[at] is not ('\r' or '\n')) at++;
            var content = text.AsSpan(start, at - start);
            if (at < text.Length)
            {
                char ending = text[at++];
                if (ending == '\r' && at < text.Length && text[at] == '\n') at++;
            }
            line++;
            // 包括物理行结束及行缓冲的NUL空间，不能只计UTF-8字节或裁剪后的value。
            if (at - start + 1 > LineBufferCodeUnits)
                throw new InvalidDataException($"STR第{line}行超过UTF-16行缓冲");
            if (content.IsWhiteSpace() || content.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
            int separator = content.IndexOf('>');
            if (separator < 0) throw new InvalidDataException($"STR第{line}行缺少key/value分隔符");
            string key = content[..separator].ToString(), value = content[(separator + 1)..].ToString();
            if (key.Length > MaximumKeyCodeUnits)
                throw new InvalidDataException($"STR第{line}行key超过40个UTF-16码元");
            if (!entries.TryAdd(key, value)) throw new InvalidDataException($"STR第{line}行key重复");
        }
        return new(entries, bom);
    }
}
