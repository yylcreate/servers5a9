using System.Globalization;
using System.Text.Json;
using DfoServer.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal sealed record ClaimMailsBody(string Account, string Name, int CharacterId, bool? Confirm, bool? ReturnFirst,
        uint[]? Ids, bool? All);
    internal sealed record UnequipBody(string Account, string Name, int CharacterId, int Slot, int ItemId, string? UidText,
        bool? Confirm, bool? ReturnFirst);
    internal sealed record SortItemsBody(string Account, string Name, int CharacterId, bool? Confirm, bool? ReturnFirst,
        int Container = 0, int? Kind = null, byte Condition = 0);

    static void MapInventoryActions(WebApplication app, IGmWebData data)
    {
        app.MapPost("/api/mails/claim", (HttpContext http, ClaimMailsBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return Task.FromResult(bad);
            if (body.All == true ? body.Ids is { Length: > 0 } : body.Ids is not { Length: >= 1 and <= 100 } ||
                body.Ids.Any(id => id == 0 || id >= 0x40000000) || body.Ids.Distinct().Count() != body.Ids.Length)
                return Task.FromResult(Bad("请选择不重复的邮件编号，或单独选择全部可领取邮件"));
            return RunInventoryAction(http, data, new(body.Account, body.Name, body.CharacterId, "claim",
                body.ReturnFirst == true, body.Ids, body.All == true));
        });
        app.MapPost("/api/items/unequip", (HttpContext http, UnequipBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return Task.FromResult(bad);
            if (body.Slot is < 0 or > 35 || body.ItemId <= 0 || !long.TryParse(body.UidText,
                NumberStyles.None, CultureInfo.InvariantCulture, out long uid) || uid <= 0)
                return Task.FromResult(Bad("穿戴槽位、物品编号或实例 UID 无效，请重新读取"));
            return RunInventoryAction(http, data, new(body.Account, body.Name, body.CharacterId, "unequip",
                body.ReturnFirst == true, Slot: body.Slot, ItemId: body.ItemId, Uid: uid));
        });
        app.MapPost("/api/items/sort", (HttpContext http, SortItemsBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return Task.FromResult(bad);
            if (body.Container is not (0 or 1 or 2 or 7 or 12 or 38 or 46) || body.Condition > 7)
                return Task.FromResult(Bad("整理容器或条件无效"));
            return RunInventoryAction(http, data, new(body.Account, body.Name, body.CharacterId, "sort",
                body.ReturnFirst == true, Container: body.Container, Kind: body.Kind, Condition: body.Condition));
        });
    }
    static async Task<IResult> RunInventoryAction(HttpContext http, IGmWebData data, GmInventoryChange change)
    {
        string action = "inventory-" + change.Operation;
        try
        {
            var result = await data.ManageInventoryAsync(change);
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), action, change.Account + "/" + change.Name,
                JsonSerializer.Serialize(change), true, "", JsonSerializer.Serialize(result), "OK"));
            return Results.Json(new { ok = true, data = result });
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException or OverflowException or OperationCanceledException)
        {
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), action, change.Account + "/" + change.Name,
                JsonSerializer.Serialize(change), false, "", "", error.Message));
            return Bad(error.Message);
        }
    }
}
