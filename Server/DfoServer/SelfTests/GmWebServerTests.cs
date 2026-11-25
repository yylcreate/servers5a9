using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DfoServer.Network.Management;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    sealed class FakeData(string audit) : IGmWebData
    {
        internal Func<Infrastructure.GmInventoryChange, Task<object>>? InventoryAction;
        public Task<object> ManageInventoryAsync(Infrastructure.GmInventoryChange change) =>
            (InventoryAction ?? throw new InvalidOperationException("适配未装配"))(change);
        internal readonly Infrastructure.MonsterAiConfiguration MonsterAi = new(Path.GetDirectoryName(audit)!);
        internal readonly Infrastructure.DungeonDropConfiguration DropControl = new(Path.GetDirectoryName(audit)!);
        internal Infrastructure.RaidStartConfiguration? RaidStart;
        public object ReadRuntimeConfiguration(string name) => name == "raid-start" ? RaidStart!.Read() : name == "monster-ai" ? MonsterAi.Read() : DropControl.Read();
        public object SaveRuntimeConfiguration(string name, long revision, JsonElement configuration) => name == "raid-start" ? RaidStart!.Save(revision, configuration) : name == "monster-ai"
            ? MonsterAi.Save(revision, configuration) : DropControl.Save(revision, configuration);
        internal Infrastructure.GmAccountManagement? AccountManagement;
        internal readonly List<(string Account, string Name, string Operation, int CharacterId, long Revision, long? PvpRevision, int Level, int? Rating, int? PowerTitle)> ProgressWrites = [];
        internal bool RejectProgress;
        internal readonly List<Infrastructure.GmAppearanceChange> AppearanceWrites = [];
        internal bool RejectAppearance;
        public object ReadCharacterAppearance(string account, string name) => new { account, name, characterId = 7, revision = 4, job = 0, ownedWeapons = new[] { 100 } };
        public object ManageCharacterAppearance(Infrastructure.GmAppearanceChange change)
        {
            if (RejectAppearance) throw new InvalidOperationException("角色版本已变化");
            AppearanceWrites.Add(change);return new { change.Name, change.CharacterId, revision = change.Revision + 1, changed = true };
        }
        internal readonly List<Infrastructure.GmSocialChange> SocialWrites = [];
        public object ReadCharacterSocial(string account, string name) => new { account, name, characterId = 7, revision = 4, guild = new { id = 12, revision = 8 } };
        public object ManageCharacterSocial(Infrastructure.GmSocialChange change)
        {
            SocialWrites.Add(change);
            return new { change.Account, change.Name, change.CharacterId, change.Revision };
        }
        public object ReadCharacterProgress(string account, string name) => new { account, name, characterId = 7, revision = 4, pvp = new { revision = 8 } };
        public object ManageCharacterProgress(string account, string name, string operation, int characterId, long revision, long? pvpRevision, int level, int? rating, int? powerTitle)
        {
            if (RejectProgress) throw new InvalidOperationException("角色版本已变化");
            ProgressWrites.Add((account, name, operation, characterId, revision, pvpRevision, level, rating, powerTitle));
            return new { account, name, characterId, revision = revision + 1 };
        }
        public object ManageAccount(string operation, string account, string? password, long revision, bool? disabled) =>
            AccountManagement!.Write(operation, account, password, revision, disabled);
        public List<string> Commands { get; } = [];
        public List<string> Gold { get; } = [];
        public List<string> Notified { get; } = [];
        public List<string> Returned { get; } = [];
        public bool InGame = true;
        public bool RejectProfession;
        public bool RejectAccountSupport;
        public string Companion = "off";
        public string[]? Companions;
        public List<string> Disconnected { get; } = [];
        public bool Disconnect(string account) { Disconnected.Add(account); return account == "acct"; }
        public GmAudit Audit { get; } = new(audit);
        public GmWebStatus Status() => new(1, DateTimeOffset.UnixEpoch, 1, 2, 3, 4, "x.pvf", "data", 1);
        public OnlineCharacterView[] Online() => [new("acct", 7, "Hero", true, "Town", "Town")];
        public GmWebAccount[] Accounts() => [new("acct", false, 3, 1)];
        public GmWebCharacter[]? Characters(string account) => account == "acct" ? [new(7, 0, "Hero", 1, 0, 50, 99, 4)] : null;
        public string Command(string line)
        {
            Commands.Add(line);
            if (line.StartsWith("account acct account-support", StringComparison.Ordinal))
                return RejectAccountSupport ? "ERR 账号支援配置已变化" : "OK {\"account\":\"acct\",\"revision\":9,\"characterIds\":[]}";
            if (line is "event initialize-default 312" or "event initialize-default 2520")
                return "OK " + JsonSerializer.Serialize(new { eventId = int.Parse(line.Split(' ')[2]), active = false, mode = "off", Revision = 3,
                    StartsAt = (long?)null, EndsAt = (long?)null, initialized = false });
            if (line == "support-companion")
                return Companions is null
                    ? "OK " + JsonSerializer.Serialize(new { supportCompanion = Companion })
                    : "OK " + JsonSerializer.Serialize(new { supportCompanions = Companions });
            if (line.StartsWith("support-companion ", StringComparison.Ordinal))
            {
                Companion = line[18..];
                return "OK " + JsonSerializer.Serialize(new { supportCompanion = Companion });
            }
            if (RejectProfession && line.Contains(" profession ")) return "ERR 改基础职业前请退出该账号，离线后再执行";
            if (line.Contains(" items ")) return "OK {\"name\":\"Hero\",\"gold\":99,\"items\":[{\"list\":0,\"slot\":1,\"id\":100,\"name\":\"剑\",\"count\":1}]}";
            if (line == "exp-table") return "OK {\"max\":3,\"levels\":[{\"level\":1,\"start\":0,\"span\":1000},{\"level\":2,\"start\":1000,\"span\":2000},{\"level\":3,\"start\":3000,\"span\":0}]}";
            if (line == "profession-options") return "OK {\"baseJobChange\":true,\"jobs\":[{\"job\":0,\"name\":\"鬼剑士\",\"branches\":[{\"branch\":0,\"name\":\"鬼剑士\",\"awakenings\":[{\"stage\":0,\"name\":\"未觉醒\",\"growType\":0}]}]}]}";
            if (line.StartsWith("item-filter")) return "OK {\"total\":0,\"offset\":0,\"items\":[]}";
            if (line.Contains(" stats ")) return "OK {\"stats\":{}}";
            if (line.Contains(" title-list ")) return "OK {\"total\":0,\"quests\":[]}";
            if (line.Contains(" npc-favor-max ")) return InGame ? "ERR 角色正在游戏中" : "OK {\"name\":\"Hero\",\"characterId\":7,\"total\":36}";
            if (InGame && line.Contains(" title-complete ")) return "ERR 角色正在游戏中，客户端背包或邮箱不会即时刷新；请先回到选角再执行";
            if (line.StartsWith("item-search")) return "OK {\"total\":1,\"offset\":0,\"items\":[{\"id\":100,\"name\":\"剑\",\"tag\":\"x\",\"minLevel\":1,\"rarity\":2,\"set\":0}]}";
            if (line.Contains(" show ")) return "OK Hero id=7 level=" + (Commands.Count(c => c.StartsWith("account acct level Hero ", StringComparison.Ordinal)) == 0 ? 50 : 60);
            if (line.Contains(" gold ") && line.Contains("999")) return "ERR 金币失败";
            if (InGame && (line.Contains(" item-delete ") || line.Contains(" item-clear ") || line.Contains(" mail-delete ") || line.EndsWith(" direct"))) return "ERR 角色正在游戏中，客户端背包或邮箱不会即时刷新；请先回到选角再执行";
            if (InGame && line.Contains(" equip-slots ") && line.Split(' ').Length == 5) return "ERR 角色正在游戏中，客户端背包或邮箱不会即时刷新；请先回到选角再执行";
            if (line.Contains(" equip-slots ")) return "OK {\"name\":\"Hero\",\"flags\":19,\"added\":19,\"changed\":true}";
            if (line.Contains(" points ")) return "OK {\"bonusSp\":5,\"bonusTp\":6,\"sp\":7,\"tp\":8}";
            return "OK {\"target\":\"mail\",\"ok\":1}";
        }
        public Task<bool> ForceReturnAsync(string account, string? name) { Returned.Add(account + "/" + name); if (account == "acct") InGame = false; return Task.FromResult(account == "acct"); }
        public void NotifyMailArrived(string account, string name) => Notified.Add(account + "/" + name);
        public string Quick = "[]";
        public string ReadQuickItems() => Quick;
        public void WriteQuickItems(string json) => Quick = json;
        public string Raid = """{"luke":[],"hyperspace":[],"prey":[]}""";
        public string ReadRaidWindows() => Raid;
        public void WriteRaidWindows(string json) => Raid = json;
        public string DeliverGoldMail(string account, string name, uint gold, string text) { Gold.Add($"{account}/{name}/{gold}/{text}"); return "OK {\"gold\":" + gold + "}"; }
    }

    public static async Task RunAsync()
    {
        int before = TestCheck.Count;
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        string directory = Path.Combine(Path.GetTempPath(), "gm-web-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string auditPath = Path.Combine(directory, "gm-audit.jsonl");
        var data = new FakeData(auditPath);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            bool rejected = false;
            try { await GmWebServer.RunAsync(port, data, cancelled.Token); }
            catch (OperationCanceledException) { rejected = true; }
            TestCheck.That(rejected, "GM网页启动前取消后释放应用，不占用后续启动端口");
        }
        using var stop = new CancellationTokenSource();
        using var capture = new Network.PacketCapture(null, retainRecent: true);
        var server = GmWebServer.RunAsync(port, data, stop.Token, capture, new ServerOptions { GmWebPort = port });
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
        HttpResponseMessage page = null!;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            try { page = await http.GetAsync("/"); break; }
            catch (HttpRequestException) { await Task.Delay(100); }
        }
        TestCheck.That(page.StatusCode == HttpStatusCode.NotFound, "GM接口不提供旧网页");
        TestCheck.That(page.Headers.CacheControl?.NoStore == true, "GM响应禁止缓存");
        TestCheck.That(page.Headers.Contains("Content-Security-Policy"), "GM接口保留内容安全策略");
        await VerifyConfigurationsAsync(http, data, directory);
        await VerifyAccountManagementAsync(http, data, directory);
        await VerifyInventoryTransportAsync(http, data);
        await VerifyInventoryActionsAsync(http, data);
        await VerifyCharacterOperationsAsync(http, data);
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/debug")
        {
            Content = JsonContent.Create(new { key = "support-companion", value = "enchantress", confirm = true })
        })
        {
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            TestCheck.That(response.IsSuccessStatusCode && data.Companion == "enchantress", "管理端单次请求提交枚举选择");
        }
        int beforeCompanionRead = data.Commands.Count;
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/support-companions")
        {
            Content = JsonContent.Create(new { companions = new[] { "wangfugui", "guangbing", "nen-emperor" },
                tiers = new Dictionary<string, string> { ["wangfugui"] = "huge", ["female-crusader"] = "entry", ["enchantress"] = "graduate" }, confirm = true })
        })
        {
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            TestCheck.That(response.IsSuccessStatusCode && data.Commands.Skip(beforeCompanionRead).SequenceEqual(new[] {
                "support-profile", "support-profile wangfugui,guangbing,nen-emperor huge entry graduate", "support-profile" }),
                "支援兵HTTP原子透传三人名单，旧三键tiers无需新增念皇字段");
        }
        beforeCompanionRead = data.Commands.Count;
        var debug = (await http.GetFromJsonAsync<JsonElement>("/api/debug")).GetProperty("data");
        TestCheck.That(debug.GetProperty("supportCompanion").GetString() == "enchantress" &&
            debug.GetProperty("summonEnchantress").GetBoolean() && !debug.GetProperty("summonWangFugui").GetBoolean() &&
            !debug.GetProperty("summonGuangbing").GetBoolean() && !debug.GetProperty("summonFemaleCrusader").GetBoolean() &&
            data.Commands.Skip(beforeCompanionRead).Count(line => line.StartsWith("support-companion", StringComparison.Ordinal)) == 1 &&
            data.Commands.Skip(beforeCompanionRead).All(line => !line.StartsWith("summon-", StringComparison.Ordinal)),
            "管理回读一次原子选择派生四个兼容字段");
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/debug")
        {
            Content = JsonContent.Create(new { key = "support-companion", value = "invalid", confirm = true })
        })
        {
            request.Headers.Add("X-GM-Request", "1");
            int beforeInvalidSelection = data.Commands.Count;
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.BadRequest && data.Commands.Count == beforeInvalidSelection &&
                data.Companion == "enchantress", "无效单选在调用GM前拒绝，不先清空当前项");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/reward-limit-reset")
        {
            Content = JsonContent.Create(new { account = "acct", confirm = false })
        })
        {
            request.Headers.Add("X-GM-Request", "1");
            int beforeReset = data.Commands.Count;
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.BadRequest && data.Commands.Count == beforeReset,
                "奖励限额刷新缺确认时在调用GM前拒绝");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/reward-limit-reset")
        {
            Content = JsonContent.Create(new { account = "bad account", confirm = true })
        })
        {
            request.Headers.Add("X-GM-Request", "1");
            int beforeReset = data.Commands.Count;
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.BadRequest && data.Commands.Count == beforeReset,
                "奖励限额刷新非法账号在调用GM前拒绝");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/reward-limit-reset")
        {
            Content = JsonContent.Create(new { account = "acct", confirm = true })
        })
        {
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            TestCheck.That(response.IsSuccessStatusCode && data.Commands.Contains("account acct reward-limit-reset"),
                "奖励限额刷新确认后透传账号命令并返回真实回执");
        }
        foreach (var row in new[] { (Account: "acct", Confirm: false, Accept: false),
            (Account: "bad account", Confirm: true, Accept: false), (Account: "acct", Confirm: true, Accept: true) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/dungeon-limit-reset")
            { Content = JsonContent.Create(new { account = row.Account, confirm = row.Confirm }) };
            request.Headers.Add("X-GM-Request", "1");
            int previous = data.Commands.Count;
            using var response = await http.SendAsync(request);
            TestCheck.That(response.IsSuccessStatusCode == row.Accept && (row.Accept
                ? data.Commands.Skip(previous).SequenceEqual(["account acct dungeon-limit-reset"])
                : data.Commands.Count == previous), "组合额度刷新验证确认和账号，只执行一次原子命令");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/debug")
        { Content = JsonContent.Create(new { key = "infinite-fatigue", value = "on", confirm = true }) })
        {
            request.Headers.Add("X-GM-Request", "1");
            int previous = data.Commands.Count;
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.BadRequest && data.Commands.Count == previous,
                "疲劳开关缺当前账号时不回退全局命令");
        }
        foreach (string path in new[] { "/index.html", "/assets/app.js", "/assets/gm.css", "/assets/missing.js", "/assets/..%2Findex.html" })
            TestCheck.That((await http.GetAsync(path)).StatusCode == HttpStatusCode.NotFound, "旧静态入口均为404：" + path);
        string[] embeddedPages = ["DfoServer.GmWeb.recharge.html", "DfoServer.GmWeb.client.includeImg.htm",
            "DfoServer.GmWeb.client.includeImg_bg.png", "DfoServer.GmWeb.client.banner_top.jpg"];
        TestCheck.That(typeof(GmWebServer).Assembly.GetManifestResourceNames().Where(name =>
            name.StartsWith("DfoServer.GmWeb.", StringComparison.Ordinal)).Order().SequenceEqual(embeddedPages.Order()),
            "程序集只包含充值页和客户端宣传页白名单，不恢复旧GM网页资产");
        var status = await http.GetFromJsonAsync<JsonElement>("/api/status");
        TestCheck.That(status.GetProperty("pid").GetInt32() == 1 && status.GetProperty("gmWebPort").GetInt32() == 4, "状态接口返回进程与端口信息");
        int beforeQueries = data.Commands.Count;
        capture.Register(21, false, new(IPAddress.Loopback, 12021));
        capture.Register(22, true, new(IPAddress.Loopback, 12022));
        capture.Write(21, false, true, Network.GameFrame.Build(0, 2, 0, [0xab, 0xcd]));
        capture.Write(21, false, false, Network.GameFrame.Build(1, 1, 0, "private-credential"u8));
        var packets = await http.GetFromJsonAsync<JsonElement>("/api/packets?connectionId=21");
        TestCheck.That(packets.GetArrayLength() == 2 && packets[0].GetProperty("bodyHex").GetString() == "ABCD" &&
            packets[1].GetProperty("redacted").GetBoolean() && packets[1].GetProperty("bodyHex").GetString() == "",
            "GM同一HTTP端口读取共享抓包缓存，过滤保留原序与认证脱敏");
        TestCheck.That((await http.GetFromJsonAsync<JsonElement>("/api/packets/sessions")).GetArrayLength() == 2 &&
            (await http.GetFromJsonAsync<JsonElement>("/api/packets/status")).GetProperty("sentPackets").GetInt64() == 1,
            "GM包查询状态和客户端摘要不覆盖原GM状态接口");
        foreach (string query in new[] { "connectionId=", "connectionId=0", "connectionId=21&connectionId=22", "other=21" })
            TestCheck.That((await http.GetAsync("/api/packets?" + query)).StatusCode == HttpStatusCode.BadRequest,
                "GM包查询沿用客户端过滤参数边界：" + query);
        TestCheck.That((await http.GetAsync("/api/packets/status?connectionId=21")).StatusCode == HttpStatusCode.BadRequest,
            "客户端条件不被状态查询静默忽略");
        foreach (string origin in new[] { "http://evil.invalid", $"http://127.0.0.1:{port + 1}" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/packets");
            request.Headers.Add("Origin", origin);
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.Forbidden, "GM包查询拒绝跨站及错误端口Origin");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/packets"))
        {
            request.Headers.Host = $"127.0.0.1:{port + 1}";
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.Forbidden, "本机Host也必须对应实际监听端口");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/packets"))
        {
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.MethodNotAllowed, "带GM请求头也不能向只读包查询写入");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/packets") { Content = new StringContent("x") })
        {
            using var response = await http.SendAsync(request);
            TestCheck.That(response.StatusCode == HttpStatusCode.BadRequest, "GM抓包查询不接受GET正文");
        }
        TestCheck.That(data.Commands.Count == beforeQueries, "抓包查询不调用GM写命令或读取玩家库");
        var accounts = await http.GetFromJsonAsync<JsonElement>("/api/accounts");
        TestCheck.That(accounts.GetArrayLength() == 1 && accounts[0].GetProperty("account").GetString() == "acct" && !accounts[0].TryGetProperty("passwordHash", out _), "账号列表只含摘要字段");
        var online = await http.GetFromJsonAsync<JsonElement>("/api/online");
        TestCheck.That(online[0].GetProperty("name").GetString() == "Hero", "在线角色接口");
        var characters = await http.GetFromJsonAsync<JsonElement>("/api/accounts/acct/characters");
        TestCheck.That(characters[0].GetProperty("level").GetInt32() == 50, "角色列表接口");
        TestCheck.That((await http.GetAsync("/api/accounts/missing/characters")).StatusCode == HttpStatusCode.NotFound, "未知账号返回 404");
        using var rebind = new HttpRequestMessage(HttpMethod.Get, "/api/accounts") { Headers = { Host = "evil.example" } };
        TestCheck.That((await http.SendAsync(rebind)).StatusCode == HttpStatusCode.Forbidden, "非本机 Host 头被拒绝（防 DNS 重绑定）");

        // 只读详情与物品库：转成已有 GM 查询命令。
        var inventory = await http.GetFromJsonAsync<JsonElement>("/api/characters/acct/Hero/inventory");
        TestCheck.That(inventory.GetProperty("ok").GetBoolean() && inventory.GetProperty("data").GetProperty("items")[0].GetProperty("id").GetInt32() == 100
            && data.Commands.Contains("account acct items Hero"), "背包只读接口走 items 命令");
        var summary = await http.GetFromJsonAsync<JsonElement>("/api/characters/acct/Hero/summary");
        TestCheck.That(summary.GetProperty("text").GetString()!.StartsWith("Hero id=7"), "文本结果以 text 返回");
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/secret")).StatusCode == HttpStatusCode.NotFound, "未知分区 404");
        TestCheck.That((await http.GetAsync("/api/characters/acct/bad%20name/inventory")).StatusCode == HttpStatusCode.BadRequest, "含空白的角色名被拒绝（防命令注入）");
        int beforeDisplay = data.Commands.Count;
        foreach (string path in new[] { "/api/items/search?q=剑", "/api/items/categories", "/api/items/filter?stat=physical_attack", "/api/items/stat-keys", "/api/index-status" })
            TestCheck.That((await http.GetAsync(path)).StatusCode == HttpStatusCode.Gone, "展示能力已迁独立GM：" + path);
        TestCheck.That(data.Commands.Count == beforeDisplay, "旧展示HTTP不调用业务执行器、不建立GM全表索引");

        // 写接口：防跨站、必须二次确认、参数校验。
        async Task<HttpResponseMessage> Post(string path, object body, bool header = true, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            if (header) request.Headers.Add("X-GM-Request", "1");
            if (origin is not null) request.Headers.Add("Origin", origin);
            return await http.SendAsync(request);
        }
        int commands = data.Commands.Count;
        var item = new { account = "acct", name = "Hero", itemId = 100, count = 2, upgrade = 3, refine = 4, confirm = true };
        TestCheck.That((await Post("/api/mail/item", item, header: false)).StatusCode == HttpStatusCode.Forbidden, "写接口缺少 X-GM-Request 被拒绝");
        TestCheck.That((await Post("/api/mail/item", item, origin: "http://evil.example")).StatusCode == HttpStatusCode.Forbidden, "写接口跨站 Origin 被拒绝");
        TestCheck.That((await Post("/api/mail/item", new { account = "acct", name = "Hero", itemId = 100, count = 2, upgrade = 3, refine = 4 })).StatusCode == HttpStatusCode.BadRequest
            && data.Commands.Count == commands, "缺少 confirm 不执行");
        TestCheck.That((await Post("/api/mail/item", new { account = "acct", name = "Hero", itemId = 0, count = 2, upgrade = 3, refine = 4, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/mail/item", new { account = "acct", name = "He ro", itemId = 1, count = 1, upgrade = 0, refine = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/mail/item", new { account = "acct", name = "Hero", itemId = 1, count = 1, upgrade = 0, refine = 0, amp = "amp:9:1", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && data.Commands.Count == commands, "非法物品参数、含空白名称、非法增幅都不执行");
        var sent = await Post("/api/mail/item", item, origin: $"http://127.0.0.1:{port}");
        TestCheck.That(sent.IsSuccessStatusCode && data.Commands.Contains("account acct grant Hero 100 2 3 4 mail"), "邮件发放物品转成 grant ... mail");
        var set = await Post("/api/mail/set", new { account = "acct", name = "Hero", setIndex = 5, upgrade = 0, refine = 0, members = new[] { 100, 101 }, confirm = true });
        TestCheck.That(set.IsSuccessStatusCode && data.Commands.Contains("account acct set-grant Hero 5 0 0 mail members:100,101"), "邮件发放套装转成 set-grant ... mail");
        var gold = await Post("/api/mail/gold", new { account = "acct", name = "Hero", gold = 5000, text = "补偿", confirm = true });
        TestCheck.That(gold.IsSuccessStatusCode && data.Gold.SequenceEqual(["acct/Hero/5000/补偿"]), "金币邮件走 DeliverGoldMail");
        TestCheck.That((await Post("/api/mail/gold", new { account = "acct", name = "Hero", gold = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/mail/gold", new { account = "acct", name = "Hero", gold = 2_000_000_001L, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "金币范围校验");
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/set/100")).StatusCode == HttpStatusCode.BadRequest &&
            (await http.GetAsync("/api/characters/acct/Hero/set/100?members=bad")).StatusCode == HttpStatusCode.BadRequest &&
            (await http.GetAsync("/api/characters/acct/Hero/set/100?members=1001,1002")).IsSuccessStatusCode &&
            data.Commands.Contains("account acct set-members Hero 100 members:1001,1002"),
            "套装成员查询缺失或非法成员清单返回400，合法清单转发set-members");
        foreach (var (route, rawJson) in new[]
        {
            ("/api/disconnect", "{\"account\":null,\"confirm\":true}"),
            ("/api/disconnect", "{\"confirm\":true}"),
            ("/api/kick", "{\"account\":null,\"name\":\"Hero\",\"confirm\":true}"),
            ("/api/currency", "{\"account\":\"acct\",\"name\":\"Hero\",\"key\":null,\"op\":\"add\",\"amount\":1,\"confirm\":true}"),
            ("/api/items/delete", "{\"account\":\"acct\",\"name\":\"Hero\",\"refs\":[null],\"confirm\":true}"),
            ("/api/weekly-entry-reset", "{\"account\":null,\"confirm\":true}"),
            ("/api/reward-limit-reset", "{\"account\":null,\"confirm\":true}"),
            ("/api/raid-windows", "[]"),
            ("/api/raid-windows", "{\"confirm\":true,\"luke\":[{\"weekday\":\"2\",\"start\":\"18:00\",\"end\":\"22:00\"}],\"hyperspace\":[],\"prey\":[]}")
        })
        {
            using var rawRequest = new HttpRequestMessage(HttpMethod.Post, route)
            {
                Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
            };
            rawRequest.Headers.Add("X-GM-Request", "1");
            using var rawResponse = await http.SendAsync(rawRequest);
            TestCheck.That(rawResponse.StatusCode == HttpStatusCode.BadRequest, $"畸形或空字段JSON返回400而非500: {route} {rawJson}");
        }
        var prevCompanion = data.Companion;
        data.Companion = "nen-emperor";
        var nenDebug = (await http.GetFromJsonAsync<JsonElement>("/api/debug")).GetProperty("data");
        TestCheck.That(nenDebug.GetProperty("supportCompanion").GetString() == "nen-emperor" &&
            nenDebug.GetProperty("supportAuxiliary").GetString() == "off" &&
            nenDebug.GetProperty("supportSynergies").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["nen-emperor"]) &&
            nenDebug.GetProperty("summonNenEmperor").GetBoolean(),
            "DebugState 正确识别单独选择的念皇并派生辅助/协同字段");
        data.Companions = ["wangfugui", "guangbing", "nen-emperor"];
        var multiDebug = (await http.GetFromJsonAsync<JsonElement>("/api/debug")).GetProperty("data");
        TestCheck.That(multiDebug.GetProperty("supportCompanion").GetString() == "wangfugui" &&
            multiDebug.GetProperty("supportAuxiliary").GetString() == "wangfugui" &&
            multiDebug.GetProperty("supportSynergies").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["guangbing", "nen-emperor"]) &&
            multiDebug.GetProperty("summonWangFugui").GetBoolean() &&
            multiDebug.GetProperty("summonGuangbing").GetBoolean() &&
            multiDebug.GetProperty("summonNenEmperor").GetBoolean(),
            "DebugState 正确从三人名单派生主辅助与双协同及 summonNenEmperor");
        data.Companions = null;
        data.Companion = prevCompanion;
        TestCheck.That((await Post("/api/kick", new { account = "acct", name = "Hero", confirm = true })).IsSuccessStatusCode
            && (await Post("/api/kick", new { account = "ghost", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/kick", new { account = "acct", name = "Hero" })).StatusCode == HttpStatusCode.BadRequest, "强制小退：在线成功、离线报错、缺确认拒绝");
        TestCheck.That((await Post("/api/level", new { account = "acct", name = "Hero", level = 96, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "等级范围校验");
        TestCheck.That((await Post("/api/level", new { account = "acct", name = "Hero", level = 60, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct level Hero 60"), "等级调整走开发 GM 的 level 命令");
        var failed = await Post("/api/gold", new { account = "acct", name = "Hero", gold = 999, confirm = true });
        TestCheck.That(failed.StatusCode == HttpStatusCode.BadRequest && (await failed.Content.ReadAsStringAsync()).Contains("金币失败"), "命令失败原样返回错误");
        TestCheck.That((await Post("/api/job", new { account = "acct", name = "Hero", branch = 1, awakening = 0, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct grow Hero 1 0"), "转职走 grow 命令");
        var professions = await http.GetFromJsonAsync<JsonElement>("/api/professions");
        TestCheck.That(professions.GetProperty("data").GetProperty("baseJobChange").GetBoolean() &&
            professions.GetProperty("data").GetProperty("jobs")[0].GetProperty("branches")[0].GetProperty("awakenings")[0].GetProperty("growType").GetInt32() == 0,
            "完整职业目录通过资源命令查询并保留真实觉醒编码");
        TestCheck.That((await Post("/api/job", new { account = "acct", name = "Hero", job = 2, branch = 1, awakening = 2, confirm = true })).IsSuccessStatusCode &&
            data.Commands.Contains("account acct profession Hero 2 1 2"), "显式基础职业使用独立原子切换命令");
        int professionCommands = data.Commands.Count;
        TestCheck.That((await Post("/api/job", new { account = "acct", name = "Hero", job = 16, branch = 0, awakening = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/job", new { account = "acct", name = "Hero", job = -1, branch = 0, awakening = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/job", new { account = "acct", name = "Hero", job = 2, branch = 0, awakening = 0 })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/job", new { account = "acct", name = "Hero", job = 2, branch = 0, awakening = 0, confirm = true }, header: false)).StatusCode == HttpStatusCode.Forbidden &&
            data.Commands.Count == professionCommands, "基础职业越界、缺确认及缺请求头不执行任何命令");
        data.RejectProfession = true;
        var rejectedProfession = await Post("/api/job", new { account = "acct", name = "Hero", job = 2, branch = 0, awakening = 0, confirm = true });
        TestCheck.That(rejectedProfession.StatusCode == HttpStatusCode.BadRequest &&
            (await rejectedProfession.Content.ReadAsStringAsync()).Contains("退出该账号"), "基础职业真实命令拒绝原因传回HTTP，不伪报成功");
        data.RejectProfession = false;
        TestCheck.That((await Post("/api/black-diamond", new { account = "acct", name = "Hero", days = 30, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct black-diamond Hero 30"), "黑钻开通走 black-diamond 命令");
        TestCheck.That((await Post("/api/black-diamond", new { account = "acct", name = "Hero", days = 0, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct black-diamond Hero 0")
            && (await Post("/api/black-diamond", new { account = "acct", name = "Hero", days = -1, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/black-diamond", new { account = "acct", name = "Hero", days = 3651, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/black-diamond", new { account = "acct", name = "Hero", days = 30 })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/black-diamond", new { account = "acct", name = "Hero", days = 30, confirm = true }, header: false)).StatusCode == HttpStatusCode.Forbidden, "黑钻天数范围、确认与请求头校验");
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/expert-job")).IsSuccessStatusCode
            && data.Commands.Contains("account acct expert-job Hero"), "副职业只读接口");
        TestCheck.That((await Post("/api/expert-job", new { account = "acct", name = "Hero", type = 1, level = 5, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct expert-job Hero 1 5"), "副职业写入走 expert-job 命令");
        TestCheck.That((await Post("/api/expert-job", new { account = "acct", name = "Hero", type = 0, level = 1, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/expert-job", new { account = "acct", name = "Hero", type = 5, level = 1, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/expert-job", new { account = "acct", name = "Hero", type = 1, level = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/expert-job", new { account = "acct", name = "Hero", type = 1, level = 12, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/expert-job", new { account = "acct", name = "Hero", type = 1, level = 5 })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/expert-job", new { account = "acct", name = "Hero", type = 1, level = 5, confirm = true }, header: false)).StatusCode == HttpStatusCode.Forbidden,
            "副职业类型/等级范围、确认与请求头校验");
        TestCheck.That((await Post("/api/currency", new { account = "acct", name = "Hero", key = "cera", op = "add", amount = 10, confirm = true })).IsSuccessStatusCode
            && (await Post("/api/currency", new { account = "acct", name = "Hero", key = "cera", op = "mul", amount = 10, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "货币操作校验");
        TestCheck.That((await http.PostAsync("/api/accounts", null)).StatusCode == HttpStatusCode.Forbidden, "未知写路径同样需要自定义头");

        // 审计：所有写操作都有记录，等级调整带前后摘要，失败也记录。
        var audit = await http.GetFromJsonAsync<JsonElement>("/api/audit?limit=50");
        var rows = audit.EnumerateArray().ToArray();
        TestCheck.That(rows.Any(r => r.GetProperty("action").GetString() == "mail-item" && r.GetProperty("ok").GetBoolean()
            && r.GetProperty("target").GetString() == "acct/Hero" && r.GetProperty("operator").GetString()!.StartsWith("本机 ")), "邮件发放写入审计（含操作者本机）");
        var level = rows.First(r => r.GetProperty("action").GetString() == "level");
        TestCheck.That(level.GetProperty("before").GetString()!.Contains("level=50") && level.GetProperty("after").GetString()!.Contains("level=60"), "等级调整审计含前后值摘要");
        TestCheck.That(rows.Any(r => r.GetProperty("action").GetString() == "gold" && !r.GetProperty("ok").GetBoolean()) &&
            rows.Any(r => r.GetProperty("action").GetString() == "force-return" && !r.GetProperty("ok").GetBoolean()) &&
            rows.Any(r => r.GetProperty("action").GetString() == "mail-gold"), "失败与金币邮件也写审计");
        TestCheck.That(!rows.Any(r => r.GetProperty("action").GetString() == "mail-item" && r.GetProperty("command").GetString()!.Contains("he ro")), "被拒绝的请求不写审计");
        File.AppendAllText(auditPath, "not json\n");
        TestCheck.That(data.Audit.Recent(500).Length == rows.Length, "审计读取跳过损坏行");

        // 额外 SP/TP、任务、账号钱包：转成命令，范围校验，缺确认不执行。
        TestCheck.That((await http.GetFromJsonAsync<JsonElement>("/api/characters/acct/Hero/points")).GetProperty("data").GetProperty("bonusSp").GetInt32() == 5
            && data.Commands.Contains("account acct points Hero"), "额外 SP/TP 只读接口");
        TestCheck.That((await Post("/api/sp", new { account = "acct", name = "Hero", value = 50001, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/tp", new { account = "acct", name = "Hero", value = 20, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct tp Hero 20"), "额外 TP 写入走 tp 命令并校验范围");
        foreach (var (path, expected) in new[] { ("add", "quest-add Hero 10100"), ("remove", "quest-del Hero 10100"), ("chain", "quest-chain Hero 10100") })
            TestCheck.That((await Post("/api/quests/" + path, new { account = "acct", name = "Hero", quest = 10100, confirm = true })).IsSuccessStatusCode
                && data.Commands.Contains("account acct " + expected), "任务 " + path);
        TestCheck.That((await Post("/api/quests/batch", new { account = "acct", name = "Hero", quests = new[] { 1, 2, 3 }, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct quest-batch Hero 1,2,3")
            && (await Post("/api/quests/batch", new { account = "acct", name = "Hero", quests = new[] { 0 }, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/quests/batch", new { account = "acct", name = "Hero", quests = Enumerable.Range(1, 3001).ToArray(), confirm = true })).StatusCode == HttpStatusCode.BadRequest, "批量任务与上限");
        TestCheck.That((await Post("/api/quests/clear", new { account = "acct", name = "Hero", confirm = true })).IsSuccessStatusCode
            && (await Post("/api/quests/clear", new { account = "acct", name = "Hero" })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/quests/add", new { account = "acct", name = "Hero", quest = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "清空任务需确认，非法编号拒绝");
        TestCheck.That((await Post("/api/account-currency", new { account = "acct", key = "cera", op = "add", amount = 5, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "非账号级货币（假数据钱包无 currencies）拒绝");

        // 删除/清空/直接入包：游戏中的角色默认拒绝；returnFirst 才先强制小退再重试，并审计两步。
        data.InGame = true; data.Returned.Clear();
        var refused = await Post("/api/items/delete", new { account = "acct", name = "Hero", refs = new[] { "0:3:99" }, confirm = true });
        TestCheck.That(refused.StatusCode == HttpStatusCode.BadRequest && (await refused.Content.ReadAsStringAsync()).Contains("游戏中") && data.Returned.Count == 0, "游戏中的角色默认拒绝删除物品且不小退");
        int returnedBefore = data.Returned.Count;
        TestCheck.That((await Post("/api/items/delete", new { account = "acct", name = "Hero", refs = new[] { "0:3:99" }, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && data.Returned.Count == returnedBefore, "未选 returnFirst 不会小退");
        var done = await Post("/api/items/delete", new { account = "acct", name = "Hero", refs = new[] { "0:3:99" }, returnFirst = true, confirm = true });
        TestCheck.That(done.IsSuccessStatusCode && data.Returned.Count == returnedBefore + 1 && data.Commands.Contains("account acct item-delete Hero 0:3:99"), "returnFirst 先小退再删除");
        TestCheck.That((await Post("/api/items/delete", new { account = "acct", name = "Hero", refs = new[] { "0:3:99;x" }, returnFirst = true, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/items/clear", new { account = "acct", name = "Hero", container = 300, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "物品引用与容器校验");
        TestCheck.That((await Post("/api/items/clear", new { account = "acct", name = "Hero", container = 0, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct item-clear Hero 0")
            && (await Post("/api/mails/delete", new { account = "acct", name = "Hero", all = true, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct mail-delete Hero all")
            && (await Post("/api/mails/delete", new { account = "acct", name = "Hero", ids = new uint[] { 4, 5 }, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct mail-delete Hero 4,5"), "清空容器与删邮件（角色已回到选角）");
        data.InGame = true;
        TestCheck.That((await Post("/api/direct/item", new { account = "acct", name = "Hero", itemId = 7, count = 1, upgrade = 0, refine = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/direct/item", new { account = "acct", name = "Hero", itemId = 7, count = 1, upgrade = 0, refine = 0, returnFirst = true, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct grant Hero 7 1 0 0 direct"), "直接入包对在线角色同样要求先小退");
        data.InGame = true;
        TestCheck.That((await Post("/api/direct/set", new { account = "acct", name = "Hero", setIndex = 2, upgrade = 0, refine = 0, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "直接发套装同样要求先小退");

        int beforeFavor = data.Commands.Count;
        TestCheck.That((await Post("/api/npc-favor/max", new { account = "acct", name = "Hero" })).StatusCode == HttpStatusCode.BadRequest &&
            data.Commands.Count == beforeFavor, "好感度拉满缺确认不执行GM命令");
        data.InGame = true;
        TestCheck.That((await Post("/api/npc-favor/max", new { account = "acct", name = "Hero", confirm = true })).StatusCode == HttpStatusCode.BadRequest,
            "好感度拉满沿服务端拒绝在线角色");
        data.InGame = false;
        var favorMax = await Post("/api/npc-favor/max", new { account = "acct", name = "Hero", confirm = true });
        TestCheck.That(favorMax.IsSuccessStatusCode && data.Commands.Last() == "account acct npc-favor-max Hero" &&
            (await favorMax.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("total").GetInt32() == 36,
            "HTTP好感度拉满传递明确账号角色并返回真实凭据");
        var favorAudit = await http.GetFromJsonAsync<JsonElement>("/api/audit?action=npc-favor-max&limit=50");
        TestCheck.That(favorAudit.EnumerateArray().Any(row => row.GetProperty("ok").GetBoolean()) &&
            favorAudit.EnumerateArray().Any(row => !row.GetProperty("ok").GetBoolean()), "好感度写入成功与拒绝均保留GM审计");

        // 扩展装备栏：只读走命令；写入只接受1/2/16组合，在线角色须 returnFirst 先小退，两步都审计。
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/equip-slots")).IsSuccessStatusCode && data.Commands.Contains("account acct equip-slots Hero"), "扩展装备栏只读接口");
        data.InGame = true; data.Returned.Clear();
        foreach (int flags in new[] { 0, 8, 32, 4, 27, 256, -1 })
            TestCheck.That((await Post("/api/equip-slots", new { account = "acct", name = "Hero", flags, confirm = true })).StatusCode == HttpStatusCode.BadRequest, "扩展装备栏拒绝非1/2/16组合: " + flags);
        TestCheck.That((await Post("/api/equip-slots", new { account = "acct", name = "Hero", flags = 19 })).StatusCode == HttpStatusCode.BadRequest, "扩展装备栏写入需要二次确认");
        var slotRefused = await Post("/api/equip-slots", new { account = "acct", name = "Hero", flags = 19, confirm = true });
        TestCheck.That(slotRefused.StatusCode == HttpStatusCode.BadRequest && (await slotRefused.Content.ReadAsStringAsync()).Contains("游戏中") && data.Returned.Count == 0, "游戏中的角色默认拒绝开栏且不小退");
        var slotDone = await Post("/api/equip-slots", new { account = "acct", name = "Hero", flags = 19, returnFirst = true, confirm = true });
        TestCheck.That(slotDone.IsSuccessStatusCode && data.Returned.Count == 1 && data.Commands.Contains("account acct equip-slots Hero 19") &&
            (await slotDone.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("returned").GetBoolean(), "returnFirst 先小退再开栏，并标记 returned");
        var slotAudit = await http.GetFromJsonAsync<JsonElement>("/api/audit?action=equip-slots&limit=50");
        TestCheck.That(slotAudit.EnumerateArray().Any(r => r.GetProperty("ok").GetBoolean()) && slotAudit.EnumerateArray().Any(r => !r.GetProperty("ok").GetBoolean()), "开栏成功与被拒都写审计");

        // 称号簿/属性/金库/高级筛选：只读走命令、写入严格校验；称号完成对在线角色同样要求先小退。
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/titles?q=general")).IsSuccessStatusCode && data.Commands.Contains("account acct title-list Hero general")
            && (await http.GetAsync("/api/characters/acct/Hero/stats")).IsSuccessStatusCode && data.Commands.Contains("account acct stats Hero"), "称号簿与属性只读接口");
        data.InGame = true;
        TestCheck.That((await Post("/api/titles/complete", new { account = "acct", name = "Hero", spec = "book", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/titles/complete", new { account = "acct", name = "Hero", spec = "book:general", returnFirst = true, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct title-complete Hero book:general"), "称号完成对在线角色要求先小退");
        TestCheck.That((await Post("/api/titles/complete", new { account = "acct", name = "Hero", spec = "book:nope", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/titles/complete", new { account = "acct", name = "Hero", spec = "1,2;3", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/titles/complete", new { account = "acct", name = "Hero", spec = "all" })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/titles/complete", new { account = "acct", name = "Hero", spec = "100,200", confirm = true })).IsSuccessStatusCode, "成就范围校验与确认");
        TestCheck.That((await Post("/api/vault-gold", new { account = "acct", name = "Hero", op = "set", amount = 1000, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct currency Hero vault-gold set 1000")
            && (await Post("/api/vault-gold", new { account = "acct", name = "Hero", op = "mul", amount = 1, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/vault-gold", new { account = "acct", name = "Hero", op = "set", amount = 2147483648L, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/vault-gold", new { account = "acct", name = "Hero", op = "set", amount = 1 })).StatusCode == HttpStatusCode.BadRequest, "金库金币写入与校验");
        // 邮件发放成功后提醒在线角色；失败不提醒。
        TestCheck.That(data.Notified.Count >= 3 && data.Notified.All(n => n == "acct/Hero"), "邮件发放成功后触发新邮件提醒");
        int notified = data.Notified.Count;
        await Post("/api/mail/gold", new { account = "acct", name = "Hero", gold = 0, confirm = true });
        TestCheck.That(data.Notified.Count == notified, "校验失败的邮件不提醒");
        var trail = (await http.GetFromJsonAsync<JsonElement>("/api/audit?limit=200")).EnumerateArray().Select(r => r.GetProperty("action").GetString()).ToArray();
        TestCheck.That(trail.Contains("item-delete") && trail.Contains("mail-delete") && trail.Contains("extra-tp") && trail.Contains("quest-batch") && trail.Contains("direct-item") && trail.Contains("black-diamond") && trail.Contains("expert-job"), "新增写操作都写审计");

        TestCheck.That((await Post("/api/characters/rename", new { account = "acct", name = "Hero", newName = "Hero2", confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct rename Hero Hero2")
            && (await Post("/api/characters/rename", new { account = "acct", name = "Hero", newName = "a b", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/characters/rename", new { account = "acct", name = "Hero", newName = "Hero2" })).StatusCode == HttpStatusCode.BadRequest, "改名接口校验与命令");
        TestCheck.That((await Post("/api/characters/delete", new { account = "acct", name = "Hero", confirmName = "Nope", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/characters/delete", new { account = "acct", name = "Hero", confirmName = "Hero", confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct char-delete Hero Hero"), "删除角色须确认名一致");
        using (var response = await Post("/api/events/default", new { id = 312, confirm = true }))
        {
            string body = await response.Content.ReadAsStringAsync();
            TestCheck.That(response.IsSuccessStatusCode && body.Contains("\"initialized\":false", StringComparison.Ordinal)
                && body.Contains("\"active\":false", StringComparison.Ordinal) && data.Commands.Contains("event initialize-default 312"),
                "专用默认入口返回已有关闭真实状态及未初始化标记");
        }
        using (var response = await Post("/api/events/default", new { id = 2520, confirm = true, expectedPid = 1 }))
            TestCheck.That(response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync()).Contains("\"eventId\":2520", StringComparison.Ordinal),
                "同一默认入口按白名单ID初始化探险记并回读真实关闭，不替换为312");
        int beforeDefaultReject = data.Commands.Count;
        TestCheck.That((await Post("/api/events/default", new { id = 312, confirm = false })).StatusCode == HttpStatusCode.BadRequest
            && data.Commands.Count == beforeDefaultReject, "未确认默认请求不执行任何活动命令");
        TestCheck.That((await http.GetAsync("/api/events")).IsSuccessStatusCode
            && (await Post("/api/events", new { id = 64, op = "on", confirm = true })).IsSuccessStatusCode && data.Commands.Contains("event on 64")
            && (await Post("/api/events", new { id = 64, op = "schedule", start = "2026-10-20T00:00:00+08:00", end = "2026-10-27T00:00:00+08:00", confirm = true })).IsSuccessStatusCode
            && (await Post("/api/events", new { id = 64, op = "schedule", start = "x y", end = "z", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/events", new { id = 1, op = "on", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/events", new { id = 64, op = "on" })).StatusCode == HttpStatusCode.BadRequest, "活动开关读写与校验");
        int eventReads = data.Commands.Count;
        TestCheck.That((await Post("/api/events/default", new { id = 64, confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/events/default", new { id = 2520, confirm = true, expectedPid = 999 })).StatusCode == HttpStatusCode.BadRequest &&
            data.Commands.Count == eventReads, "默认白名单及目标PID不匹配均在命令前拒绝");
        TestCheck.That((await http.GetAsync("/api/events")).IsSuccessStatusCode &&
            data.Commands.Skip(eventReads).SequenceEqual(["event status 64"]), "不带编号的活动查询保留黄金牌64合同");
        eventReads = data.Commands.Count;
        TestCheck.That((await http.GetAsync("/api/events?id=2532")).IsSuccessStatusCode &&
            data.Commands.Skip(eventReads).SequenceEqual(["event status 2532"]), "管理网页按编号读取诺兰常驻状态，不误读64");
        foreach (string op in new[] { "on", "off", "auto" })
        {
            int eventWrites = data.Commands.Count;
            TestCheck.That((await Post("/api/events", new { id = 2532, op, confirm = true })).IsSuccessStatusCode &&
                data.Commands.Skip(eventWrites).SequenceEqual(["event status 2532", $"event {op} 2532", "event status 2532"]),
                "诺兰网页开关复用GM命令，审计前后快照也只读取2532：" + op);
        }
        int rejectedEvents = data.Commands.Count;
        foreach (var body in new object[]
        {
            new { id = 2532, op = "on" }, new { id = 2532, op = "toggle", confirm = true },
            new { id = 2532, op = "schedule", start = "2026-10-20T00:00:00+08:00", end = "2026-10-27T00:00:00+08:00", confirm = true }
        })
            TestCheck.That((await Post("/api/events", body)).StatusCode == HttpStatusCode.BadRequest &&
                data.Commands.Count == rejectedEvents, "诺兰网页缺确认、未知操作或时间表均拒绝且不调用命令");
        foreach (string id in new[] { "1", "74", "-1", "65536", "x" })
            TestCheck.That((await http.GetAsync("/api/events?id=" + id)).StatusCode == HttpStatusCode.BadRequest &&
                data.Commands.Count == rejectedEvents, "活动查询拒绝未登记或无效编号：" + id);
        var eventAudit = (await http.GetFromJsonAsync<JsonElement>("/api/audit?limit=200")).EnumerateArray()
            .Where(row => row.GetProperty("target").GetString() == "-/阿拉德谋略战").ToArray();
        TestCheck.That(eventAudit.Length == 3 && eventAudit.All(row => row.GetProperty("ok").GetBoolean()) &&
            eventAudit.Select(row => row.GetProperty("action").GetString()).ToHashSet().SetEquals(["event-on", "event-off", "event-auto"]),
            "诺兰网页三种持久开关写入原审计，不覆盖黄金牌记录");
        TestCheck.That((await Post("/api/quick-items", new { items = new[] { new { id = 7, label = "测试", count = 2, upgrade = 3, refine = 0 } }, confirm = true })).IsSuccessStatusCode
            && (await http.GetFromJsonAsync<JsonElement>("/api/quick-items")).GetProperty("data")[0].GetProperty("Id").GetInt32() == 7
            && (await Post("/api/quick-items", new { items = new[] { new { id = 0, label = "x", count = 1, upgrade = 0, refine = 0 } }, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/quick-items", new { items = new[] { new { id = 1, label = "x", count = 1, upgrade = 0, refine = 0 } } })).StatusCode == HttpStatusCode.BadRequest, "快捷物品读写与校验");
        int displayCommands = data.Commands.Count;
        foreach (string endpoint in new[] { "/api/items/7/icon", "/api/items/8/icon", "/api/items/7/preview", "/api/items/8/preview" })
        {
            using var retired = await http.GetAsync(endpoint);
            var reason = await retired.Content.ReadFromJsonAsync<JsonElement>();
            TestCheck.That(retired.StatusCode == HttpStatusCode.Gone && reason.GetProperty("code").GetString() == "local_gm_resource",
                "展示资源明确迁至独立GM：" + endpoint);
        }
        TestCheck.That(data.Commands.Count == displayCommands, "展示资源不调用服务端解析或执行命令");

        // 第三轮接口：技能列表、经验表、按经验设等级、在线称号、断线、审计筛选与导出。
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/skill-list")).IsSuccessStatusCode && data.Commands.Contains("account acct skill-list Hero")
            && (await http.GetAsync("/api/characters/acct/bad%20name/skill-list")).StatusCode == HttpStatusCode.BadRequest, "skill-list 只读接口转发并校验角色名");
        var expTable = await http.GetFromJsonAsync<JsonElement>("/api/exp-table");
        TestCheck.That(expTable.GetProperty("data").GetProperty("levels").GetArrayLength() == 3 && data.Commands.Contains("exp-table"), "exp-table 接口转发");
        int beforeExp = data.Commands.Count;
        TestCheck.That((await Post("/api/exp", new { account = "acct", name = "Hero", exp = 1500L, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct level Hero 2")
            && (await Post("/api/exp", new { account = "acct", name = "Hero", exp = 3000L, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct level Hero 3")
            && (await Post("/api/exp", new { account = "acct", name = "Hero", exp = 999L, confirm = true })).IsSuccessStatusCode
            && data.Commands.Contains("account acct level Hero 1"), "/api/exp 按经验表换算等级（边界）");
        int afterExp = data.Commands.Count;
        TestCheck.That((await Post("/api/exp", new { account = "acct", name = "Hero", exp = -1L, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/exp", new { account = "acct", name = "Hero", exp = 6_000_000_001L, confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/exp", new { account = "acct", name = "Hero", exp = 10L })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/exp", new { account = "acct", name = "Hero", exp = 10L, confirm = true }, header: false)).StatusCode == HttpStatusCode.Forbidden
            && data.Commands.Count == afterExp, "/api/exp 拒绝越界、缺确认、缺请求头");
        data.InGame = false;
        TestCheck.That((await Post("/api/titles/complete", new { account = "acct", name = "Hero", spec = "book:general", confirm = true })).IsSuccessStatusCode
            && data.Returned.Count(r => r == "acct/Hero") == data.Returned.Count, "称号完成（角色不在游戏中）无需强制小退");
        TestCheck.That((await Post("/api/disconnect", new { account = "acct", confirm = true })).IsSuccessStatusCode && data.Disconnected.SequenceEqual(["acct"])
            && (await Post("/api/disconnect", new { account = "ghost", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/disconnect", new { account = "acct" })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/disconnect", new { account = "a b", confirm = true })).StatusCode == HttpStatusCode.BadRequest
            && (await Post("/api/disconnect", new { account = "acct", confirm = true }, header: false)).StatusCode == HttpStatusCode.Forbidden
            && (await Post("/api/disconnect", new { account = "acct", confirm = true }, origin: "http://evil.example")).StatusCode == HttpStatusCode.Forbidden
            && data.Disconnected.Count == 2, "断线接口：成功、未知账号、缺确认、非法账号、缺头与跨站");
        data.Audit.Append(new(DateTimeOffset.Now, "gm", "probe", "acct/Hero", "=cmd|' /c calc'!A1", true, "", "", "line1\nline2, \"q\""));
        TestCheck.That((await http.GetFromJsonAsync<JsonElement>("/api/audit?account=acct&action=disconnect&ok=0")).GetArrayLength() == 0
            && (await http.GetFromJsonAsync<JsonElement>("/api/audit?account=acct&action=disconnect&ok=1")).GetArrayLength() == 1, "审计组合筛选（账号+动作+结果）");
        var byAction = await http.GetFromJsonAsync<JsonElement>("/api/audit?action=disconnect");
        TestCheck.That(byAction.GetArrayLength() == 2 && byAction.EnumerateArray().All(r => r.GetProperty("action").GetString() == "disconnect"), "审计按动作筛选");
        var byAccount = await http.GetFromJsonAsync<JsonElement>("/api/audit?account=ghost&action=disconnect&limit=50");
        TestCheck.That(byAccount.GetArrayLength() == 1 && byAccount[0].GetProperty("ok").GetBoolean() == false, "审计按账号筛选，失败操作也有记录");
        var failedOnly = await http.GetFromJsonAsync<JsonElement>("/api/audit?ok=0&limit=500");
        TestCheck.That(failedOnly.GetArrayLength() >= 1 && failedOnly.EnumerateArray().All(r => !r.GetProperty("ok").GetBoolean()), "审计按结果筛选");
        TestCheck.That((await http.GetFromJsonAsync<JsonElement>("/api/audit?from=2099-01-01")).GetArrayLength() == 0
            && (await http.GetFromJsonAsync<JsonElement>("/api/audit?from=2000-01-01&to=2099-01-01")).GetArrayLength() > 0
            && (await http.GetFromJsonAsync<JsonElement>($"/api/audit?action=probe&from={DateTime.Now:yyyy-MM-dd}&to={DateTime.Now:yyyy-MM-dd}")).GetArrayLength() == 1, "审计时间范围（仅日期的 to 含当天）");
        TestCheck.That((await http.GetAsync("/api/audit?from=notadate")).StatusCode == HttpStatusCode.BadRequest
            && (await http.GetAsync("/api/audit?to=x")).StatusCode == HttpStatusCode.BadRequest
            && (await http.GetAsync("/api/audit?account=a%20b")).StatusCode == HttpStatusCode.BadRequest
            && (await http.GetAsync("/api/audit?action=a%0Ab")).StatusCode == HttpStatusCode.BadRequest, "审计非法筛选参数被拒绝");
        var csv = await http.GetAsync("/api/audit?action=probe&format=csv");
        string csvText = await csv.Content.ReadAsStringAsync();
        TestCheck.That(csv.IsSuccessStatusCode && csv.Content.Headers.ContentType?.MediaType == "text/csv" && csv.Content.Headers.ContentDisposition?.FileName == "gm-audit.csv"
            && csvText.Contains("\"'=cmd|") && !csvText.Contains(",\"=cmd") && csvText.Contains("\"line1\nline2, \"\"q\"\"\""), "审计 CSV 导出：防公式注入并正确转义");
        TestCheck.That(!GmAudit.ToCsv([new(DateTimeOffset.Now, "gm", "x", " =1", "@a", true, "", "", "")]).Contains("\" =1"), "CSV 前导空白后的公式也被中和");
        // 外部工具或手改可能留下字段全为 null 的占位行；反序列化会把 null 塞进非空字段，
        // 这类行必须在过滤前按损坏行跳过，不能让账号筛选与列表在空引用上失败。
        File.AppendAllText(auditPath,
            "{\"time\":\"0001-01-01T00:00:00+00:00\",\"operator\":null,\"action\":null,\"target\":null,\"command\":null,\"ok\":false,\"before\":null,\"after\":null,\"result\":null}\n");
        string directError = "";
        try { data.Audit.Query(200, "acct", null, null, null, null); }
        catch (Exception ex) { directError = ex.GetType().Name + ": " + ex.Message; }
        var placeholderAccount = await http.GetAsync("/api/audit?account=acct&limit=200");
        var placeholderAll = await http.GetAsync("/api/audit?limit=200");
        string accountBody = await placeholderAccount.Content.ReadAsStringAsync();
        string allBody = await placeholderAll.Content.ReadAsStringAsync();
        TestCheck.That(placeholderAccount.StatusCode == HttpStatusCode.OK && placeholderAll.StatusCode == HttpStatusCode.OK && directError.Length == 0,
            $"缺字段的审计占位行按损坏行跳过，账号筛选与列表都不失败（account={(int)placeholderAccount.StatusCode}:{accountBody[..Math.Min(200, accountBody.Length)]} all={(int)placeholderAll.StatusCode}:{allBody[..Math.Min(200, allBody.Length)]} direct={directError}）");
        TestCheck.That((await http.GetFromJsonAsync<JsonElement>("/api/audit?account=acct&limit=200")).EnumerateArray()
            .All(row => row.GetProperty("action").GetString() is not null), "占位行不出现在账号筛选结果里");

        var closed = await http.GetFromJsonAsync<JsonElement>("/api/raid-windows");
        TestCheck.That(closed.GetProperty("luke").GetArrayLength() == 0 && closed.GetProperty("hyperspace").GetArrayLength() == 0 && closed.GetProperty("prey").GetArrayLength() == 0,
            "团本每周时段默认三张都是空表");
        TestCheck.That((await Post("/api/raid-windows", new { luke = new[] { new { weekday = 2, start = "18:00", end = "22:00" } } })).StatusCode == HttpStatusCode.BadRequest,
            "团本时段缺少确认被拒绝");
        var saved = await Post("/api/raid-windows", new { confirm = true, luke = new[] { new { weekday = 2, start = "18:00", end = "22:00" } }, hyperspace = Array.Empty<object>(), prey = Array.Empty<object>() });
        string savedText = await saved.Content.ReadAsStringAsync();
        TestCheck.That(saved.IsSuccessStatusCode && savedText.Contains("\"weekday\":2") && data.Raid.Contains("18:00"),
            "GM 整表替换只写入已确认的每周时段");

        int audited = data.Audit.Query(5000, null, null, null, null, null).Length;
        int beforePortraits = data.Commands.Count;
        foreach (string endpoint in new[] { "/api/characters/acct/Hero/portrait?tryOn=15,17", "/api/characters/acct/Hero/portrait/layers", "/api/characters/acct/Ghost/portrait", "/api/characters/acct/Hero/portrait?tryOn=-1" })
            TestCheck.That((await http.GetAsync(endpoint)).StatusCode == HttpStatusCode.Gone, "旧人物合成入口明确迁出：" + endpoint);
        TestCheck.That(data.Commands.Count == beforePortraits && data.Audit.Query(5000, null, null, null, null, null).Length == audited,
            "已迁出的合成不读角色、不启动图片工作、不写审计");
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/appearance")).IsSuccessStatusCode &&
            data.Commands.Contains("account acct appearance Hero"), "独立GM仍可经owner安全接口读取真实穿戴");

        var slowReaders = new List<TcpClient>();
        try
        {
            for (int index = 0; index < 400; index++)
                capture.Write(21, false, true, Network.GameFrame.Build(0, 2, 0, new byte[4096]));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (int index = 0; index < 8; index++)
            {
                var client = new TcpClient { ReceiveBufferSize = 512 };
                slowReaders.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                    $"GET /api/packets HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"), deadline.Token);
                using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, false, 1024, leaveOpen: true);
                TestCheck.That((await reader.ReadLineAsync(deadline.Token))?.Contains("200") == true,
                    "慢读者已开始获取有界抓包响应");
            }
            TestCheck.That((await http.GetAsync("/api/packets")).StatusCode == HttpStatusCode.ServiceUnavailable,
                "八个慢读者占满后不排无界查询队列，明确返回503");
            TestCheck.That((await http.GetAsync("/api/status")).IsSuccessStatusCode,
                "抓包响应慢读不占用其他GM查询入口");
            stop.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(3));
            TestCheck.That(server.IsCompletedSuccessfully, "服务取消立即结束抓包写入并排空请求，不等待十秒超时");
        }
        finally
        {
            stop.Cancel();
            foreach (var client in slowReaders) client.Dispose();
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        TestFiles.DeleteDirectory(directory, true);
        Console.WriteLine($"PASS {TestCheck.Count - before} GM 网页站点接口、写操作校验与审计断言");
    }
}
