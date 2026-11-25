using PvfLib.Caching;
using System.Collections.ObjectModel;

namespace PvfLib;

// 一个归档固定一个登记命名空间；只缓存完整表，不建立跨语言或按value反查的别名。
internal sealed class PvfStringResolver
{
    private readonly PvfArchive archive;
    private readonly string registryPath, loadListPath;
    private readonly Lazy<Registry> registry;
    private readonly ByteBudgetCache<string, Table> tables;
    private readonly object diagnosticsGate = new();
    private readonly List<PvfStringResolution> diagnostics = [];
    private long omitted;
    internal const int DiagnosticCapacity = 128;
    private sealed record Registry(PvfStringResolutionStatus Status, IReadOnlyDictionary<int, PvfStringTableBinding> Bindings, string? Error);
    private sealed record Table(PvfStringTable? Contents, PvfStringResolutionStatus Status, string? Error);

    internal PvfStringResolver(PvfArchive archive, PvfReadOptions options)
    {
        this.archive = archive;
        registryPath = PvfArchive.NormalizePath(options.LocalizationRegistryPath);
        loadListPath = PvfArchive.NormalizePath(options.LocalizationLoadListPath);
        registry = new(ReadRegistry);
        tables = new(options.StringTableCacheBytes, row => row.Contents?.RetainedBytes ?? 128);
    }

    internal IReadOnlyDictionary<int, PvfStringTableBinding> Bindings => registry.Value.Bindings;
    internal long CachedBytes => tables.Bytes;
    internal PvfStringResolution[] Diagnostics { get { lock (diagnosticsGate) return diagnostics.ToArray(); } }
    internal long OmittedDiagnostics { get { lock (diagnosticsGate) return omitted; } }

    internal PvfStringResolution Resolve(int symbol)
    {
        string raw;
        try
        {
            if (symbol < 0) throw new InvalidDataException("负字符串符号编号");
            raw = archive.ResolveString(symbol);
        }
        catch (InvalidDataException ex) { return Report(new(PvfStringResolutionStatus.InvalidSymbol, registryPath, null, null, null, ex.Message)); }
        if (!PvfStringReference.TryParse(raw, out var reference))
            return Report(new(PvfStringResolutionStatus.InvalidReference, registryPath, null, null, null, "类型8不是可表达的表号/key引用"));
        return Lookup(reference);
    }

    internal PvfStringResolution Lookup(PvfStringReference reference)
    {
        if (reference.TableId < 0 || string.IsNullOrEmpty(reference.Key) || reference.Key.Length > PvfStringTable.MaximumKeyCodeUnits || reference.Key.Contains('\0'))
            return Report(new(PvfStringResolutionStatus.InvalidReference, registryPath, null, null, null, "STR查询的表号或key无效"));
        var index = registry.Value;
        if (index.Status != PvfStringResolutionStatus.Resolved) return Failure(index.Status, null, index.Error);
        if (!index.Bindings.TryGetValue(reference.TableId, out var binding)) return Failure(PvfStringResolutionStatus.TableNotRegistered, null, null);
        if (!binding.Enabled) return Failure(PvfStringResolutionStatus.TableDisabled, binding.Path, "表号不在TagStringCache加载名单");
        var table = tables.GetOrAdd(binding.Path, ReadTable);
        if (table.Contents is null) return Failure(table.Status, binding.Path, table.Error);
        if (!table.Contents.Entries.TryGetValue(reference.Key, out string? value)) return Failure(PvfStringResolutionStatus.KeyMissing, binding.Path, null);
        // 只解释已确认的字面\n；保留其它反斜线、格式参数、连续空行及首尾空白。
        return new(PvfStringResolutionStatus.Resolved, registryPath, reference, binding.Path,
            value.Replace("\\n", "\r\n", StringComparison.Ordinal), null);

        PvfStringResolution Failure(PvfStringResolutionStatus status, string? path, string? error) =>
            Report(new(status, registryPath, reference, path, null, error));
    }

    internal string Text(int symbol)
    {
        var result = Resolve(symbol);
        if (result.Resolved) return result.Value!;
        if (result.Status == PvfStringResolutionStatus.InvalidSymbol) return $"{{T08=0x{unchecked((uint)symbol):X8}}}";
        return archive.ResolveString(symbol);
    }

    private Registry ReadRegistry()
    {
        if (!archive.Contains(registryPath)) return new(PvfStringResolutionStatus.RegistryMissing, Empty(), "STR登记表不存在");
        Dictionary<int, string> paths;
        try
        {
            var tokens = archive.ReadTokens(registryPath);
            paths = new();
            if (tokens.Length % 2 != 0) throw new InvalidDataException("STR登记行不完整");
            for (int at = 0; at < tokens.Length; at += 2)
            {
                if (tokens[at].Type != 0 || tokens[at].Value < 0 || tokens[at + 1].Type != 6)
                    throw new InvalidDataException("STR登记需要非负表号和普通路径字符串");
                string path = PvfArchive.NormalizePath(archive.ResolveString(tokens[at + 1].Value));
                if (path.Length == 0 || !paths.TryAdd(tokens[at].Value, path)) throw new InvalidDataException("STR登记路径为空或表号重复");
            }
        }
        catch (InvalidDataException ex) { return new(PvfStringResolutionStatus.InvalidRegistry, Empty(), ex.Message); }
        if (!archive.Contains(loadListPath)) return new(PvfStringResolutionStatus.LoadListMissing, Empty(), "TagStringCache加载名单不存在");
        var metadata = new Dictionary<int, string>();
        try
        {
            var document = new PvfTokenDocument(archive.ReadTokens(loadListPath), archive.ResolveString);
            if (!document.Diagnostics.IsEmpty || document.Sections is not [{ Name: "list", Children.Length: 0 } list] || list.Values.Length % 2 != 0)
                throw new InvalidDataException("TagStringCache需要完整的list块");
            for (int at = 0; at < list.Values.Length; at += 2)
            {
                if (list.Values[at] is not { Type: 0, Value: >= 0 } id || list.Values[at + 1].Type != 6 ||
                    !metadata.TryAdd(id.Value, archive.ResolveString(list.Values[at + 1].Value)))
                    throw new InvalidDataException("TagStringCache行类型无效或表号重复");
            }
        }
        catch (InvalidDataException ex) { return new(PvfStringResolutionStatus.InvalidLoadList, Empty(), ex.Message); }
        return new(PvfStringResolutionStatus.Resolved, new ReadOnlyDictionary<int, PvfStringTableBinding>(paths.ToDictionary(
            row => row.Key, row => new PvfStringTableBinding(row.Key, row.Value, metadata.GetValueOrDefault(row.Key), metadata.ContainsKey(row.Key)))), null);
    }

    private Table ReadTable(string path)
    {
        var file = archive.FindFile(path);
        if (file is null) return new(null, PvfStringResolutionStatus.TableMissing, "登记的STR文件不存在");
        if (file.DataType != 3) return new(null, PvfStringResolutionStatus.InvalidTable, "STR文件记录不是Unicode类型3");
        try { return new(PvfStringTable.Parse(archive.ReadRaw(path)), PvfStringResolutionStatus.Resolved, null); }
        catch (InvalidDataException ex) { return new(null, PvfStringResolutionStatus.InvalidTable, ex.Message); }
    }

    private PvfStringResolution Report(PvfStringResolution result)
    {
        lock (diagnosticsGate)
        {
            if (diagnostics.Contains(result)) return result;
            if (diagnostics.Count < DiagnosticCapacity) diagnostics.Add(result);
            else omitted++;
        }
        return result;
    }

    private static IReadOnlyDictionary<int, PvfStringTableBinding> Empty() => new ReadOnlyDictionary<int, PvfStringTableBinding>(new Dictionary<int, PvfStringTableBinding>());
    internal void Clear()
    {
        tables.Clear();
        lock (diagnosticsGate) { diagnostics.Clear(); omitted = 0; }
    }
}
