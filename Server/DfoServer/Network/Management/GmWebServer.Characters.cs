using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    internal sealed record SkillBody(string Account, string Name, int Skill, int Level, bool? Confirm);
    internal sealed record CharacterCopyBody(string Account, string Name, int SourceId, long Revision, string NewName, bool? Confirm);
    internal sealed record AdventureBody(string Account, string Action, int? Level, string? NewName, long Revision, bool? Confirm);
    internal sealed record BenefitBody(string Account, string Name, string Action, bool? Enabled, bool? Confirm);
    internal sealed record GuildCreateBody(string Account, string Name, string GuildName, int ExpectedCost, bool? Confirm);
    internal sealed record MarriageCreateBody(string Account, string Name, string PartnerAccount, string PartnerName, bool? Confirm);
    internal sealed record MarriageReplaceBody(string Account, string Name, int CharacterId, long Revision,
        string MarriageId, long MarriageRevision, string PartnerAccount, string PartnerName, int PartnerId,
        long PartnerRevision, bool? Confirm);
    internal sealed record CharacterProgressBody(string Account, string Name, string Operation, int CharacterId, long Revision,
        long? PvpRevision, int Level, int? Rating, int? PowerTitle, bool? Confirm);

    // 仅暴露明确的业务操作，复用游戏GM执行器的账号owner、资源校验及原子提交。
    static void MapCharacterOperations(WebApplication app, IGmWebData data)
    {
        MapAppearance(app, data);
        app.MapGet("/api/characters/{account}/{name}/management-benefits", (string account, string name) =>
            !Token.IsMatch(account) || !Token.IsMatch(name) ? Bad("账号或角色名无效") :
                Reply(data.Command($"account {account} benefit-status {name}")));
        app.MapGet("/api/characters/{account}/{name}/management-social", (string account, string name) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            try { return Results.Json(new { ok = true, data = data.ReadCharacterSocial(account, name) }); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { return Bad(error.Message); }
        });
        app.MapPost("/api/characters/social", (HttpContext http, Infrastructure.GmSocialChange body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            if (body.Operation is not ("guild-values" or "guild-name" or "guild-npcs-max" or "marriage-max") || body.CharacterId is < 1 or > ushort.MaxValue || body.Revision < 0)
                return Bad("角色身份或公会婚姻操作无效");
            if (body.Operation == "marriage-max" ? body.MarriageRevision is not > 0 || !Guid.TryParseExact(body.MarriageId, "N", out _) :
                body.GuildId is not > 0 || body.GuildRevision is not >= 0) return Bad("公会或婚姻身份及版本不完整，请重新读取");
            try
            {
                var result = data.ManageCharacterSocial(body);
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), body.Operation, body.Account + "/" + body.Name,
                    "公会或婚姻管理", true, body.Revision.ToString(), JsonSerializer.Serialize(result), "OK"));
                return Results.Json(new { ok = true, data = result });
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException or OverflowException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), body.Operation, body.Account + "/" + body.Name,
                    "公会或婚姻管理", false, body.Revision.ToString(), "", error.Message));
                return Bad(error.Message);
            }
        });
        app.MapGet("/api/characters/{account}/{name}/management-progress", (string account, string name) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            try { return Results.Json(new { ok = true, data = data.ReadCharacterProgress(account, name) }); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { return Bad(error.Message); }
        });
        app.MapPost("/api/characters/progress", (HttpContext http, CharacterProgressBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            if (body.Operation is not ("honor" or "pvp") || body.CharacterId <= 0 || body.Revision < 0 || body.Level < 0 ||
                body.Rating is < 0 || body.PowerTitle is < 0 or > 9 || body.Operation == "pvp" && body.PvpRevision is not >= 0)
                return Bad("角色身份、版本或进度参数无效，请重新读取");
            try
            {
                var actual = data.ManageCharacterProgress(body.Account, body.Name, body.Operation, body.CharacterId,
                    body.Revision, body.PvpRevision, body.Level, body.Rating, body.PowerTitle);
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "character-" + body.Operation, body.Account + "/" + body.Name,
                    "修改管理进度", true, body.Revision.ToString(), JsonSerializer.Serialize(actual), "OK"));
                return Results.Json(new { ok = true, data = actual });
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "character-" + body.Operation, body.Account + "/" + body.Name,
                    "修改管理进度", false, body.Revision.ToString(), "", error.Message));
                return Bad(error.Message);
            }
        });
        app.MapPost("/api/skills", (HttpContext http, SkillBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            if (body.Skill is < 1 or > ushort.MaxValue || body.Level is < 0 or > byte.MaxValue) return Bad("技能编号或等级无效");
            return Run(http, data, "skill", body.Account, body.Name,
                $"account {body.Account} skill {body.Name} {body.Skill} {body.Level}", $"account {body.Account} skill-list {body.Name}");
        });
        app.MapPost("/api/characters/copy", (HttpContext http, CharacterCopyBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            if (body.NewName is null || !DfoServer.Game.Characters.CharacterName.IsValid(body.NewName) || body.SourceId is < 1 or > ushort.MaxValue || body.Revision < 0)
                return Bad("新角色名称或原角色凭据无效");
            // sourceId/revision由真实复制事务再次校验，迟到请求不得复制新的角色快照。
            return Run(http, data, "character-copy", body.Account, body.Name,
                $"account {body.Account} character-copy {body.Name} {body.SourceId} {body.Revision} {body.NewName}", null);
        });
        app.MapGet("/api/accounts/{account}/adventure", (string account) =>
            !Token.IsMatch(account) ? Bad("账号无效") : Reply(data.Command($"account {account} adventure status")));
        app.MapPost("/api/adventure", (HttpContext http, AdventureBody body) =>
        {
            if (!Token.IsMatch(body.Account ?? "") || body.Confirm != true || body.Revision < 0) return Bad("需要合法账号、当前版本与确认");
            string value;
            if (body.Action == "level" && body.Level is >= 1 and <= 255) value = body.Level.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            else if (body.Action == "name" && body.NewName is { Length: >= 1 and <= 16 } name && name.All(c => char.IsLetterOrDigit(c) || c == '_')) value = name;
            else return Bad("冒险团等级或名称无效");
            return Run(http, data, "adventure-" + body.Action, body.Account!, "*",
                $"account {body.Account} adventure {body.Action} {value} {body.Revision}", $"account {body.Account} adventure status");
        });
        app.MapPost("/api/adventurer-benefit", (HttpContext http, BenefitBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            string? command = body.Action switch
            {
                "lucky-profession" when body.Enabled is { } enabled => $"lucky-profession {body.Name} {(enabled ? "on" : "off")}",
                "returning-adventurer" => $"returning-adventurer {body.Name}",
                _ => null
            };
            return command is null ? Bad("冒险家资格操作无效") : Run(http, data, body.Action, body.Account, body.Name, $"account {body.Account} {command}", null);
        });
        app.MapPost("/api/guild/create", (HttpContext http, GuildCreateBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            if (string.IsNullOrWhiteSpace(body.GuildName) || body.GuildName.Length > 14 || body.GuildName.Any(char.IsControl) || body.ExpectedCost < 0)
                return Bad("公会名称或费用无效，请先读取建会费用");
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(body.GuildName));
            return Run(http, data, "guild-create", body.Account, body.Name,
                $"account {body.Account} guild-create {body.Name} {encoded} {body.ExpectedCost}", null);
        });
        app.MapPost("/api/marriage/create", (HttpContext http, MarriageCreateBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            if (!Token.IsMatch(body.PartnerAccount ?? "") || !Token.IsMatch(body.PartnerName ?? "") || body.Account == body.PartnerAccount && body.Name == body.PartnerName)
                return Bad("请选择合法的对方账号和角色，不能与自己结婚");
            return Run(http, data, "direct-marriage", body.Account, body.Name,
                $"account {body.Account} direct-marriage {body.Name} {body.PartnerAccount} {body.PartnerName}", null);
        });
        app.MapPost("/api/marriage/replace", (HttpContext http, MarriageReplaceBody body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            if (!Token.IsMatch(body.PartnerAccount ?? "") || !Token.IsMatch(body.PartnerName ?? "") ||
                body.CharacterId is < 1 or > ushort.MaxValue || body.PartnerId is < 1 or > ushort.MaxValue ||
                body.CharacterId == body.PartnerId || body.Revision < 0 || body.PartnerRevision < 0 ||
                body.MarriageRevision <= 0 || !Guid.TryParseExact(body.MarriageId, "N", out var marriage) || marriage == Guid.Empty)
                return Bad("角色或婚姻身份及版本不完整，请重新读取双方状态");
            return Run(http, data, "marriage-replace", body.Account, body.Name,
                FormattableString.Invariant($"account {body.Account} marriage-replace {body.Name} {body.PartnerAccount} {body.PartnerName} {body.CharacterId} {body.Revision} {body.MarriageId} {body.MarriageRevision} {body.PartnerId} {body.PartnerRevision}"), null);
        });
    }
}
