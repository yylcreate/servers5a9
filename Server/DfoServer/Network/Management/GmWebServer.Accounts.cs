using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal sealed record AccountWriteBody(string Account, string? Password, long Revision, bool? Disabled, bool? Confirm);
    internal sealed record AccountSupportBody(string Account, long? Revision, int[]? CharacterIds, bool? Confirm);
    static void MapAccounts(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/accounts/{account}/support", (string account) =>
            !Token.IsMatch(account) ? Bad("账号无效") : Reply(data.Command($"account {account} account-support")));
        app.MapPost("/api/account-support", (HttpContext http, AccountSupportBody body) =>
        {
            if (body.Confirm != true || !Token.IsMatch(body.Account ?? "")) return Bad("需要有效账号与确认");
            if (body.Revision is not >= 0 || body.CharacterIds is not { Length: <= 3 } ids ||
                ids.Any(id => id is < 1 or > ushort.MaxValue) || ids.Distinct().Count() != ids.Length)
                return Bad("支援角色须为最多三个不同的有效角色编号，并附读取版本");
            string selected = ids.Length == 0 ? "off" : string.Join(',', ids);
            return Run(http, data, "account-support", body.Account!, "*",
                $"account {body.Account} account-support {body.Revision} {selected}", null);
        });
        app.MapPost("/api/accounts/{operation}", (HttpContext http, string operation, AccountWriteBody body) =>
        {
            if (body.Confirm != true || operation is not ("register" or "password" or "status")) return Bad("需要明确账号操作并确认");
            try
            {
                var result = data.ManageAccount(operation, body.Account, body.Password, body.Revision, body.Disabled);
                // 审计只记录目标与操作，禁止记录密码或派生凭据。
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-" + operation, body.Account, operation, true, "", "", "OK"));
                return Results.Json(new { ok = true, data = result });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-" + operation, body.Account, operation, false, "", "", error.Message));
                return Bad(error.Message);
            }
        });
    }
}
