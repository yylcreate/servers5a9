using System.Text;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class ActivityCalendarWireChecks
{
    // 先独立检查新增页面，再还原旧目录供既有逐字节断言复用；状态尾段不作任何改写。
    internal static byte[] LegacyDirectory(byte[] payload, IReadOnlyCollection<ushort>? expectedCalendar = null,
        bool? doubleGold = null) => ReadDirectory(payload, expectedCalendar, doubleGold, false);

    // 64开关专项只移除该页；其余页面连同全部扩展正文及状态尾段保持原始字节。
    internal static byte[] WithoutGoldCardPage(byte[] payload, bool active) => ReadDirectory(payload, null, active, true);

    static byte[] ReadDirectory(byte[] payload, IReadOnlyCollection<ushort>? expectedCalendar,
        bool? doubleGold, bool preserveOtherPages)
    {
        using var input = new MemoryStream(payload);
        using var reader = new BinaryReader(input);
        string Text()
        {
            int length = checked((int)reader.ReadUInt32());
            That(length is >= 0 and <= 16384 && length <= input.Length - input.Position, "日历字符串完整且有界");
            return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                .GetString(reader.ReadBytes(length));
        }
        var rows = new List<byte[]>();
        var ids = new HashSet<ushort>();
        var calendar = new HashSet<ushort>();
        int count = reader.ReadUInt16();
        for (int index = 0; index < count; index++)
        {
            int start = checked((int)input.Position);
            ushort id = reader.ReadUInt16();
            That(ids.Add(id), "同一活动目录项只能出现一次，页面不能覆盖或重复业务目录");
            uint metadata = reader.ReadUInt32();
            string first = Text(), second = Text();
            int flagAt = checked((int)input.Position);
            byte flag = reader.ReadByte();
            That(flag <= 1, "目录扩展位只允许0或1");
            if (flag == 1)
            {
                byte kind = reader.ReadByte(), style = reader.ReadByte();
                string title = Text(), shortName = Text(), link = Text();
                uint field4c = reader.ReadUInt32(), field50 = reader.ReadUInt32();
                string route = Text(), content = Text();
                byte visible = reader.ReadByte();
                if (id is not (10999 or 2257))
                {
                    string expectedRoute = id switch
                    {
                        2370 => "95jp daily attendance/0/0", 2208 => "95jp weekly attendance/0/0",
                        228 => "pcbang benefit play time window/0/0", 2520 => "95jp battle pass/0/0",
                        2532 => "monster mock battle event/0/0", 2378 => "red envelope event/0/0",
                        2484 => "95jp privilege service/0/0",
                        312 => "agit war spec event/0/0",
                        64 or 266 or 2037 or 2395 or 2514 or 2522 or 10005 => "design popup window/2/0",
                        _ => throw new InvalidDataException("未知活动日历页面")
                    };
                    That(metadata == 1 && first == "" && second == "" && kind == 2 && style == 4 &&
                        title.Length > 0 && shortName == title && link == "" && field4c == 0 && field50 == 0 &&
                        route == expectedRoute && visible == 1, "新日历页沿原生完整扩展线序和已证窗口路由");
                    That(content.StartsWith("[text_control] 2 ``` " + title + " ``` 12 36 `COLOR_WHITE` ``` ", StringComparison.Ordinal) &&
                        content.EndsWith(" ``` 12 76 `COLOR_WHITE`\n", StringComparison.Ordinal), "活动内容包含标题与参与说明，文本控件和坐标完整");
                    calendar.Add(id);
                    if (preserveOtherPages)
                    {
                        if (id == 64)
                        {
                            That(title == "黄金卡牌双倍物品奖励" &&
                                content == "[text_control] 2 ``` 黄金卡牌双倍物品奖励 ``` 12 36 `COLOR_WHITE` ``` " +
                                    "通关后购买黄金卡牌，可获得双份物品奖励。 ``` 12 76 `COLOR_WHITE`\n",
                                "64页完整标题及说明与已记录的原生108一致，不能以任意通用说明替代");
                            continue;
                        }
                        rows.Add(payload[start..checked((int)input.Position)]);
                        continue;
                    }
                    if (id is 64 or 312 or 2484) continue;
                    byte[] legacy = payload[start..(flagAt + 1)]; legacy[^1] = 0; rows.Add(legacy);
                    continue;
                }
            }
            rows.Add(payload[start..checked((int)input.Position)]);
        }
        That(calendar.Contains(2484), "购买前后及重登均保留礼遇2484目录和可见日历页");
        if (doubleGold is { } expectedGold)
            That(calendar.Contains(64) == expectedGold, "黄金卡牌日历页按开关及时间边界出现或移除");
        if (expectedCalendar is not null)
            That(calendar.SetEquals(expectedCalendar), "日历完整对应当前实际启用活动，关闭活动不残留页面");
        using var normalized = new MemoryStream();
        using var writer = new BinaryWriter(normalized);
        writer.Write(checked((ushort)rows.Count));
        foreach (byte[] row in rows) writer.Write(row);
        writer.Write(payload.AsSpan(checked((int)input.Position)));
        return normalized.ToArray();
    }
}
