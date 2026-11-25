using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers.Inventory;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing.Inventory;

internal static class ItemChangeTests
{
    public static void RunCore()
    {
        string[] tags = ["[transformation input]", "[/transformation input]", "[transformation output]", "[/transformation output]"];
        PvfToken[] Input(int group, params int[] items) => [new(3, 0), new(0, group), .. items.Select(id => new PvfToken(0, id)), new(3, 1)];
        PvfToken[] Output(int group, params int[] pairs) => [new(3, 2), new(0, group), .. pairs.Select(value => new PvfToken(0, value)), new(3, 3)];
        ItemChangeDefinition Parse(PvfToken[] tokens) => ItemChangeDefinition.Parse(tokens, index => tags[index]);
        var table = Parse([.. Input(6, 101, 102), .. Output(6, 101, 4, 103, 0, 102, 8),
            .. Input(9, 201), .. Output(9, 202, int.MaxValue, 203, int.MaxValue)]);
        That(table.Resolve(101) is { TotalWeight: 12 } first && table.Resolve(102) == first &&
            first.Select(0) == 101 && first.Select(3) == 101 && first.Select(4) == 102 && first.Select(11) == 102 &&
            table.Resolve(201) is { TotalWeight: 4294967294L } second && second.Select(int.MaxValue) == 203 &&
            table.Resolve(999) is null, "转换按目标模板选组，正权重原序抽取，允许原模板结果和大权重");
        Reject<InvalidDataException>(() => Parse([.. Input(1, 101), .. Output(2, 201, 10)]), "不借用别组的奖池");
        Reject<InvalidDataException>(() => Parse([.. Input(1, 101), .. Output(1, 201, 10, 202)]), "产物编号必须有对应权重");
        Reject<InvalidDataException>(() => Parse([.. Input(1, 101), .. Output(1, 201, 0)]), "全零概率拒绝");
        Reject<InvalidDataException>(() => Parse([.. Input(1, 101), .. Output(1, 201, -1)]), "负权重拒绝");
        Reject<InvalidDataException>(() => Parse([.. Input(1, 101), .. Input(2, 101),
            .. Output(1, 201, 1), .. Output(2, 202, 1)]), "同一输入不能指向两个组");
        Reject<InvalidDataException>(() => Parse([.. Input(1, 101), new(3, 2), new(0, 1), new(0, 201), new(0, 1)]),
            "转换输出必须为闭合块");

        byte[] native = [7, 0x21, 1, 0x78, 0x56, 0x34, 0x12, 0x8A, 0];
        That(ItemChangeRequests.TryRead(native, out var request) &&
            request == new ItemChangeRequest(new(InventoryListType.Main, 138), new(InventoryListType.Pet, 289), 0x12345678) &&
            !ItemChangeRequests.TryRead(native.AsSpan(0, 8), out _) &&
            !ItemChangeRequests.TryRead([.. native, 0], out _) &&
            !ItemChangeRequests.TryRead([3, .. native[1..]], out _), "882保留完整9字节正文、两端槽宽和目标列表");
        Bytes(ItemChangePackets.Changed(request.Target), [1, 7, 0x21, 1], "成功仅回实际产物列表和槽");
        Bytes(ItemChangePackets.Rejected(0x1234), [0, 0x34, 0x12], "失败为公共状态加u16错误");
    }
}
