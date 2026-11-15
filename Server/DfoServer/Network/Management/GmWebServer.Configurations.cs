using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    sealed record ConfigurationBody(long? ExpectedRevision, JsonElement Configuration, bool? Confirm);
    static void MapConfigurations(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/configurations/{name}", (string name) =>
        {
            if (name is not ("monster-ai" or "drop-control" or "raid-start")) return Bad("未知运行配置");
            try { return Results.Json(new { ok = true, data = data.ReadRuntimeConfiguration(name) }); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return Bad(error.Message); }
        });
        app.MapPost("/api/configurations/{name}", (HttpContext http, string name, ConfigurationBody body) =>
        {
            if (name is not ("monster-ai" or "drop-control" or "raid-start")) return Bad("未知运行配置");
            if (body.Confirm != true || body.ExpectedRevision is not >= 0 || body.Configuration.ValueKind != JsonValueKind.Object)
                return Bad("请重新读取配置并确认保存");
            try
            {
                var current = data.SaveRuntimeConfiguration(name, body.ExpectedRevision.Value, body.Configuration);
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "configuration", name,
                    "保存运行配置", true, "", "", "OK"));
                return Results.Json(new { ok = true, data = current });
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "configuration", name,
                    "保存运行配置", false, "", "", error.Message));
                return Bad(error.Message);
            }
        });
    }
}
