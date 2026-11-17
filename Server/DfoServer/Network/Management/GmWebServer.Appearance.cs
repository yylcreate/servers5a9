using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    static void MapAppearance(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/characters/{account}/{name}/management-appearance", (string account, string name) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            try { return Results.Json(new { ok = true, data = data.ReadCharacterAppearance(account, name) }); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { return Bad(error.Message); }
        });
        app.MapPost("/api/characters/appearance", (HttpContext http, Infrastructure.GmAppearanceChange body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            try
            {
                var result = data.ManageCharacterAppearance(body);
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "appearance-" + body.Mode, body.Account + "/" + body.Name,
                    "外观解锁", true, body.Revision.ToString(), JsonSerializer.Serialize(result), "OK"));
                return Results.Json(new { ok = true, data = result });
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException or OverflowException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "appearance-" + body.Mode, body.Account + "/" + body.Name,
                    "外观解锁", false, body.Revision.ToString(), "", error.Message));
                return Bad(error.Message);
            }
        });
    }
}
