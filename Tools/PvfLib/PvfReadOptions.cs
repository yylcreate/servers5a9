namespace PvfLib;

public sealed record PvfReadOptions
{
    public long ChunkCacheBytes { get; init; } = 64L * 1024 * 1024;
    public long TextCacheBytes { get; init; } = 16L * 1024 * 1024;
    public long StringTableCacheBytes { get; init; } = 128L * 1024 * 1024;
    public string LocalizationRegistryPath { get; init; } = "n_string.lst";
    public string LocalizationLoadListPath { get; init; } = "tagstringcache.etc";

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ChunkCacheBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(TextCacheBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(StringTableCacheBytes);
        if (string.IsNullOrWhiteSpace(LocalizationRegistryPath) || string.IsNullOrWhiteSpace(LocalizationLoadListPath))
            throw new ArgumentException("STR登记及加载名单路径不能为空");
        _ = PvfArchive.NormalizePath(LocalizationRegistryPath);
        _ = PvfArchive.NormalizePath(LocalizationLoadListPath);
    }
}
