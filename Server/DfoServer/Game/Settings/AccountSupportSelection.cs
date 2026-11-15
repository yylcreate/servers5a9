using System.Collections.Immutable;
using System.Text.Json;

namespace DfoServer.Game.Settings;

internal sealed record AccountSupportSelection(long Revision, ImmutableArray<ushort> CharacterIds)
{
    public static AccountSupportSelection Empty { get; } = new(0, []);

    internal static bool ValidAccount(string account) => !string.IsNullOrWhiteSpace(account) &&
        account.Length <= 64 && !account.Any(value => char.IsWhiteSpace(value) || char.IsControl(value));

    internal static void Validate(AccountSupportSelection selection)
    {
        if (selection.Revision < 0 || selection.CharacterIds.IsDefault || selection.CharacterIds.Length > 3 ||
            selection.CharacterIds.Any(id => id == 0) ||
            selection.CharacterIds.Distinct().Count() != selection.CharacterIds.Length)
            throw new InvalidDataException("账号支援配置必须包含非负版本和至多三个不同的真实角色ID");
    }
}

// 只持久化选择，不保存角色面板或资产；角色来源始终在本次入场从本账号仓储读取。
internal sealed class AccountSupportSelections
{
    readonly object gate = new();
    readonly Action<ImmutableDictionary<string, AccountSupportSelection>>? persist;
    ImmutableDictionary<string, AccountSupportSelection> current;

    public AccountSupportSelections(ImmutableDictionary<string, AccountSupportSelection>? initial = null,
        Action<ImmutableDictionary<string, AccountSupportSelection>>? persist = null)
    {
        current = (initial ?? ImmutableDictionary<string, AccountSupportSelection>.Empty).WithComparers(StringComparer.Ordinal);
        Validate(current);
        this.persist = persist;
    }

    public AccountSupportSelection Read(string account)
    {
        if (!AccountSupportSelection.ValidAccount(account)) throw new ArgumentException("账号无效", nameof(account));
        return Volatile.Read(ref current).GetValueOrDefault(account, AccountSupportSelection.Empty);
    }

    // 调用者先验证本账号角色与已接通职业；CAS防止旧配置页面覆盖新选择。
    public AccountSupportSelection? Update(string account, long expectedRevision, ImmutableArray<ushort> ids)
    {
        if (!AccountSupportSelection.ValidAccount(account)) throw new ArgumentException("账号无效", nameof(account));
        var selection = new AccountSupportSelection(expectedRevision, ids);
        AccountSupportSelection.Validate(selection);
        lock (gate)
        {
            var before = current.GetValueOrDefault(account, AccountSupportSelection.Empty);
            if (before.Revision != expectedRevision) return null;
            if (before.CharacterIds.SequenceEqual(ids)) return before;
            var next = selection with { Revision = checked(before.Revision + 1) };
            var changed = current.SetItem(account, next);
            Validate(changed);
            persist?.Invoke(changed);
            Volatile.Write(ref current, changed);
            return next;
        }
    }

    internal static void Validate(ImmutableDictionary<string, AccountSupportSelection> selections)
    {
        if (selections.Count > 4096) throw new InvalidDataException("账号支援配置超出容量");
        foreach (var (account, selection) in selections)
        {
            if (!AccountSupportSelection.ValidAccount(account) || selection is null)
                throw new InvalidDataException("账号支援配置包含无效账号或空记录");
            AccountSupportSelection.Validate(selection);
        }
    }
}

internal sealed class AccountSupportSelectionStore(string directory)
{
    readonly string path = Path.Combine(directory, "account-support.json");

    public ImmutableDictionary<string, AccountSupportSelection> Read()
    {
        if (!File.Exists(path))
        {
            if (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "account-support.json.*.tmp").Any())
                throw new InvalidDataException("账号支援配置缺失且存在未提交恢复文件，请检查后重试");
            return ImmutableDictionary<string, AccountSupportSelection>.Empty.WithComparers(StringComparer.Ordinal);
        }
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("账号支援配置超出容量");
        var rows = JsonSerializer.Deserialize<KeyValuePair<string, AccountSupportSelection>[]>(File.ReadAllText(path))
            ?? throw new InvalidDataException("账号支援配置不能为空");
        var builder = ImmutableDictionary.CreateBuilder<string, AccountSupportSelection>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (row.Key is null || !builder.TryAdd(row.Key, row.Value))
                throw new InvalidDataException("账号支援配置包含无效或重复账号");
        var result = builder.ToImmutable();
        AccountSupportSelections.Validate(result);
        return result;
    }

    public void Write(ImmutableDictionary<string, AccountSupportSelection> selections)
    {
        AccountSupportSelections.Validate(selections);
        Directory.CreateDirectory(directory);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, selections.OrderBy(row => row.Key, StringComparer.Ordinal).ToArray());
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
