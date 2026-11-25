using System.Net;
using System.Net.Http.Json;
using DfoServer.Infrastructure;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    static async Task VerifyInventoryActionsAsync(HttpClient http, FakeData data)
    {
        var actions = new List<GmInventoryChange>();
        data.InventoryAction = change =>
        {
            actions.Add(change);
            if (!change.ReturnFirst) throw new InvalidOperationException("角色正在游戏中，请确认小退");
            return Task.FromResult<object>(new { characterId = 7, revision = 8, changed = true, claimed = 1, remaining = 0 });
        };
        async Task<HttpStatusCode> Post(string path, object body, bool header = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            if (header) request.Headers.Add("X-GM-Request", "1");
            using var reply = await http.SendAsync(request);
            return reply.StatusCode;
        }
        var unequip = new { account = "acct", name = "Hero", characterId = 7, slot = 12, itemId = 100,
            uidText = "9223372036854775001", confirm = true, returnFirst = true };
        That(await Post("/api/items/unequip", unequip) == HttpStatusCode.OK && actions[^1].Uid == 9223372036854775001,
            "卸下真实HTTP无损接收文本UID并保留明确小退选择");
        int count = actions.Count;
        That(await Post("/api/items/unequip", unequip, false) == HttpStatusCode.Forbidden && actions.Count == count,
            "卸下入口保留管理写来源门禁");
        That(await Post("/api/mails/claim", new { account = "acct", name = "Hero", characterId = 7, ids = new[] { 1, 1 }, confirm = true }) == HttpStatusCode.BadRequest &&
            await Post("/api/mails/claim", new { account = "acct", name = "Hero", characterId = 7, all = true, ids = new[] { 1 }, confirm = true }) == HttpStatusCode.BadRequest &&
            await Post("/api/items/sort", new { account = "acct", name = "Hero", characterId = 7, container = 3, confirm = true }) == HttpStatusCode.BadRequest &&
            await Post("/api/items/sort", new { account = "acct", name = "Hero", characterId = 7, confirm = false }) == HttpStatusCode.BadRequest && actions.Count == count,
            "重复邮件/混合all/穿戴容器整理及取消确认均在业务执行前拒绝");
        That(await Post("/api/mails/claim", new { account = "acct", name = "Hero", characterId = 7, all = true, confirm = true, returnFirst = true }) == HttpStatusCode.OK &&
            actions[^1].Operation == "claim" && actions[^1].All, "全部领取HTTP正确路由到真实适配合同");
        That(await Post("/api/items/sort", new { account = "acct", name = "Hero", characterId = 7, confirm = true }) == HttpStatusCode.BadRequest &&
            !actions[^1].ReturnFirst && actions[^1].Container == 0, "未选小退时错误真实返回，默认主包不隐式踢人");
        data.InventoryAction = null;
    }
}
