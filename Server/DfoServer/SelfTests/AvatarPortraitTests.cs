using System.Text.Json;
using DfoServer.Development;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 服务端只保留外观来源只读命令；图片解析与合成的覆盖由独立资源工具持有。
internal static class AvatarPortraitTests
{
    public static void RunCore()
    {
        int before = Count;
        Command();
        Console.WriteLine($"PASS {Count - before} 外观来源只读命令断言");
    }

    static void Command()
    {
        using var f = new MailboxPersistenceTests.Fixture();
        f.OtherOwner.Dispose();
        string Answer(string line) => DevelopmentGm.Answer(line, "other", f.Repository, f.Owners, _ => null);
        long revision;
        using (var lease = f.Owners.Acquire("other", () => { })) revision = f.Repository.LoadCharacter(lease, 0).Revision;
        string text = Answer("appearance Other");
        That(text.StartsWith("OK ", StringComparison.Ordinal), "appearance 只读命令成功: " + text);
        var root = JsonDocument.Parse(text[3..]).RootElement;
        That(root.GetProperty("name").GetString() == "Other" && root.GetProperty("rev").GetInt64() == revision &&
            root.GetProperty("equipment").ValueKind == JsonValueKind.Array && root.GetProperty("weaponSkin").GetInt32() == 0 &&
            root.TryGetProperty("job", out _) && root.TryGetProperty("growType", out _), "appearance 返回职业、装备位与幻化选择，不递增 revision");
        That(root.GetProperty("equipment").EnumerateArray().All(row => row.GetProperty("slot").GetInt32() is >= 0 and <= 12), "只列 0–12 号装备位");
        That(Answer("appearance Nobody").StartsWith("ERR ") && Answer("appearance Other 1").StartsWith("ERR ") && Answer("appearance").StartsWith("ERR "), "appearance 参数严格");
    }
}
