using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    static async Task VerifyAccountSupportAsync(HttpClient http, FakeData data)
    {
        using var read = await http.GetAsync("/api/accounts/acct/support");
        var state = (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        TestCheck.That(read.IsSuccessStatusCode && state.GetProperty("account").GetString() == "acct" &&
            data.Commands[^1] == "account acct account-support", "账号支援读取只转发本账号窄命令");
        async Task<HttpResponseMessage> Write(object body, bool header = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/account-support") { Content = JsonContent.Create(body) };
            if (header) request.Headers.Add("X-GM-Request", "1");
            return await http.SendAsync(request);
        }
        int before = data.Commands.Count;
        foreach (var body in new object[] {
            new { account = "acct", revision = 8, characterIds = new[] { 3 }, confirm = false },
            new { account = "bad account", revision = 8, characterIds = new[] { 3 }, confirm = true },
            new { account = "acct", revision = -1, characterIds = new[] { 3 }, confirm = true },
            new { account = "acct", characterIds = new[] { 3 }, confirm = true },
            new { account = "acct", revision = 8, characterIds = new[] { 3, 3 }, confirm = true },
            new { account = "acct", revision = 8, characterIds = new[] { 0, 65536 }, confirm = true },
            new { account = "acct", revision = 8, characterIds = new[] { 3, 4, 5, 6 }, confirm = true }
        })
        {
            using var rejected = await Write(body);
            TestCheck.That(rejected.StatusCode == HttpStatusCode.BadRequest, "账号支援非法参数、缺版本及未确认在执行前拒绝");
        }
        using (var missingHeader = await Write(new { account = "acct", revision = 8, characterIds = new[] { 3 }, confirm = true }, false))
            TestCheck.That(missingHeader.StatusCode == HttpStatusCode.Forbidden, "账号支援保持原管理请求来源门禁");
        TestCheck.That(data.Commands.Count == before, "账号支援拒绝请求不触发命令");
        using (var saved = await Write(new { account = "acct", revision = 8, characterIds = new[] { 5, 3 }, confirm = true }))
            TestCheck.That(saved.IsSuccessStatusCode && data.Commands[^1] == "account acct account-support 8 5,3", "账号支援保存保留真实角色顺序和CAS版本");
        data.RejectAccountSupport = true;
        using (var conflict = await Write(new { account = "acct", revision = 8, characterIds = new[] { 3 }, confirm = true }))
            TestCheck.That(conflict.StatusCode == HttpStatusCode.BadRequest && !(await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean(), "账号支援CAS冲突不伪装成功");
        data.RejectAccountSupport = false;
        using (var cleared = await Write(new { account = "acct", revision = 9, characterIds = Array.Empty<int>(), confirm = true }))
            TestCheck.That(cleared.IsSuccessStatusCode && data.Commands[^1] == "account acct account-support 9 off", "清空账号支援转为明确off命令");
        TestCheck.That(data.Audit.Query(200, "acct", "account-support", null, null, null).Count() == 3, "账号支援审计记录成功、冲突及清空，未记录读取");
    }
}
