using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Items;
using DfoServer.Game.Session;
using DfoServer.Network.Management;
using DfoServer.Persistence;

namespace DfoServer.Infrastructure;

// GM 站点的数据实现：在线信息取自协议层共用的 OnlineSessionDirectory，账号与角色经 game.db 只读查询；
// 写命令经服务进程内的开发 GM 执行器（command），小退走在线目录，金币邮件走 MailboxService.Deliver。
internal sealed class GmWebData(ServerOptions options, DateTimeOffset startedAt, OnlineSessionDirectory online, GmAccountDirectory accounts,
    Func<string, string> command, MailboxService mailbox, GoldLimitCatalog goldLimits, GmAudit audit,
    RaidEntryStore? sharedRaidWindows = null, GameWorld.Events.EventResourceCatalog? eventResources = null,
    Func<CashShopPromotionCatalog>? promotions = null, CashShopPromotionConfiguration? promotionConfiguration = null,
    MonsterAiConfiguration? monsterAi = null, DungeonDropConfiguration? dropControl = null,
    GmAccountManagement? accountManagement = null, GmProgressManagement? progressManagement = null, GmSocialManagement? socialManagement = null,
    RaidStartConfiguration? raidStartConfiguration = null, GmAppearanceManagement? appearanceManagement = null,
    GmInventoryManagement? inventoryManagement = null) : IGmWebData
{
    public GmAudit Audit => audit;

    public GmWebStatus Status() => new(Environment.ProcessId, startedAt, options.ChannelPort, options.GamePort, options.GmPort, options.GmWebPort,
        options.PvfPath, options.DataDirectory, Online().Length, ReadMemoryBytes());

    static long? ReadMemoryBytes()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.WorkingSet64;
        }
        // 可选诊断读取失败不应使管理接口失去服务状态。
        catch (Exception) { return null; }
    }

    public OnlineCharacterView[] Online() => online.Snapshot().Select(character => new OnlineCharacterView(character.Account, character.CharacterId,
        character.Name, character.Ready, character.Phase.ToString(), character.State.ToString())).ToArray();

    public GmWebAccount[] Accounts() => accounts.ListAccounts().Select(row => new GmWebAccount(row.Account, row.Disabled, row.Revision, row.Characters)).ToArray();

    public GmWebCharacter[]? Characters(string account) => accounts.ListCharacters(account)?.Select(row =>
        new GmWebCharacter(row.Id, row.Slot, row.Name, row.Job, row.GrowType, row.Level, row.Gold, row.Revision)).ToArray();

    public string Command(string line) => command(line);
    public Task<object> ManageInventoryAsync(GmInventoryChange change) =>
        (inventoryManagement ?? throw new InvalidOperationException("邮箱与背包管理动作尚未装配")).WriteAsync(change);
    public object ReadCharacterAppearance(string account, string name) =>
        (appearanceManagement ?? throw new InvalidOperationException("外观管理尚未装配")).Read(account, name);
    public object ManageCharacterAppearance(GmAppearanceChange change) =>
        (appearanceManagement ?? throw new InvalidOperationException("外观管理尚未装配")).Write(change);
    public object ReadCharacterSocial(string account, string name) =>
        (socialManagement ?? throw new InvalidOperationException("公会与婚姻管理尚未装配")).Read(account, name);
    public object ManageCharacterSocial(GmSocialChange change) =>
        (socialManagement ?? throw new InvalidOperationException("公会与婚姻管理尚未装配")).Write(change.Account, change.Name, change);
    public object ManageAccount(string operation, string account, string? password, long revision, bool? disabled) =>
        (accountManagement ?? throw new InvalidOperationException("账号管理尚未装配")).Write(operation, account, password, revision, disabled);
    public object ReadCharacterProgress(string account, string name) =>
        (progressManagement ?? throw new InvalidOperationException("荣誉与决斗管理尚未装配")).Read(account, name);
    public object ManageCharacterProgress(string account, string name, string operation, int characterId, long revision,
        long? pvpRevision, int level, int? rating, int? powerTitle) =>
        (progressManagement ?? throw new InvalidOperationException("荣誉与决斗管理尚未装配"))
        .Write(account, name, operation, characterId, revision, pvpRevision, level, rating, powerTitle);

    public object ReadRuntimeConfiguration(string name) => name switch
    {
        "monster-ai" when monsterAi is not null => monsterAi.Read(),
        "drop-control" when dropControl is not null => dropControl.Read(),
        "raid-start" when raidStartConfiguration is not null => raidStartConfiguration.Read(),
        _ => throw new InvalidOperationException("当前服务没有装配此运行配置")
    };
    public object SaveRuntimeConfiguration(string name, long expectedRevision, JsonElement configuration) => name switch
    {
        "monster-ai" when monsterAi is not null => monsterAi.Save(expectedRevision, configuration),
        "drop-control" when dropControl is not null => dropControl.Save(expectedRevision, configuration),
        "raid-start" when raidStartConfiguration is not null => raidStartConfiguration.Save(expectedRevision, configuration),
        _ => throw new InvalidOperationException("当前服务没有装配此运行配置")
    };

    public Task<bool> ForceReturnAsync(string account, string? name) => online.ForceReturnToSelectionAsync(account, name);

    public bool Disconnect(string account) => online.Disconnect(account);

    string QuickPath => Path.Combine(options.DataDirectory, "gm-quick-items.json");
    readonly object quickGate = new();

    public string ReadQuickItems()
    {
        lock (quickGate)
        {
            if (!File.Exists(QuickPath)) return "[]";
            try
            {
                string text = File.ReadAllText(QuickPath);
                using var document = System.Text.Json.JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                    return text;
                Console.Error.WriteLine("[WARN] [gm_quick_items_invalid] Quick items file is not a JSON array; returning empty list.");
                return "[]";
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("[WARN] [gm_quick_items_failed] Failed to read quick items: " + ex.Message);
                return "[]";
            }
        }
    }

    // 先写唯一临时文件并刷盘后再原子替换，避免写到一半断电留下坏文件或并发冲突。
    public void WriteQuickItems(string json)
    {
        lock (quickGate)
        {
            Directory.CreateDirectory(options.DataDirectory);
            string temp = QuickPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                DfoServer.Game.Settings.AtomicFileReplace.Move(temp, QuickPath);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // 与入城投影共用同一实例：GM 写入后，下一次入城/换频道的 EVENT_INFO 即按新表下发。
    readonly RaidEntryStore raidWindows = sharedRaidWindows ?? new(options.DataDirectory);
    public string ReadRaidWindows() => raidWindows.ReadJson();
    public void WriteRaidWindows(string json) => raidWindows.Replace(json);

    public object? EventResources(int offset, int limit, string? query, string kind) => eventResources?.Page(offset, limit, query, kind);

    public object EventBusinessStatus() => new
    {
        promotions = PromotionActivities(),
        raidControl = new { name = "四个团本开放时段", purpose = "安徒恩、卢克、超时空漩涡与普雷沿已有时段表独立开放。",
            endpoint = "/api/raid-windows", relatedTab = "Raid", supportsControl = false },
        businesses = new[]
        {
            new { key = "spring-treasure", name = "春节宝藏关联掉落", purpose = "个人八件时装、普通推荐地下城合格领主独立10%掉落。", supportsControl = false, controlReason = "随对应礼包配置启停，不是单独活动开关。" },
            new { key = "vending", name = "投币售货机", purpose = "机器1与3沿真实投币、奖品选择和库存事务工作。", supportsControl = false, controlReason = "属于常驻业务，不等同于活动增益售货机资源。" },
            new { key = "rental", name = "装备租赁与幸运星", purpose = "沿真实租赁等级、价格、租赁点与幸运星规则工作。", supportsControl = false, controlReason = "属于常驻业务，没有通用活动开关。" },
            new { key = "guild-attendance", name = "公会每日出勤", purpose = "保存并查询真实公会出勤记录。", supportsControl = false, controlReason = "不是活动签到领奖，没有通用活动开关。" }
        }
    };

    public object? PromotionActivities()
    {
        var catalog = promotions?.Invoke();
        return catalog?.Activities.Select(activity => new
        {
            key = JsonSerializer.Serialize(activity.Configuration.Rules.Scope), scope = activity.Configuration.Rules.Scope,
            name = activity.Configuration.Rules.Scope == Game.CashShopPromotions.CashShopPromotionPageService.Scope
                ? "众神降世礼包累计购买与宝藏掉落" : "礼包累计购买奖励：" + activity.Configuration.Rules.Scope.Campaign,
            purpose = "按真实礼包配置控制新购买累计奖励与对应关联掉落；已提交订单和历史累计保留。",
            implemented = true, enabled = activity.Configuration.Enabled,
            active = activity.Availability == PromotionAvailability.Active, revision = catalog.Revision,
            statusText = activity.Availability == PromotionAvailability.Active ? "已开启" :
                activity.Availability == PromotionAvailability.Disabled ? "配置已关闭" : "配置开启，资源或奖励校验未通过",
            reason = activity.Availability == PromotionAvailability.Active ? "" : activity.Error ?? activity.Configuration.DisabledReason,
            supportsControl = promotionConfiguration is not null, supportsSchedule = false,
            endpoint = promotionConfiguration is null ? null : "/api/events/promotions",
            controlReason = "启用前重新校验真实商品、奖励及消费者，不提供定时或自动换期。"
        }).ToArray();
    }

    public object SetPromotionEnabled(PromotionScope scope, long expectedRevision, bool enabled)
    {
        if (promotionConfiguration is null) throw new InvalidOperationException("礼包配置控制尚未装配");
        promotionConfiguration.SetEnabled(scope, expectedRevision, enabled);
        return PromotionActivities()!;
    }

    public void NotifyMailArrived(string account, string name)
    {
        if (mailbox.FindRecipient(name) is { } recipient && recipient.Account == account)
            online.Find(account)?.NotifyMailbox(recipient.Id);
    }

    public string DeliverGoldMail(string account, string name, uint gold, string text)
    {
        var recipient = mailbox.FindRecipient(name);
        if (recipient is null || recipient.Account != account)
            return "ERR 角色不存在或不属于该账号";
        // 与寄送、领取一致：邮件金币不得超过收件人等级的携带上限；领取时还要求背包金币加上它不超过上限，否则邮件保留不被领取。
        long limit = goldLimits.CarryLimit(recipient.Level);
        if (gold > limit)
            return "ERR 超过 Lv" + recipient.Level + " 的金币携带上限 " + limit;
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var result = mailbox.Deliver(new("gm:" + Guid.NewGuid().ToString("N"), recipient, "开发GM", text, gold, ImmutableArray<Game.Inventory.Models.InventoryItem>.Empty,
            created, created + 15 * 86400));
        return result.Accepted
            ? "OK " + JsonSerializer.Serialize(new { target = "mail", name = recipient.Name, mail = result.MailId, gold })
            : "ERR 无法发放金币邮件：" + result.Error;
    }
}
