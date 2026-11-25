using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DfoServer.Network.Management;

internal sealed record GmWebStatus(int Pid, DateTimeOffset StartedAt, int ChannelPort, int GamePort, int GmPort, int GmWebPort,
    string PvfPath, string DataDirectory, int Online, long? MemoryBytes = null);
internal sealed record GmWebAccount(string Account, bool Disabled, long Revision, int Characters);
internal sealed record GmWebCharacter(int Id, int Slot, string Name, int Job, int GrowType, int Level, long Gold, long Revision);

// GM 站点读取服务进程内数据的窄接口；由 ServerRuntime 用同一份已加载资源与存档实现。
internal interface IGmWebData
{
    GmWebStatus Status();
    OnlineCharacterView[] Online();
    GmWebAccount[] Accounts();
    GmWebCharacter[]? Characters(string account);
    // 经服务进程内的开发 GM 执行器运行一行命令（与 --gm-port 同一入口，在线角色走原 owner 的在线提交路径）。
    string Command(string line);
    Task<object> ManageInventoryAsync(Infrastructure.GmInventoryChange change) =>
        throw new InvalidOperationException("此服务未开放邮箱与背包管理动作");
    object ManageAccount(string operation, string account, string? password, long revision, bool? disabled) =>
        throw new InvalidOperationException("此服务未开放账号管理接口");
    object ReadCharacterProgress(string account, string name) => throw new InvalidOperationException("此服务未开放荣誉与决斗管理");
    object ManageCharacterProgress(string account, string name, string operation, int characterId, long revision,
        long? pvpRevision, int level, int? rating, int? powerTitle) => throw new InvalidOperationException("此服务未开放荣誉与决斗管理");
    object ReadCharacterAppearance(string account, string name) => throw new InvalidOperationException("此服务未开放外观管理");
    object ManageCharacterAppearance(Infrastructure.GmAppearanceChange change) => throw new InvalidOperationException("此服务未开放外观管理");
    object ReadCharacterSocial(string account, string name) => throw new InvalidOperationException("此服务未开放公会与婚姻管理");
    object ManageCharacterSocial(Infrastructure.GmSocialChange change) => throw new InvalidOperationException("此服务未开放公会与婚姻管理");
    object ReadRuntimeConfiguration(string name) => throw new InvalidOperationException("此服务未开放运行配置接口");
    object SaveRuntimeConfiguration(string name, long expectedRevision, JsonElement configuration) => throw new InvalidOperationException("此服务未开放运行配置接口");
    // 让在线角色回到选角界面（小退）；没有在线会话或角色不匹配返回 false。
    Task<bool> ForceReturnAsync(string account, string? name);
    // 断开该账号的在线连接（与重复登录顶号同一断线回调）；没有在线会话返回 false。
    bool Disconnect(string account) => false;
    // 金币邮件：走 MailboxService.Deliver，在线与离线都不需要小退。返回 "OK {json}" 或 "ERR 原因"。
    string DeliverGoldMail(string account, string name, uint gold, string text);
    // 邮件投递后提醒在线角色“新邮件”（只对正在游戏的该角色生效）。
    void NotifyMailArrived(string account, string name);
    // 物品图标（PNG，找不到客户端 ImagePacks2 或该物品无图标时为 null）与脚本预览。
    // 快捷物品清单（存档目录 gm-quick-items.json，JSON 数组）。
    string ReadQuickItems();
    void WriteQuickItems(string json);
    // 三张团本卡的每周时段（数据目录 gm-raid-windows.json，不进角色库）。
    string ReadRaidWindows();
    void WriteRaidWindows(string json);
    object? EventResources(int offset, int limit, string? query, string kind) => null;
    object? EventBusinessStatus() => null;
    object? PromotionActivities() => null;
    object SetPromotionEnabled(GameWorld.Items.PromotionScope scope, long expectedRevision, bool enabled) =>
        throw new InvalidOperationException("礼包配置控制尚未装配");
    GmAudit Audit { get; }
}

// 内嵌Kestrel：所有网页端口复用服务端监听IP，Host只接受实际本地端点及回环localhost。
// 管理写接口须带X-GM-Request和confirm=true，Origin须同源，每次写操作写审计。
internal static partial class GmWebServer
{
    public static Task RunAsync(int port, IGmWebData data, CancellationToken stop,
        PacketCapture? capture = null, ServerOptions? options = null) => RunCoreAsync(port, null, data, stop, capture, options, null);

    public static async Task RunWithRechargeAsync(int port, int rechargePort, IGmWebData data, CancellationToken stop,
        PacketCapture? capture = null, ServerOptions? options = null, Action<bool>? started = null,
        Action<Exception>? unavailable = null, Func<string, byte[]?>? geometry = null,
        MapGeometryHttpSnapshot? geometrySnapshot = null)
    {
        bool bound = false;
        try
        {
            await RunCoreAsync(port, rechargePort, data, stop, capture, options,
                () => { bound = true; started?.Invoke(true); }, clientPages: true, geometry: geometry, geometrySnapshot: geometrySnapshot);
        }
        catch (Exception error) when (!bound && !stop.IsCancellationRequested && error is IOException or SocketException)
        {
            // Kestrel绑定失败会释放同一应用的全部端点；仅重新建立独立配置的GM入口，不探测后抢占端口。
            if (port != 0 && port != rechargePort)
                await RunCoreAsync(port, null, data, stop, capture, options,
                    () => { unavailable?.Invoke(error); started?.Invoke(false); }, clientPages: true, geometry: geometry, geometrySnapshot: geometrySnapshot);
            else
            {
                unavailable?.Invoke(error);
                started?.Invoke(false);
                try { await Task.Delay(Timeout.Infinite, stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }

    static async Task RunCoreAsync(int port, int? rechargePort, IGmWebData data, CancellationToken stop,
        PacketCapture? capture, ServerOptions? options, Action? started, bool clientPages = false, Func<string, byte[]?>? geometry = null,
        MapGeometryHttpSnapshot? geometrySnapshot = null)
    {
        if (port is < 0 or > 65535 || port == 0 && rechargePort is null || rechargePort is < 1 or > 65535)
            throw new InvalidDataException("Invalid GM web port");
        var listenAddress = IPAddress.Parse((options ?? new ServerOptions()).ListenAddress);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // 任务“全部完成”会一次提交当前筛选的编号列表，3000 个编号的 JSON 超过 16KB。
            kestrel.Limits.MaxRequestBodySize = 128 * 1024;
            foreach (int endpoint in new[] { port, rechargePort ?? 0 }.Where(value => value != 0).Distinct())
                kestrel.Listen(listenAddress, endpoint, listen => listen.Protocols = HttpProtocols.Http1);
        });
        await using var app = builder.Build();
        using var packetRequests = new SemaphoreSlim(8, 8);
        Map(app, data, port, clientPages);
        if (clientPages)
        {
            MapRecharge(app, data);
            MapClientPages(app);
            MapClientGeometry(app, geometry);
            MapClientGeometryBatch(app, () => geometrySnapshot);
        }
        if (port != 0 && capture is not null && options is not null)
            MapPacketQueries(app, capture, options, data.Status().StartedAt, packetRequests, stop);
        await app.StartAsync(stop);
        started?.Invoke();
        try { await Task.Delay(Timeout.Infinite, stop); }
        catch (OperationCanceledException) { }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    static readonly Regex Token = new(@"^[^\s\p{C}]{1,32}$", RegexOptions.Compiled);
    static readonly Regex Amplify = new(@"^amp:[1-4]:[0-9]{1,10}$", RegexOptions.Compiled);
    static readonly Regex Tag = new(@"^[^\s\p{C}]{1,32}$", RegexOptions.Compiled);

    internal static void Map(WebApplication app, IGmWebData data, int managementPort, bool clientPages = false)
    {
        app.Use(CreateRequestBoundary(managementPort, clientPages));
        if (managementPort == 0) return;
        app.MapGet("/api/status", () => Results.Json(data.Status()));
        app.MapGet("/api/online", () => Results.Json(data.Online()));
        app.MapGet("/api/accounts", () => Results.Json(data.Accounts()));
        MapAccounts(app, data);
        app.MapGet("/api/accounts/{account}/characters", (string account) =>
            data.Characters(account) is { } rows ? Results.Json(rows) : Results.NotFound(new { error = "账号不存在" }));
        MapReads(app, data);
        MapWrites(app, data);
        MapOperations(app, data);
        MapInventoryActions(app, data);
        MapCharacterOperations(app, data);
        MapAvatar(app, data);
        MapConfigurations(app, data);
    }

    // 只读详情与物品库：全部是已有 GM 查询命令的 JSON 结果，不改库。
    static void MapReads(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/professions", () => Reply(data.Command("profession-options")));
        app.MapGet("/api/characters/{account}/{name}/identity", (string account, string name) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            var character = data.Characters(account)?.SingleOrDefault(row => row.Name == name);
            return character is null ? Results.NotFound(new { ok = false, error = "角色不存在，请刷新账号名册" }) :
                Results.Json(new { ok = true, data = new { account, character.Id, character.Name, character.Job, character.GrowType, character.Level, character.Revision } });
        });
        app.MapGet("/api/characters/{account}/{name}/{section}", (string account, string name, string section, string? q, string? category, string? status, int? page, int? pageSize, string? job) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            string? command = section switch
            {
                "inventory" => $"account {account} items {name}",
                "mails" => $"account {account} mails {name}",
                "wallet" => $"account {account} wallet {name}",
                "summary" => $"account {account} show {name}",
                "quests" => $"account {account} quests {name}",
                "skills" => $"account {account} skills {name}",
                "stats" => $"account {account} stats {name}",
                "skill-list" => $"account {account} skill-list {name}",
                "equip-slots" => $"account {account} equip-slots {name}",
                "appearance" => $"account {account} appearance {name}",
                "expert-job" => $"account {account} expert-job {name}",
                "growth" => $"account {account} grow-options {name}",
                "guild-create-info" => $"account {account} guild-create-info {name}",
                "adventure" => $"account {account} adventure status",
                "lucky-profession" => $"account {account} lucky-profession {name} status",
                "titles" when q is null || Keyword(q) => $"account {account} title-list {name} {q}".TrimEnd(),
                "quest-search" when (q is null || Keyword(q) && !Regex.IsMatch(q, "(^| )(cat|st|job|page|size):")) && (category is null || category == "*" || Regex.IsMatch(category, "^[a-z]{1,16}$"))
                    && (status is null || status is "*" or "todo" or "active" or "done") && (job is null || job is "mine" or "any") =>
                    $"account {account} quest-search {name} cat:{(string.IsNullOrEmpty(category) ? "*" : category)} st:{(string.IsNullOrEmpty(status) ? "*" : status)} job:{(job ?? "mine")} page:{Math.Clamp(page ?? 1, 1, 100000)} size:{Math.Clamp(pageSize ?? 50, 1, 500)} {q}".TrimEnd(),
                _ => null
            };
            return command is null ? Results.NotFound(new { error = "未知分区" }) : Reply(data.Command(command));
        });
        app.MapGet("/api/exp-table", () => Reply(data.Command("exp-table")));
        app.MapGet("/api/debug", (string? account) => account is not null && !Token.IsMatch(account)
            ? Bad("账号无效") : Results.Json(new { ok = true, data = DebugState(data, account) }));
        app.MapGet("/api/support-companions", () => Reply(data.Command("support-profile")));
        app.MapPost("/api/support-companions", (HttpContext http, SupportCompanionsBody b) =>
        {
            if (b.Confirm != true) return Bad("需要二次确认");
            if (b.Companions is null || b.Companions.Length > 3 ||
                b.Companions.Any(name => name is not ("wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor")))
                return Bad("支援兵名单无效");
            string[] names = ["wangfugui", "female-crusader", "enchantress"];
            if (b.Tiers is null || b.Tiers.Count != names.Length ||
                names.Any(name => !b.Tiers.TryGetValue(name, out var tier) || tier is not ("entry" or "graduate" or "huge")))
                return Bad("请同时提交奶爸、奶妈、小魔女的门槛、毕业或超大档次");
            string selection = b.Companions.Length == 0 ? "off" : string.Join(',', b.Companions);
            string command = $"support-profile {selection} {string.Join(' ', names.Select(name => b.Tiers[name]))}";
            return Run(http, data, "support-companions", "-", "-", command, "support-profile");
        });
        app.MapPost("/api/disconnect", (HttpContext http, KickBody b) =>
        {
            if (string.IsNullOrEmpty(b.Account) || !Token.IsMatch(b.Account)) return Bad("账号无效");
            if (b.Confirm != true) return Bad("需要二次确认");
            bool ok = data.Disconnect(b.Account);
            string result = ok ? "OK 已断开该账号的连接" : "ERR 账号不在线";
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "disconnect", b.Account + "/*", "disconnect " + b.Account, ok, "", "", result));
            return Reply(result);
        });
        app.MapGet("/api/items/categories", LocalDisplayResource);
        app.MapGet("/api/items/search", LocalDisplayResource);
        app.MapGet("/api/items/filter", LocalDisplayResource);
        app.MapGet("/api/items/stat-keys", LocalDisplayResource);
        app.MapGet("/api/index-status", LocalDisplayResource);
        app.MapGet("/api/items/{id:int}", (int id) => Reply(data.Command($"item-info {id}")));
        app.MapGet("/api/items/{id:int}/icon", LocalDisplayResource);
        app.MapGet("/api/items/{id:int}/preview", LocalDisplayResource);
        app.MapGet("/api/audit", (HttpContext http, int? limit, int? page, int? pageSize, string? account, string? action, string? from, string? to, string? ok, string? format) =>
        {
            if ((account is not null && !Token.IsMatch(account)) || (action is not null && !Token.IsMatch(action))) return Bad("过滤参数含空白或控制字符");
            DateTimeOffset? start = null, end = null;
            if (from is not null) { if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var f)) return Bad("from 时间格式无效"); start = f; }
            if (to is not null) { if (!DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var t)) return Bad("to 时间格式无效"); end = t; if (System.Text.RegularExpressions.Regex.IsMatch(to, "^[0-9]{4}-[0-9]{2}-[0-9]{2}$")) end = t.AddDays(1).AddTicks(-1); }
            bool? success = ok is "1" or "true" ? true : ok is "0" or "false" ? false : null;
            var all = data.Audit.Query(page is null ? limit ?? 200 : 5000, account, action, start, end, success);
            var rows = all;
            if (page is { } pageNo)
            {
                // 分页：总数放在 X-Total-Count 响应头里，响应体仍是行数组（兼容旧调用）。
                int size = Math.Clamp(pageSize ?? 50, 1, 500);
                http.Response.Headers["X-Total-Count"] = all.Length.ToString();
                rows = [.. all.Skip((Math.Clamp(pageNo, 1, 100000) - 1) * size).Take(size)];
            }
            if (string.Equals(format, "csv", StringComparison.Ordinal))
                return Results.File(System.Text.Encoding.UTF8.GetBytes(GmAudit.ToCsv(rows)), "text/csv; charset=utf-8", "gm-audit.csv");
            return Results.Json(rows);
        });
    }

    // 写操作：邮件发放、强制小退、钱包/等级/转职（后三者由开发 GM 的在线提交或租约路径执行）。
    static void MapWrites(WebApplication app, IGmWebData data)
    {
        app.MapPost("/api/mail/item", (HttpContext http, MailItemBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.ItemId <= 0 || b.Count is < 1 or > 99999 || b.Upgrade is < 0 or > 31 || b.Refine is < 0 or > 99 ||
                b.Amp is not null && !Amplify.IsMatch(b.Amp) && b.Amp != "amp:0:0" || b.Ability is < 0 or > 65535) return Bad("物品参数无效");
            if (b.ClearPeriod == true && b.Expire is not null) return Bad("期限不能同时改为不过期和指定时间");
            if (b.Expire is < 1) return Bad("到期时间无效");
            if (b.Quality is < 1 or > 100) return Bad("品级要填 1-100（100 = 最上级）");
            return Run(http, data, "mail-item", b.Account, b.Name, $"account {b.Account} grant {b.Name} {b.ItemId} {b.Count} {b.Upgrade} {b.Refine} mail{(b.Amp is null ? "" : " " + b.Amp)}{(b.Unseal == true ? " seal:open" : "")}{(b.Ability is null ? "" : " ability:" + b.Ability)}{(b.Quality is null ? "" : " quality:" + b.Quality)}{(b.ClearPeriod == true ? " period:off" : "")}{(b.Expire is null ? "" : " expire:" + b.Expire)}", null);
        });
        app.MapPost("/api/mail/set", (HttpContext http, MailSetBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.SetIndex <= 0 || b.Upgrade is < 0 or > 31 || b.Refine is < 0 or > 99 || !ValidSetMembers(b.Members)) return Bad("套装参数无效");
            return Run(http, data, "mail-set", b.Account, b.Name, $"account {b.Account} set-grant {b.Name} {b.SetIndex} {b.Upgrade} {b.Refine} mail members:{string.Join(',', b.Members!)}", null);
        });
        app.MapPost("/api/mail/gold", (HttpContext http, MailGoldBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Gold is < 1 or > 2_000_000_000) return Bad("金币须在 1–2000000000");
            string text = string.IsNullOrWhiteSpace(b.Text) ? "开发GM发放金币" : b.Text.Trim();
            if (text.Length > 60 || text.Any(char.IsControl)) return Bad("邮件文字无效");
            return Run(http, data, "mail-gold", b.Account, b.Name, $"mail-gold {b.Account} {b.Name} {b.Gold}", null,
                () => data.DeliverGoldMail(b.Account, b.Name, (uint)b.Gold, text));
        });
        app.MapPost("/api/kick", async (HttpContext http, KickBody b) =>
        {
            if (string.IsNullOrEmpty(b.Account) || !Token.IsMatch(b.Account) || b.Name is not null && !Token.IsMatch(b.Name)) return Bad("账号或角色名无效");
            if (b.Confirm != true) return Bad("需要二次确认");
            bool ok = await data.ForceReturnAsync(b.Account, b.Name);
            string result = ok ? "OK 已让角色回到选角" : "ERR 账号不在线，或指定角色不在游戏中";
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "force-return", b.Account + "/" + (b.Name ?? "*"), "force-return",
                ok, "", "", result));
            return Reply(result);
        });
        app.MapPost("/api/gold", (HttpContext http, GoldBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Gold is < 0 or > int.MaxValue) return Bad("金币须在 0–2147483647");
            return Run(http, data, "gold", b.Account, b.Name, $"account {b.Account} gold {b.Name} {b.Gold}", $"account {b.Account} wallet {b.Name}");
        });
        app.MapPost("/api/currency", (HttpContext http, CurrencyBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (string.IsNullOrEmpty(b.Key) || !Token.IsMatch(b.Key) || b.Op is not ("set" or "add" or "sub") || b.Amount is < 0 or > int.MaxValue) return Bad("货币参数无效");
            return Run(http, data, "currency", b.Account, b.Name, $"account {b.Account} currency {b.Name} {b.Key} {b.Op} {b.Amount}", $"account {b.Account} wallet {b.Name}");
        });
        app.MapPost("/api/level", (HttpContext http, LevelBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Level is < 1 or > 95) return Bad("等级须在 1–95");
            return Run(http, data, "level", b.Account, b.Name, $"account {b.Account} level {b.Name} {b.Level}", $"account {b.Account} show {b.Name}");
        });
        // 剧情等级（story 命令，0–95）：只改角色的剧情进度等级，不改等级、经验和任务。
        app.MapPost("/api/story", (HttpContext http, LevelBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Level is < 0 or > 95) return Bad("剧情等级须在 0–95");
            return Run(http, data, "story", b.Account, b.Name, $"account {b.Account} story {b.Name} {b.Level}", $"account {b.Account} show {b.Name}");
        });
        app.MapPost("/api/exp", (HttpContext http, ExpBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Exp is < 0 or > 6_000_000_000L) return Bad("累计经验须在 0–6000000000");
            string table = data.Command("exp-table");
            if (!table.StartsWith("OK ", StringComparison.Ordinal)) return Reply(table);
            using var document = System.Text.Json.JsonDocument.Parse(table[3..]);
            int level = 1;
            foreach (var row in document.RootElement.GetProperty("levels").EnumerateArray())
                if (row.GetProperty("start").GetUInt64() <= (ulong)b.Exp) level = row.GetProperty("level").GetInt32();
            return Run(http, data, "level", b.Account, b.Name, $"account {b.Account} level {b.Name} {level}", $"account {b.Account} show {b.Name}");
        });
        app.MapPost("/api/job", (HttpContext http, JobBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Branch is < 0 or > 5 || b.Awakening is < 0 or > 2) return Bad("分支或觉醒无效");
            if (b.Job is < 0 or > 15) return Bad("基础职业无效");
            string command = b.Job is { } job
                ? $"account {b.Account} profession {b.Name} {job} {b.Branch} {b.Awakening}"
                : $"account {b.Account} grow {b.Name} {b.Branch} {b.Awakening}";
            return Run(http, data, "job", b.Account, b.Name, command, $"account {b.Account} show {b.Name}");
        });
        // 黑钻会员（契约类型 56）：账号级资格，与命令行 black-diamond 同一提交入口；天数 0 清空到期时间。
        app.MapPost("/api/black-diamond", (HttpContext http, BlackDiamondBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Days is < 0 or > 3650) return Bad("黑钻天数须在 0–3650");
            return Run(http, data, "black-diamond", b.Account, b.Name, $"account {b.Account} black-diamond {b.Name} {b.Days}", $"account {b.Account} wallet {b.Name}");
        });
        // 副职业类型与等级：等级按 PVF [expertness exp] 阈值换算成累计熟练度写入（1–11 级）。
        app.MapPost("/api/expert-job", (HttpContext http, ExpertJobBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Type is < 1 or > 4) return Bad("副职业类型须为 1–4");
            if (b.Level is < 1 or > 11) return Bad("副职业等级须在 1–11");
            return Run(http, data, "expert-job", b.Account, b.Name,
                $"account {b.Account} expert-job {b.Name} {b.Type} {b.Level}", $"account {b.Account} expert-job {b.Name}");
        });
        app.MapGet("/api/characters/{account}/{name}/set/{index:int}", (string account, string name, int index, string? members) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name) || index <= 0) return Bad("账号、角色或套装编号无效");
            if (string.IsNullOrWhiteSpace(members)) return Bad("套装成员清单无效");
            var parsed = new List<int>();
            foreach (string part in members.Split(','))
            {
                if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id) || id <= 0)
                    return Bad("套装成员清单无效");
                parsed.Add(id);
            }
            int[] ids = [.. parsed];
            if (!ValidSetMembers(ids)) return Bad("套装成员清单无效");
            return Reply(data.Command($"account {account} set-members {name} {index} members:{string.Join(',', ids)}"));
        });
        app.MapGet("/api/characters/{account}/{name}/growth", (string account, string name) =>
            !Token.IsMatch(account) || !Token.IsMatch(name) ? Bad("账号或角色名无效") : Reply(data.Command($"account {account} grow-options {name}")));
        app.MapPost("/api/debug", (HttpContext http, DebugBody b) =>
        {
            if (b.Confirm != true) return Bad("需要二次确认");
            if (b.Key == "support-companions")
            {
                // 这里只校验传输标记，分组数量与重复项由同一开发命令执行器原子校验。
                string[] names = b.Value?.Split(',') ?? [];
                if (b.Value != "off" && (names.Length is < 1 or > 3 ||
                    names.Any(name => name is not ("wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor"))))
                    return Bad("支援兵选择无效");
                return Run(http, data, "debug", "-", b.Key, $"{b.Key} {b.Value}", b.Key);
            }
            if (b.Key == "support-companion")
            {
                if (b.Value is not ("off" or "wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor"))
                    return Bad("支援兵选择无效");
                return Run(http, data, "debug", "-", b.Key, $"{b.Key} {b.Value}", b.Key);
            }
            if (b.Value is not ("on" or "off")) return Bad("开关须为 on 或 off");
            if (b.Key == "infinite-fatigue")
            {
                if (string.IsNullOrEmpty(b.Account) || !Token.IsMatch(b.Account)) return Bad("须指定当前账号");
                return Run(http, data, "debug", b.Account, b.Key, $"account {b.Account} infinite-fatigue {b.Value}", $"account {b.Account} infinite-fatigue");
            }
            if (b.Key is not ("infinite-fatigue" or "cash-shop-expiration" or "cash-shop-usable-period" or "pc-room" or
                "summon-wangfugui" or "summon-guangbing" or "summon-female-crusader" or "summon-enchantress")) return Bad("未知调试开关");
            return Run(http, data, "debug", "-", b.Key, $"{b.Key} {b.Value}", b.Key);
        });
    }

    static Dictionary<string, object?> DebugState(IGmWebData data, string? account = null)
    {
        bool? Flag(string command, string property)
        {
            string result = data.Command(command);
            if (!result.StartsWith("OK ", StringComparison.Ordinal)) return null;
            try
            {
                using var document = JsonDocument.Parse(result[3..]);
                return document.RootElement.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? value.GetBoolean() : null;
            }
            catch (JsonException) { return null; }
        }
        string[]? selections = null;
        JsonElement? companionTiers = null, companionProfiles = null, supportedCompanions = null, unavailableCompanions = null;
        string companion = data.Command("support-companion");
        if (companion.StartsWith("OK ", StringComparison.Ordinal))
        {
            try
            {
                using var document = JsonDocument.Parse(companion[3..]);
                if (document.RootElement.TryGetProperty("supportCompanionTiers", out var tiers) && tiers.ValueKind == JsonValueKind.Object)
                    companionTiers = tiers.Clone();
                if (document.RootElement.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array)
                    companionProfiles = profiles.Clone();
                if (document.RootElement.TryGetProperty("supportedCompanions", out var supported) && supported.ValueKind == JsonValueKind.Array)
                    supportedCompanions = supported.Clone();
                if (document.RootElement.TryGetProperty("unavailableCompanions", out var unavailable) && unavailable.ValueKind == JsonValueKind.Array)
                    unavailableCompanions = unavailable.Clone();
                if (document.RootElement.TryGetProperty("supportCompanions", out var values) && values.ValueKind == JsonValueKind.Array &&
                    values.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String &&
                        value.GetString() is "wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor"))
                {
                    selections = values.EnumerateArray().Select(value => value.GetString()!).ToArray();
                }
                else if (document.RootElement.TryGetProperty("supportCompanion", out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is "off" or "wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor")
                    selections = value.GetString() == "off" ? [] : [value.GetString()!];
            }
            catch (JsonException) { }
        }
        return new()
        {
            ["infiniteFatigue"] = account is null ? null : Flag($"account {account} infinite-fatigue", "infiniteFatigue"),
            ["ignoreAbsoluteExpiration"] = Flag("cash-shop-expiration", "ignoreAbsoluteExpiration"),
            ["ignoreUsablePeriod"] = Flag("cash-shop-usable-period", "ignoreUsablePeriod"),
            ["premiumPcRoom"] = Flag("pc-room", "premiumPcRoom"),
            ["supportCompanion"] = selections is null ? null : selections.FirstOrDefault(name => name is not ("guangbing" or "nen-emperor")) ?? selections.FirstOrDefault() ?? "off",
            ["supportCompanions"] = selections,
            ["supportedCompanions"] = supportedCompanions,
            ["unavailableCompanions"] = unavailableCompanions,
            ["supportCompanionTiers"] = companionTiers,
            ["profiles"] = companionProfiles,
            ["supportAuxiliary"] = selections is null ? null : selections.FirstOrDefault(name => name is not ("guangbing" or "nen-emperor")) ?? "off",
            ["supportSynergies"] = selections?.Where(name => name is "guangbing" or "nen-emperor").ToArray(),
            ["supportAuxiliaryLimit"] = 1,
            ["supportSynergyLimit"] = 2,
            ["summonWangFugui"] = selections?.Contains("wangfugui"),
            ["summonGuangbing"] = selections?.Contains("guangbing"),
            ["summonFemaleCrusader"] = selections?.Contains("female-crusader"),
            ["summonEnchantress"] = selections?.Contains("enchantress"),
            ["summonNenEmperor"] = selections?.Contains("nen-emperor")
        };
    }

    internal sealed record MailItemBody(string Account, string Name, int ItemId, int Count, int Upgrade, int Refine, string? Amp, bool? Confirm, bool? Unseal = null, int? Ability = null, bool? ClearPeriod = null, int? Expire = null, int? Quality = null);
    internal sealed record MailSetBody(string Account, string Name, int SetIndex, int Upgrade, int Refine, bool? Confirm, int[]? Members = null);
    internal sealed record MailGoldBody(string Account, string Name, long Gold, string? Text, bool? Confirm);
    internal sealed record KickBody(string Account, string? Name, bool? Confirm);
    internal sealed record GoldBody(string Account, string Name, long Gold, bool? Confirm);
    internal sealed record CurrencyBody(string Account, string Name, string Key, string Op, long Amount, bool? Confirm);
    internal sealed record LevelBody(string Account, string Name, int Level, bool? Confirm);
    internal sealed record JobBody(string Account, string Name, int Branch, int Awakening, bool? Confirm, int? Job = null);
    internal sealed record BlackDiamondBody(string Account, string Name, int Days, bool? Confirm);
    internal sealed record ExpertJobBody(string Account, string Name, int Type, int Level, bool? Confirm);
    internal sealed record DebugBody(string Key, string Value, bool? Confirm, string? Account = null);
    internal sealed record SupportCompanionsBody(string[]? Companions, Dictionary<string, string>? Tiers, bool? Confirm);

    // 物品分页：page/pageSize（pageSize 1–200，默认 50）；兼容旧的 offset。命令偏移参数写成 "偏移/每页条数"。
    // /api/items/search 与 /filter 的扩展参数（都可省略，省略时与旧版完全一致）：
    //   tags=coat,pants,creature@e,g:pet   多分类并集（@e 只要装备，@s 只要道具）
    //   kind=e|s   sub=katana,beamsword   real=1（隐藏占位模板）   sort=id|-id|level|-level|rarity|-rarity|name
    // 转成 item-search 关键字区的 tags:/kind:/sub:/real:/sort: 选项，由命令端严格校验。
    static bool Keyword(string value) => value.Length <= 40 && value.All(c => !char.IsControl(c));

    static IResult? Invalid(string account, string name, bool? confirm) =>
        !Token.IsMatch(account ?? "") || !Token.IsMatch(name ?? "") ? Bad("账号或角色名无效") :
        confirm != true ? Bad("需要二次确认") : null;

    // 账号租约被占用（并发写同一账号）是可重试的冲突，返回 409 而不是参数错误 400。
    static IResult Bad(string message) => Results.Json(new { ok = false, error = message },
        statusCode: message.Contains("账号正在使用", StringComparison.Ordinal) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);

    static string Operator(HttpContext http) => "本机 " + http.Connection.RemoteIpAddress + ":" + http.Connection.RemotePort;

    // 执行写命令并审计：前后摘要取自只读命令（如钱包/概要），结果截断记录。
    static IResult Run(HttpContext http, IGmWebData data, string action, string account, string name, string command,
        string? snapshot, Func<string>? execute = null)
    {
        string before = snapshot is null ? "" : data.Command(snapshot);
        string result = execute is null ? data.Command(command) : execute();
        bool ok = result.StartsWith("OK ", StringComparison.Ordinal);
        string after = ok && snapshot is not null ? data.Command(snapshot) : "";
        if (ok && action.StartsWith("mail-", StringComparison.Ordinal)) data.NotifyMailArrived(account, name);
        data.Audit.Append(new(DateTimeOffset.Now, Operator(http), action, account + "/" + name, command, ok, before, after, result));
        return Reply(result);
    }

    // "OK {json}" 返回 data，"OK 文本" 返回 text，"ERR …" 返回 400。
    internal static IResult Reply(string result, bool returned = false)
    {
        if (result.StartsWith("OK ", StringComparison.Ordinal))
        {
            string body = result[3..];
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    return returned ? Results.Json(new { ok = true, data = document.RootElement.Clone(), returned = true }) : Results.Json(new { ok = true, data = document.RootElement.Clone() });
            }
            catch (JsonException) { }
            return returned ? Results.Json(new { ok = true, text = body, returned = true }) : Results.Json(new { ok = true, text = body });
        }
        return Bad(result.StartsWith("ERR ", StringComparison.Ordinal) ? result[4..] : result);
    }

    // 内嵌静态资源：只允许白名单文件名。
    static class Assets
    {
        public static string Text(string file)
        {
            using var stream = typeof(GmWebServer).Assembly.GetManifestResourceStream("DfoServer.GmWeb." + file)
                ?? throw new InvalidDataException("程序集缺少内嵌 GM 资源：" + file);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        public static byte[] Bytes(string file)
        {
            using var stream = typeof(GmWebServer).Assembly.GetManifestResourceStream("DfoServer.GmWeb." + file)
                ?? throw new InvalidDataException("程序集缺少内嵌网页资源：" + file);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }
}
