using System.Globalization;

namespace PvfLib;

public readonly record struct PvfStringReference(int TableId, string Key)
{
    public static bool TryParse(string text, out PvfStringReference reference)
    {
        ArgumentNullException.ThrowIfNull(text);
        // 原生按三个分隔字符拆分并跳过空段；key不裁剪、不折叠大小写。
        string[] parts = text.Split(['<', ':', '>'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int table) &&
            table >= 0 && parts[1].Length <= PvfStringTable.MaximumKeyCodeUnits && !parts[1].Contains('\0'))
        {
            reference = new(table, parts[1]);
            return true;
        }
        reference = default;
        return false;
    }
}

public enum PvfStringResolutionStatus
{
    Resolved,
    InvalidSymbol,
    InvalidReference,
    RegistryMissing,
    InvalidRegistry,
    LoadListMissing,
    InvalidLoadList,
    TableNotRegistered,
    TableDisabled,
    TableMissing,
    InvalidTable,
    KeyMissing
}

public sealed record PvfStringResolution(PvfStringResolutionStatus Status, string RegistryPath,
    PvfStringReference? Reference, string? TablePath, string? Value, string? Diagnostic)
{
    public bool Resolved => Status == PvfStringResolutionStatus.Resolved;
}

public sealed record PvfStringTableBinding(int TableId, string Path, string? CacheMetadata, bool Enabled);
