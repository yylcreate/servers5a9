using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    // 已迁出的展示入口明确返回 410，防止旧工具将空图或基础人物误当作成功结果。
    static IResult LocalDisplayResource() => Results.Json(new
    {
        ok = false, error = "物品展示与外观合成已迁至独立 GM，请使用新版工具和本地资源。", code = "local_gm_resource"
    }, statusCode: StatusCodes.Status410Gone);

    static void MapAvatar(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/characters/{account}/{name}/portrait", LocalDisplayResource);
        app.MapGet("/api/characters/{account}/{name}/portrait/layers", LocalDisplayResource);
    }
}
