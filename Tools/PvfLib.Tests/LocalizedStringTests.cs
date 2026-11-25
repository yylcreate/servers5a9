using System.Text;
using static PvfLib.Tests.TestCheck;

namespace PvfLib.Tests;

internal static class LocalizedStringTests
{
    public static void Run()
    {
        ReferenceAndCodec();
        foreach (bool variant in new[] { false, true })
        {
            ReadThroughArchive(variant);
            MissingAndInvalid(variant);
        }
    }

    static void ReferenceAndCodec()
    {
        That(PvfStringReference.TryParse("<12::Mixed_Key>", out var reference) && reference == new PvfStringReference(12, "Mixed_Key"),
            "类型8引用不调整表号或key大小写");
        That(PvfStringReference.TryParse("12: key ", out reference) && reference.Key == " key ", "按原生分隔符拆分，保留key空白");
        foreach (string bad in new[] { "", "<12::>", "<-1::k>", "<x::k>", "<12::a::b>", "<12::" + new string('a', 41) + ">", "<12::a\0>" })
            That(!PvfStringReference.TryParse(bad, out _), "无效引用可诊断");

        const string body = "//comment\r\nCase>  %d %s %% <int> <npc::a> > tail  \r\ncase>lower\nempty>\n key > spaced \r\nlines>a\\n\\nb\\t\r\n";
        var table = PvfStringTable.Parse(Str(body));
        That(table.Entries["Case"] == "  %d %s %% <int> <npc::a> > tail  " && table.Entries["case"] == "lower" &&
            table.Entries["empty"] == "" && table.Entries[" key "] == " spaced " && table.Entries["lines"] == "a\\n\\nb\\t",
            "STR仅分割首个大于号，保留空值、空白、参数和原始换行转义");
        That(!table.HasBom && PvfStringTable.Parse(Str("\uFEFFk>v\r\n")).HasBom, "可选BOM单独记录");
        string key40 = string.Concat(Enumerable.Repeat("\U0001F600", 20));
        That(PvfStringTable.Parse(Str(key40 + ">v")).Entries.ContainsKey(key40), "key按UTF-16码元计40边界");
        Reject<InvalidDataException>(() => PvfStringTable.Parse(Str(key40 + "x>v")));
        That(PvfStringTable.Parse(Str("k>" + new string('a', PvfStringTable.LineBufferCodeUnits - 5) + "\r\n")).Entries.Count == 1,
            "物理行预算包括CRLF和NUL");
        Reject<InvalidDataException>(() => PvfStringTable.Parse(Str("k>" + new string('a', PvfStringTable.LineBufferCodeUnits - 4) + "\r\n")));
        foreach (byte[] bad in new[] { Array.Empty<byte>(), Encoding.Unicode.GetBytes("k>v"), Str("k>v\0"), Str("k>v\0x"),
            new byte[] { 0, 0, 0 }, new byte[] { 0, 0xD8, 0, 0 }, Str("k>v\nk>v"), Str("not a row") })
            Reject<InvalidDataException>(() => PvfStringTable.Parse(bad));
        That(PvfStringTable.Parse([0, 0]).Entries.Count == 0, "空表与非法终止记录区分");
    }

    static void ReadThroughArchive(bool variant)
    {
        byte[] bytes = Fixture(variant);
        using var archive = PvfArchive.OpenBytes(bytes);
        byte[] raw = archive.ReadRaw("demo.stk");
        var tokens = archive.ReadTokens("demo.stk");
        var reference = tokens[1];
        That(reference.Type == 8 && archive.ResolveString(reference.Value) == "<13::name>", "原始token仍是符号池引用");
        That(archive.ResolveTokenString(reference) == "物品名称" && archive.ResolveTokenString(tokens[3]) == "<13::name>",
            "类型8查STR，类型6形似引用仍为字面量");
        string text = archive.ReadText("demo.stk");
        That(new PvfDocument(text).Section("name").Trim('`', ' ', '\r', '\n') == "物品名称" && text.Contains("`<13::name>`"),
            "ReadText实际字段读取可解析名称，普通文字不变");
        That(archive.ReadRaw("demo.stk").SequenceEqual(raw) && archive.ReadTokens("demo.stk").SequenceEqual(tokens), "语义读取不改原始字节/token");
        That(archive.LookupLocalizedString(13, "empty") is { Resolved: true, Value: "" }, "空译文是命中而非缺key");
        That(archive.LookupLocalizedString(13, "lines").Value == "a\r\n\r\nb\\t", "查询仅展开字面反斜线n，其它转义不展开");
        That(archive.LookupLocalizedString(13, "Name").Status == PvfStringResolutionStatus.KeyMissing, "key精确区分大小写");
        That(archive.LocalizedStringTables[13] is { TableId: 13, CacheMetadata: "M_Dlg", Enabled: true }, "保留表号和装配元数据");
        That(archive.LookupLocalizedString(12, "name").Status == PvfStringResolutionStatus.TableNotRegistered, "不存在的表号不偏移兜底");
        Parallel.For(0, 32, _ => That(archive.ResolveTokenString(reference) == "物品名称", "并发同表查询一致"));
        That(archive.CachedStringTableBytes > 0 && archive.CachedStringTableBytes <= 128L * 1024 * 1024, "STR缓存有独立预算");
        using var alternate = PvfArchive.OpenBytes(bytes, new() { LocalizationRegistryPath = "n_string_cnkr.lst" });
        That(alternate.ResolveTokenString(reference) == "另一语言" && archive.ResolveTokenString(reference) == "物品名称", "相同表号按登记命名空间隔离");
        using var uncached = PvfArchive.OpenBytes(bytes, new() { StringTableCacheBytes = 0 });
        That(uncached.ResolveTokenString(reference) == "物品名称" && uncached.CachedStringTableBytes == 0, "关闭STR缓存不改变读取结果");
        for (int i = 0; i < 150; i++) archive.LookupLocalizedString(13, "missing" + i);
        That(archive.LocalizationDiagnostics.Count == 128 && archive.OmittedLocalizationDiagnostics > 0, "诊断采样有界");
        archive.Dispose();
        Reject<ObjectDisposedException>(() => archive.ResolveTokenString(reference));
        Reject<ObjectDisposedException>(() => archive.LookupLocalizedString(13, "name"));
        That(archive.CachedStringTableBytes == 0 && alternate.ResolveTokenString(reference) == "另一语言", "释放只清自身缓存");
    }

    static void MissingAndInvalid(bool variant)
    {
        Check("other.lst", "tagstringcache.etc", "main.str", 3, Str("name>v"), true, PvfStringResolutionStatus.RegistryMissing);
        Check("n_string.lst", "other.etc", "main.str", 3, Str("name>v"), true, PvfStringResolutionStatus.LoadListMissing);
        Check("n_string.lst", "tagstringcache.etc", "main.str", 3, Str("name>v"), false, PvfStringResolutionStatus.TableDisabled);
        Check("n_string.lst", "tagstringcache.etc", "other.str", 3, Str("name>v"), true, PvfStringResolutionStatus.TableMissing);
        Check("n_string.lst", "tagstringcache.etc", "main.str", 1, Str("name>v"), true, PvfStringResolutionStatus.InvalidTable);
        Check("n_string.lst", "tagstringcache.etc", "main.str", 3, Encoding.Unicode.GetBytes("name>v"), true, PvfStringResolutionStatus.InvalidTable);
        using var invalidRegistry = PvfArchive.OpenBytes(Fixture(variant, invalidRegistry: true));
        That(invalidRegistry.LookupLocalizedString(13, "name").Status == PvfStringResolutionStatus.InvalidRegistry, "登记表形状错误独立报告");
        using var invalidGate = PvfArchive.OpenBytes(Fixture(variant, invalidGate: true));
        That(invalidGate.LookupLocalizedString(13, "name").Status == PvfStringResolutionStatus.InvalidLoadList, "加载名单形状错误独立报告");
        using var archive = PvfArchive.OpenBytes(Fixture(variant));
        That(archive.ResolveLocalizedString(-1).Status == PvfStringResolutionStatus.InvalidSymbol &&
            archive.ResolveLocalizedString(int.MaxValue).Status == PvfStringResolutionStatus.InvalidSymbol, "无效符号与引用分开");
        That(archive.ResolveLocalizedString(archive.ReadTokens("demo.stk")[0].Value).Status == PvfStringResolutionStatus.InvalidReference,
            "普通标签不是类型8引用");
        That(archive.LookupLocalizedString(-1, "k").Status == PvfStringResolutionStatus.InvalidReference &&
            archive.LookupLocalizedString(13, new string('k', 41)).Status == PvfStringResolutionStatus.InvalidReference, "显式查询同样检查引用边界");

        void Check(string registry, string gate, string tablePath, int type, byte[] str, bool enabled, PvfStringResolutionStatus expected)
        {
            using var a = PvfArchive.OpenBytes(Fixture(variant, registry, gate, tablePath, type, str, enabled));
            int symbol = a.ReadTokens("demo.stk")[1].Value;
            That(a.ResolveLocalizedString(symbol).Status == expected && a.ResolveTokenString(new(8, symbol)) == "<13::name>",
                "未命中保留引用并报告：" + expected);
            int count = a.LocalizationDiagnostics.Count;
            a.ResolveLocalizedString(symbol);
            That(a.LocalizationDiagnostics.Count == count, "同一失败诊断去重");
        }
    }

    static byte[] Str(string text) => Encoding.Unicode.GetBytes(text + '\0');

    // 路径先固定，字符串符号使用独立UTF-8池偏移；不调用生产解码器生成期望值。
    static byte[] Fixture(bool variant, string registryPath = "n_string.lst", string gatePath = "tagstringcache.etc",
        string tablePath = "main.str", int tableType = 3, byte[]? str = null, bool enabled = true,
        bool invalidRegistry = false, bool invalidGate = false)
    {
        string[] paths = [registryPath, "n_string_cnkr.lst", gatePath, tablePath, "alternate.str", "demo.stk"];
        int prefix = paths.Sum(path => Encoding.UTF8.GetByteCount(path) + 1) * 2;
        using var pool = new MemoryStream();
        var symbols = new Dictionary<string, int>(StringComparer.Ordinal);
        int Symbol(string text)
        {
            if (symbols.TryGetValue(text, out int symbol)) return symbol;
            symbol = prefix + checked((int)pool.Length * 2);
            pool.Write(Encoding.UTF8.GetBytes(text + '\0'));
            symbols.Add(text, symbol);
            return symbol;
        }
        PvfToken Tag(string name) => new(3, Symbol("[" + name + "]"));
        byte[] registry = ArchiveFixture.Tokens(new(0, 13), new(invalidRegistry ? (byte)8 : (byte)6, Symbol("main.str")));
        byte[] alternate = ArchiveFixture.Tokens(new(0, 13), new(6, Symbol("alternate.str")));
        byte[] gate = ArchiveFixture.Tokens(Tag("list"), new(0, enabled ? 13 : 12), new(6, Symbol("M_Dlg")), Tag(invalidGate ? "/wrong" : "/list"));
        byte[] demo = ArchiveFixture.Tokens(Tag("name"), new(8, Symbol("<13::name>")), Tag("explain"), new(6, Symbol("<13::name>")));
        return ArchiveFixture.CreateStringPools(variant, pool.ToArray(), [],
            (registryPath, 1, registry), ("n_string_cnkr.lst", 1, alternate), (gatePath, 1, gate),
            (tablePath, tableType, str ?? Str("name>物品名称\r\nempty>\r\nlines>a\\n\\nb\\t\r\n")),
            ("alternate.str", 3, Str("name>另一语言\r\n")), ("demo.stk", 1, demo));
    }
}
