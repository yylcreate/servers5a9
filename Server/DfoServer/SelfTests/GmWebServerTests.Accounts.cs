using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    static async Task VerifyAccountManagementAsync(HttpClient http, FakeData data, string directory)
    {
        var repository = new AuthenticationRepository(Path.Combine(directory, "accounts.db"));
        var owners = new AccountOwners();
        data.AccountManagement = new GmAccountManagement(repository, owners);
        async Task<JsonElement> Write(string operation, string account, string? password = null, long revision = 0, bool? disabled = null, bool confirm = true, string? confirmAccount = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/accounts/" + operation)
                { Content = JsonContent.Create(new { account, password, revision, disabled, confirm, confirmAccount }) };
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        var missing = await Write("register", "new-user", "test-password", confirm: false);
        TestCheck.That(!missing.GetProperty("ok").GetBoolean() && repository.Find("new-user") is null,
            "账号注册缺确认不能创建凭据");
        var created = await Write("register", "NEW-USER", "test-password");
        var first = repository.Find("new-user")!;
        TestCheck.That(created.GetProperty("ok").GetBoolean() && first is not null && owners.TrackedAccounts == 0,
            "服务端注册归一化账号并释放账号租约");
        string Digest(string password) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
        var authentication = new AuthenticationService(repository);
        TestCheck.That(authentication.Verify("new-user", Digest("test-password"), IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Succeeded,
            "注册凭据支持真实原生MD5文本加PBKDF2登录");
        var duplicate = await Write("register", "new-user", "other-password");
        TestCheck.That(!duplicate.GetProperty("ok").GetBoolean() && repository.Find("new-user")!.Revision == first!.Revision,
            "重复注册不能覆盖原账号凭据和版本");
        int disconnects = 0;
        using (owners.Acquire("new-user", () => disconnects++))
        {
            var online = await Write("password", "new-user", "other-password", first!.Revision);
            TestCheck.That(!online.GetProperty("ok").GetBoolean() && disconnects == 0 && repository.Find("new-user")!.Revision == first.Revision,
                "在线账号凭据修改被拒绝，不顶号或修改持久状态");
        }
        var changed = await Write("password", "new-user", "other-password", first!.Revision);
        var second = repository.Find("new-user")!;
        TestCheck.That(changed.GetProperty("ok").GetBoolean() && second.Revision == first.Revision + 1 &&
            authentication.Verify("new-user", Digest("other-password"), IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Succeeded &&
            !authentication.Verify("new-user", Digest("test-password"), IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Succeeded,
            "密码修改原子递增版本，真实登录只接受新密码");
        var stale = await Write("status", "new-user", revision: first.Revision, disabled: true);
        TestCheck.That(!stale.GetProperty("ok").GetBoolean() && !repository.Find("new-user")!.Disabled,
            "过时账号版本不能封禁账号");
        var disabledReply = await Write("status", "new-user", revision: second.Revision, disabled: true);
        TestCheck.That(disabledReply.GetProperty("ok").GetBoolean() &&
            authentication.Verify("new-user", Digest("other-password"), IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Failure == AuthenticationFailure.AccountDisabled,
            "账号封禁经同一认证数据源即时拒绝登录");
        await Write("register", "kept-user", "test-password");
        long deletionRevision = repository.Find("new-user")!.Revision;
        var wrong = await Write("delete", "new-user", revision: deletionRevision, confirmAccount: "other-user");
        TestCheck.That(!wrong.GetProperty("ok").GetBoolean(), "确认账号不一致时拒绝删除");
        var deleted = await Write("delete", "new-user", revision: deletionRevision, confirmAccount: "new-user");
        var directoryView = new GmAccountDirectory(Path.Combine(directory, "accounts.db"));
        TestCheck.That(deleted.GetProperty("data").GetProperty("deleted").GetBoolean() &&
            directoryView.ListAccounts().All(row => row.Account != "new-user") && directoryView.ListCharacters("new-user") is null &&
            directoryView.ListAccounts().Any(row => row.Account != "new-user"), "删除账号从两级GM目录消失且保留其他账号");
        TestCheck.That(authentication.VerifyOrCreateLogin("new-user", Digest("test-password"), IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Failure == AuthenticationFailure.AccountDisabled &&
            !repository.SetDisabled("new-user", false), "删除账号不能由自动注册或解封恢复");
        var audit = File.ReadAllText(Path.Combine(directory, "gm-audit.jsonl"));
        TestCheck.That(!audit.Contains("test-password") && !audit.Contains("other-password") && !audit.Contains(Digest("test-password")) && owners.TrackedAccounts == 0,
            "账号审计不含密码或摘要，所有成功拒绝分支均释放租约");
    }
}
