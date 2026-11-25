using System.Text;

namespace DfoServer.Infrastructure;

// 管理配置先完整校验再调用本方法；持久化失败时调用者不发布新的运行快照。
internal static class RuntimeConfigurationFile
{
    internal static void Write(string directory, string name, string json)
    {
        var bytes = new UTF8Encoding(false).GetBytes(json);
        if (bytes.Length > 65536) throw new InvalidDataException("运行配置不能超过64KiB");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, name);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            DfoServer.Game.Settings.AtomicFileReplace.Move(temporary, target);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
