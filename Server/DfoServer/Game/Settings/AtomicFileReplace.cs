namespace DfoServer.Game.Settings;

// Windows 上连续原子替换同一文件可能与索引或实时扫描短暂冲突（ERROR_ACCESS_DENIED=5 / ERROR_SHARING_VIOLATION=32）。
internal static class AtomicFileReplace
{
    internal static void Move(string temporary, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, target, overwrite: true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 15 && !Directory.Exists(target) &&
                (error is UnauthorizedAccessException || (error is IOException && (error.HResult & 0xFFFF) is 5 or 32)))
            {
                Thread.Sleep(15);
            }
        }
    }
}
