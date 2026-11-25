using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PvfLib;
using static PvfLib.Format.PvfCodec;

// 离线差量写包：沿用只读库的编解码，未知格式拒绝；不计算整包摘要。
internal sealed class ProtectedPacker
{
    readonly byte[] source, header, table, names;
    readonly int count, hashOffset, nameOffset, groupOffset, bodyOffset, bodySize;
    readonly (int End, int Size)[] groups;
    readonly Dictionary<string, int> indexes = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Ansi { get; }
    public byte[] Wide { get; }
    public int SplitOverlappingEntries { get; private set; }
    public List<object> OverlapSamples { get; } = [];
    readonly int wideRecord, tailOffset;

    public ProtectedPacker(byte[] input)
    {
        source = input;
        if (input.Length < 48) throw new InvalidDataException("归档头不完整");
        header = input[..48]; Crypt(header, "hEAd", true);
        if (U32(header, 0) != 0x69706B6E) throw new InvalidDataException("仅支持 protected_nkpi");
        count = Size(header, 24); bodySize = Size(header, 32);
        int groupCount = Size(header, 36), hashSize = Size(header, 40), nameSize = Size(header, 44);
        hashOffset = checked(48 + count * 24);
        nameOffset = checked(hashOffset + hashSize);
        groupOffset = checked(nameOffset + nameSize);
        bodyOffset = checked(groupOffset + groupCount * 8);
        if ((long)bodyOffset + bodySize != input.Length) throw new InvalidDataException("归档尾部或区段边界不符");
        table = input[48..hashOffset]; names = input[nameOffset..groupOffset];
        int at = 8;
        Ansi = Pool(ref at, "StRa", 0xAA74472E);
        wideRecord = at;
        Wide = Pool(ref at, "StRw", 0x9A82F037);
        tailOffset = at;
        if ((Wide.Length & 1) != 0) throw new InvalidDataException("Unicode 池长度不是偶数");
        byte[] groupTable = input[groupOffset..bodyOffset]; Crypt(groupTable, "grpi", true);
        groups = new (int, int)[groupCount];
        int previous = 0;
        for (int i = 0; i < groupCount; i++)
        {
            int end = Size(groupTable, i * 8), size = Size(groupTable, i * 8 + 4);
            if (end <= previous || end > bodySize) throw new InvalidDataException("压缩组边界错误");
            groups[i] = (end, size); previous = end;
        }
        if (previous != bodySize) throw new InvalidDataException("压缩组未覆盖归档体");
        for (int i = 0; i < count; i++)
        {
            int off = i * 24, group = Size(table, off + 8), start = Size(table, off + 12), size = Size(table, off + 16);
            if (group >= groups.Length || (long)start + size > groups[group].Size) throw new InvalidDataException("资源越界");
            string path = PvfArchive.NormalizePath(Resolve(I32(table, off + 4)) + "/" + Resolve(I32(table, off)));
            if (!indexes.TryAdd(path, i)) throw new InvalidDataException("目录中存在重复路径，拒绝重包");
        }
    }

    byte[] Pool(ref int at, string key, uint xor)
    {
        uint packed = U32(names, at) ^ xor, size = U32(names, at + 4) ^ packed;
        at = checked(at + 8);
        if (packed == 0 || packed > MaxBytes || size > MaxBytes || (long)at + packed > names.Length) throw new InvalidDataException("字符串池边界错误");
        byte[] raw = names.AsSpan(at, (int)packed).ToArray(); at += (int)packed;
        Crypt(raw, key, true, 0x269EC9); return Inflate(raw, (int)size);
    }

    string Resolve(int value)
    {
        // 与只读库一致：负引用表示空目录，不是越界偏移。
        if (value < 0) return "";
        bool wide = (value & 1) != 0;
        byte[] bytes = wide ? Wide : Ansi;
        int start = wide ? value - 1 : value / 2, step = wide ? 2 : 1, end = start;
        if (start >= bytes.Length || wide && (start & 1) != 0) throw new InvalidDataException("目录字符串越界");
        while (end + step <= bytes.Length && (bytes[end] != 0 || wide && bytes[end + 1] != 0)) end += step;
        if (end + step > bytes.Length) throw new InvalidDataException("目录字符串未终止");
        return (wide ? Encoding.Unicode : Encoding.UTF8).GetString(bytes, start, end - start);
    }

    static byte[] Deflate(byte[] raw, string key, uint magic = 0x269EC3)
    {
        using var result = new MemoryStream();
        using (var zlib = new ZLibStream(result, CompressionLevel.SmallestSize, true)) zlib.Write(raw);
        byte[] packed = result.ToArray(); Crypt(packed, key, true, magic); return packed;
    }
    static void Put(byte[] buffer, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(at, 4), value);

    public int VerifyPreservation(ProtectedPacker other, IEnumerable<string> changedPaths)
    {
        var touched = changedPaths.Select(path => I32(table, indexes[path] * 24 + 8)).ToHashSet();
        byte[] first = (byte[])header.Clone(), second = (byte[])other.header.Clone();
        foreach (int at in new[] { 32, 44 }) { Put(first, at, 0); Put(second, at, 0); }
        if (!first.AsSpan().SequenceEqual(second) || count != other.count || groups.Length != other.groups.Length ||
            !source.AsSpan(hashOffset, nameOffset - hashOffset).SequenceEqual(other.source.AsSpan(other.hashOffset, other.nameOffset - other.hashOffset)) ||
            !names.AsSpan(0, wideRecord).SequenceEqual(other.names.AsSpan(0, other.wideRecord)) ||
            !names.AsSpan(tailOffset).SequenceEqual(other.names.AsSpan(other.tailOffset)))
            throw new InvalidDataException("无关归档头、HASH、ANSI记录或名称区尾部改变");
        for (int i = 0; i < count; i++)
        {
            int at = i * 24;
            foreach (int field in new[] { 0, 4, 8, 20 })
                if (I32(table, at + field) != I32(other.table, at + field)) throw new InvalidDataException("资源目录身份改变");
            if (!touched.Contains(I32(table, at + 8)) && !table.AsSpan(at, 24).SequenceEqual(other.table.AsSpan(at, 24)))
                throw new InvalidDataException("无关组的目录记录改变");
        }
        for (int i = 0; i < groups.Length; i++)
        {
            if (touched.Contains(i)) continue;
            int left = i == 0 ? 0 : groups[i - 1].End, right = i == 0 ? 0 : other.groups[i - 1].End;
            if (groups[i].Size != other.groups[i].Size ||
                !source.AsSpan(bodyOffset + left, groups[i].End - left).SequenceEqual(other.source.AsSpan(other.bodyOffset + right, other.groups[i].End - right)))
                throw new InvalidDataException("无关组的压缩字节改变");
        }
        return touched.Count;
    }

    public byte[] Repack(IReadOnlyDictionary<string, byte[]> replacements, byte[] wide)
    {
        if (replacements.Count == 0) throw new InvalidDataException("差量为空");
        if (wide.Length < Wide.Length || !wide.AsSpan(0, Wide.Length).SequenceEqual(Wide) || (wide.Length & 1) != 0)
            throw new InvalidDataException("只允许追加 Unicode 字符串，不允许重建原池");
        var byIndex = new Dictionary<int, byte[]>(); var touched = new HashSet<int>();
        foreach (var (path, raw) in replacements)
        {
            if (!indexes.TryGetValue(path, out int index)) throw new InvalidDataException("资源不存在: " + path);
            if (I32(table, index * 24 + 20) != 1 || raw.Length % 5 != 0) throw new InvalidDataException("差量必须为完整脚本 token");
            byIndex.Add(index, raw); touched.Add(I32(table, index * 24 + 8));
        }
        var members = Enumerable.Range(0, count).Where(i => touched.Contains(I32(table, i * 24 + 8)))
            .GroupBy(i => I32(table, i * 24 + 8)).ToDictionary(g => g.Key, g => g.OrderBy(i => I32(table, i * 24 + 12)).ToArray());
        byte[] newTable = (byte[])table.Clone(), newGroups = new byte[groups.Length * 8];
        using var body = new MemoryStream(); int previous = 0;
        for (int group = 0; group < groups.Length; group++)
        {
            int size = groups[group].Size;
            byte[] compressed = source.AsSpan(bodyOffset + previous, groups[group].End - previous).ToArray();
            if (touched.Contains(group))
            {
                Crypt(compressed, "bODy", true); byte[] raw = Inflate(compressed, size);
                using var rebuilt = new MemoryStream(); int end = 0;
                foreach (int index in members[group])
                {
                    int off = index * 24, start = I32(table, off + 12), length = I32(table, off + 16);
                    // 原包允许多个条目共用全部或部分正文。每个条目按自己的原范围读取，
                    // 重建时分别落盘并更新目录偏移，避免修改一个别名时连带修改另一条目。
                    if (start < end && length > 0)
                    {
                        SplitOverlappingEntries++;
                        if (OverlapSamples.Count < 8) OverlapSamples.Add(new { group, path = Resolve(I32(table, off + 4)) + "/" + Resolve(I32(table, off)), start, length, previousCoveredEnd = end });
                    }
                    if (start > end) rebuilt.Write(raw.AsSpan(end, start - end));
                    Put(newTable, off + 12, checked((int)rebuilt.Length));
                    if (byIndex.TryGetValue(index, out var replacement)) { rebuilt.Write(replacement); Put(newTable, off + 16, replacement.Length); }
                    else rebuilt.Write(raw.AsSpan(start, length));
                    end = Math.Max(end, start + length);
                }
                rebuilt.Write(raw.AsSpan(end)); size = checked((int)rebuilt.Length);
                compressed = Deflate(rebuilt.ToArray(), "bODy");
            }
            body.Write(compressed); Put(newGroups, group * 8, checked((int)body.Length)); Put(newGroups, group * 8 + 4, size);
            previous = groups[group].End;
        }
        byte[] newNames = names;
        if (wide.Length != Wide.Length)
        {
            byte[] encoded = Deflate(wide, "StRw", 0x269EC9), poolHeader = new byte[8];
            Put(poolHeader, 0, unchecked((int)((uint)encoded.Length ^ 0x9A82F037)));
            Put(poolHeader, 4, wide.Length ^ encoded.Length);
            using var name = new MemoryStream(); name.Write(names.AsSpan(0, wideRecord)); name.Write(poolHeader); name.Write(encoded); name.Write(names.AsSpan(tailOffset)); newNames = name.ToArray();
        }
        byte[] newHeader = (byte[])header.Clone(); Put(newHeader, 32, checked((int)body.Length)); Put(newHeader, 44, newNames.Length);
        Crypt(newHeader, "hEAd", true); Crypt(newGroups, "grpi", true);
        using var output = new MemoryStream(); output.Write(newHeader); output.Write(newTable);
        output.Write(source.AsSpan(hashOffset, nameOffset - hashOffset)); output.Write(newNames); output.Write(newGroups); body.Position = 0; body.CopyTo(output);
        return output.ToArray();
    }
}
