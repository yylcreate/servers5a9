using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using DfoServer.Development;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    static async Task VerifyInventoryTransportAsync(HttpClient http, FakeData data)
    {
        const long uid = 9223372036854775001;
        var item = new InventoryItem(uid, new(InventoryListType.Main, 9), new(100, ItemKind.Rune, 3));
        var character = new Character(1, 0, "Hero", 2, new Location(0, 0, 1, 1), null) { Inventory = new([item]) };
        // 直接覆盖真实投影，不依赖整份资源、GM展示索引或玩家数据库。
        var projection = typeof(DevelopmentGm).GetMethod("DescribeInventory", BindingFlags.NonPublic | BindingFlags.Static)!;
        string reply = (string)projection.Invoke(null, [character, null])!;
        using var document = JsonDocument.Parse(reply[3..]);
        var row = document.RootElement.GetProperty("items")[0];
        TestCheck.That(row.GetProperty("uid").GetInt64() == uid && row.GetProperty("uidText").GetString() == "9223372036854775001" &&
            row.GetProperty("stackable").GetBoolean(), "背包投影保留兼容数值UID与不丢精度的文本UID，堆叠性来自实际核心");

        async Task<HttpResponseMessage> Edit(string instance, bool confirm = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/items/edit")
                { Content = JsonContent.Create(new { account = "acct", name = "Hero", list = 0, slot = 9, uid = instance, upgrade = 12, confirm }) };
            request.Headers.Add("X-GM-Request", "1");
            return await http.SendAsync(request);
        }
        var changed = await Edit("9223372036854775001");
        TestCheck.That(changed.IsSuccessStatusCode && data.Commands.Last() == "account acct item-edit Hero 0:9:9223372036854775001 up:12",
            "实际HTTP接受文本64位UID并无损传给真实命令入口");
        int before = data.Commands.Count;
        TestCheck.That((await Edit("9223372036854775808")).StatusCode == HttpStatusCode.BadRequest &&
            (await Edit("9223372036854775001", false)).StatusCode == HttpStatusCode.BadRequest && data.Commands.Count == before,
            "UID溢出或缺确认在执行业务前被拒绝");
    }
}
