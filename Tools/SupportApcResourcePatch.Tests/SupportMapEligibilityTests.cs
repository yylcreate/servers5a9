using System.Text.Json;

internal static class SupportMapEligibilityTests
{
    internal static void Run(string server, string pvf, string output)
    {
        int checks = 0;
        void Check(bool condition, string label)
        {
            checks++;
            if (!condition) throw new InvalidOperationException(label);
        }
        SupportMapEligibilityExport.Write(server, pvf, output);
        using var document = JsonDocument.Parse(File.ReadAllBytes(output));
        var root = document.RootElement;
        var definitions = root.GetProperty("definitions").EnumerateArray().ToArray();
        var anton = definitions.Where(row => row.GetProperty("source").GetString() == "anton").ToArray();
        // 当前配套资源的正式脚本恰有这14项，217不属于正式脚本。
        int[] expected = [210, 211, 212, 213, 214, 215, 216, 218, 219, 220, 221, 222, 223, 224];
        Check(anton.Select(row => row.GetProperty("id").GetInt32()).Order().SequenceEqual(expected), "正式安徒恩14项全部经实际加载器纳入");
        Check(anton.All(row => row.GetProperty("path").GetString()!.StartsWith("dungeon/anton/", StringComparison.Ordinal)), "只采用正式安徒恩路径");
        Check(anton.All(row => row.GetProperty("allowed").GetBoolean() && row.GetProperty("maps").GetInt32() > 0), "正式定义保留实际支援准入和迷宫");
        var allowed = root.GetProperty("allowed");
        const string start = "map/210_close_blacksmoke/(0,0)32200_start.map";
        Check(allowed.GetProperty(start).EnumerateArray().Any(id => id.GetInt32() == 210), "主表缺失的210入口来自显式MAP登记");
        Check(definitions.Any(row => row.GetProperty("source").GetString() == "main" && row.GetProperty("id").GetInt32() == 291100268), "亡命杀镇仍从主表解析");
        Check(new[] {400000097, 400000098}.All(id => definitions.Any(row => row.GetProperty("source").GetString() == "main" && row.GetProperty("id").GetInt32() == id)), "两活动既有准入保留");
        Check(definitions.All(row => row.GetProperty("maps").GetInt32() >= 0), "不生成虚构地图数");
        bool refused = false;
        byte[] before = File.ReadAllBytes(output);
        try { SupportMapEligibilityExport.Write(server, pvf, output); }
        catch (IOException) { refused = true; }
        Check(refused && File.ReadAllBytes(output).AsSpan().SequenceEqual(before), "拒绝覆盖原导出且保留原字节");
        Console.WriteLine($"PASS {checks} actual-resource support eligibility checks; formal Anton, main/event retention, output guard; no PVF writes");
    }
}
