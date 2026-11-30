using DfoServer.Game.Session;
using DfoServer.Game.Accounts;
using Microsoft.Data.Sqlite;
using DfoServer.Game.Characters;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Settings;
using System.Text.Json;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Quests;
using DfoServer.Infrastructure;

namespace DfoServer.Development;

internal static partial class DevelopmentGm
{
    internal static string QueryCharacterScore(ICharacterRepository repository, AccountOwners owners, GameSession? session,
        DevelopmentRequest request, Func<CharacterInvestmentSnapshot, CharacterInvestmentResult> calculate)
    {
        request.Validate();
        if (request.Action != DevelopmentAction.CharacterScore) throw new InvalidDataException("角色评分命令不符");
        var snapshot = Target(session, owners, repository, request, false,
            (_, character) => CharacterInvestmentScore.Capture(character, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        return Ok(calculate(snapshot));
    }

    public const string Written = " 已写入。服务端通行校验立即使用新等级和任务。客户端回到选角并再次进入后刷新画面。属性块仍是匹配职业的初始值。";
    public static string Answer(string line, string defaultAccount, ICharacterRepository repository, AccountOwners owners, Func<string, GameSession?> find,
        MailboxService? mailbox = null, ItemCatalog? items = null, CharacterProgressReset? progress = null,
        InventoryCashShopService? cashShop = null, GameDebugSettings? debugSettings = null,
        Game.Events.ServerEventService? events = null, DevelopmentCatalog? catalog = null,
        Func<int, ChatProbeConnection?>? findConnection = null, ServerLog? log = null, GmNoticeSender? noticeSender = null,
        Action<string>? refreshFatigue = null)
    {
        try
        {
            return Execute(repository, owners, find, DevelopmentRequest.Parse(line, defaultAccount), mailbox, items, progress, cashShop, debugSettings, events, catalog, findConnection, log, noticeSender, refreshFatigue);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or SqliteException or IOException or UnauthorizedAccessException)
        {
            return "ERR " + ex.Message.Replace('\n', ' ').Replace('\r', ' ');
        }
    }

    public static string Execute(ICharacterRepository repository, AccountOwners owners, Func<string, GameSession?> find, DevelopmentRequest request,
        MailboxService? mailbox = null, ItemCatalog? items = null, CharacterProgressReset? progress = null,
        InventoryCashShopService? cashShop = null, GameDebugSettings? debugSettings = null,
        Game.Events.ServerEventService? events = null, DevelopmentCatalog? catalog = null,
        Func<int, ChatProbeConnection?>? findConnection = null, ServerLog? log = null, GmNoticeSender? noticeSender = null,
        Action<string>? refreshFatigue = null)
    {
        try
        {
            request.Validate();
            if (request.Action == DevelopmentAction.AccountSupport)
                return AccountSupport(repository, owners, find(request.Account), request, debugSettings);
            if (request.Action == DevelopmentAction.Adventure) return Adventure(repository, owners, find, request);
            if (request.Action is DevelopmentAction.LuckyProfession or DevelopmentAction.ReturningAdventurer)
                return SetAdventurerBenefit(repository, owners, find, request, debugSettings);
            if (request.Action == DevelopmentAction.BenefitStatus)
                return ReadBenefitStatus(repository, owners, find, request, catalog, debugSettings);
            if (request.Action == DevelopmentAction.DirectMarriage)
                return DirectMarriage(repository, owners, find, request, catalog);
            if (request.Action == DevelopmentAction.MarriageReplace)
                return ReplaceMarriage(repository, owners, find, request, catalog);
            if (request.Action is DevelopmentAction.GuildCreateInfo or DevelopmentAction.GuildCreate)
                return CreateGuild(repository, owners, find, request, catalog);
            if (request.Action == DevelopmentAction.ProfessionOptions)
            {
                var reset = progress ?? throw new InvalidOperationException("职业资源未装配");
                return "OK " + JsonSerializer.Serialize(new
                {
                    baseJobChange = true,
                    jobs = reset.Jobs.Select(job => new
                    {
                        job, name = reset.GetOptions(job).BaseName,
                        branches = reset.GetOptions(job).GrowTypes.Select(option => new
                        {
                            branch = (int)option.Value, name = option.Label,
                            awakenings = new[] { new { stage = 0, name = "未觉醒", growType = (int)option.Value } }
                                .Concat(option.Awakenings.Select((label, index) => new
                                { stage = index + 1, name = label, growType = ((index + 1) << 4) | option.Value }))
                        })
                    })
                });
            }
            if (request.Action == DevelopmentAction.CharacterCopy) return CopyCharacter(repository, owners, find, request, catalog);
            if (request.Action == DevelopmentAction.Profession)
            {
                if (find(request.Account) is not null) throw new InvalidOperationException("改基础职业前请退出该账号，离线后再执行");
                var reset = progress ?? throw new InvalidOperationException("职业资源未装配");
                var itemCatalog = items ?? throw new InvalidOperationException("物品资源未装配");
                var professionCharacter = WithLease(owners, request.Account, lease =>
                {
                    var target = repository.ListRoster(lease).SingleOrDefault(role => string.Equals(role.Name, request.Name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException("角色不存在");
                    var before = repository.LoadCharacter(lease, target.Slot);
                    return repository.ResetProgress(lease, reset.PrepareProfession(before, checked((byte)request.Primary),
                        checked((byte)request.Secondary), itemCatalog, catalog?.Resources.Contracts));
                });
                return "OK " + JsonSerializer.Serialize(new { name = professionCharacter.Name, job = professionCharacter.Job, growType = professionCharacter.GrowType,
                    rev = professionCharacter.Revision, message = "已写入基础职业、转职与觉醒，双技能树已按目标职业重建；重新登录后生效。" });
            }
            if (request.Action == DevelopmentAction.ChatInject)
                return InjectChatProbe(request, findConnection, log);
            if (request.Action == DevelopmentAction.InjectRaw)
                return InjectRaw(request, findConnection, log);
            if (request.Action == DevelopmentAction.Notice)
                return SendNotice(request, noticeSender, log);
            if (request.Action == DevelopmentAction.EquipSlots)
                return ExecuteEquipmentSlots(repository, owners, find(request.Account), request, catalog);
            if (request.Action == DevelopmentAction.Appearance)
                return DescribeAppearance(repository, owners, find(request.Account), request);
            if (request.Action == DevelopmentAction.FatigueBatteryFill)
            {
                var session = find(request.Account);
                var result = session is not null ? session.FillFatigueBatteries()
                    : WithLease(owners, request.Account, lease => repository.FillFatigueBatteries(lease));
                refreshFatigue?.Invoke(request.Account);
                return Ok(new { account = request.Account, characters = result.Characters.Length, changed = result.Changed,
                    message = "已填满该账号全部角色的疲劳蓄电池，之后正常消耗。" });
            }
            if (request.Action == DevelopmentAction.DungeonLimitReset)
            {
                var session = find(request.Account);
                var result = session is not null ? session.ResetDungeonLimits()
                    : WithLease(owners, request.Account, repository.ResetDungeonLimits);
                return "OK " + JsonSerializer.Serialize(result) +
                    " 已刷新当前账号全部角色的副本入场与奖励次数，历史回执、已发资产及购买的追加次数保留。在线角色回到选角后刷新显示。";
            }
            if (request.Action == DevelopmentAction.WeeklyEntryReset)
            {
                var session = find(request.Account);
                var cleared = session is not null
                    ? session.ResetDungeonEntries()
                    : WithLease(owners, request.Account, repository.ResetDungeonEntries);
                return "OK " + JsonSerializer.Serialize(cleared) +
                    " 已恢复该账号副本入场额度（日/周次数、账号次数、冒险团面板、强袭、魔界塔、悲叹塔、" +
                    "祭坛/绝望、四类团本及漩涡引导名额、再战魔界周次数）。团本奖励额度单独刷新，历史记录保留；在线角色回到选角后刷新显示。";
            }
            if (request.Action == DevelopmentAction.RewardLimitReset)
            {
                var session = find(request.Account);
                var reset = session is not null
                    ? session.ResetRewardLimits()
                    : WithLease(owners, request.Account, repository.ResetRewardLimits);
                return "OK " + JsonSerializer.Serialize(reset) +
                    " 已恢复当前周期奖励额度（含改版魔兽日/周领奖次数）；入场额度单独刷新，历史奖励回执、通关事实、待领奖资格及已发邮件保留。";
            }
            if (request.Action == DevelopmentAction.CharacterScoreNotice)
                return SendCharacterScoreNotice(request, noticeSender, catalog?.Resources, log);
            if (request.Action is DevelopmentAction.LukeRewardList or DevelopmentAction.LukeRewardInspect or DevelopmentAction.LukeRewardClaim)
                return ExecuteLukeRewardRecovery(repository, owners, find(request.Account), request, catalog);
            if (request.Action == DevelopmentAction.CharacterScore)
            {
                var resources = catalog?.Resources ?? throw new InvalidDataException("角色建设评分目录未装配");
                return QueryCharacterScore(repository, owners, find(request.Account), request,
                    snapshot => CalculateCharacterScore(snapshot, resources));
            }
            if (request.Action == DevelopmentAction.EquipmentScore)
            {
                var snapshot = Target(find(request.Account), owners, repository, request, false,
                    (_, character) => EquipmentInvestmentScore.Capture(character, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                var scoreItems = items ?? catalog?.Resources.Items ?? throw new InvalidDataException("装备评分目录未装配");
                return Ok(EquipmentInvestmentScore.Calculate(snapshot, scoreItems.Get));
            }
            if (request.Action is DevelopmentAction.Recharge or DevelopmentAction.RechargeStatus)
            {
                var rechargeSession = find(request.Account);
                string result;
                if (request.WebTicket is { } ticket)
                {
                    if (rechargeSession is null)
                        throw new InvalidDataException("充值票据所属游戏连接已关闭，请重新登录后打开充值页");
                    result = rechargeSession.WithRechargeTicket(ticket, request.WebTicketKey, DateTimeOffset.UtcNow,
                        () => Recharge(repository, owners, rechargeSession, request));
                }
                else
                    result = Recharge(repository, owners, rechargeSession, request);

                if (request.Action == DevelopmentAction.Recharge && request.Args[0] == "black-diamond")
                    refreshFatigue?.Invoke(request.Account);
                return result;
            }
            if (request.Action >= DevelopmentAction.Wallet)
                return ExecuteExtended(repository, owners, find(request.Account), request, mailbox,
                    catalog ?? throw new InvalidOperationException("开发GM资源目录未装配"));
            if (request.Action == DevelopmentAction.Event)
            {
                var state = request.Event!.Execute(events ?? throw new InvalidOperationException("活动服务未装配"), out var initialized);
                return "OK " + JsonSerializer.Serialize(new
                {
                    eventId = state.Schedule.EventId, active = state.Active,
                    mode = state.Schedule.OverrideActive is { } active ? active ? "on" : "off" : "auto",
                    state.Schedule.Revision, state.Schedule.StartsAt, state.Schedule.EndsAt, initialized
                });
            }
            if (request.Action == DevelopmentAction.InfiniteFatigue)
            {
                if (debugSettings is null) throw new InvalidOperationException("无限疲劳调试开关仅支持在线服务");
                if (request.Primary >= 0)
                {
                    debugSettings.SetInfiniteFatigue(request.Account, request.Primary == 1);
                    refreshFatigue?.Invoke(request.Account);
                }
                return "OK " + JsonSerializer.Serialize(new { infiniteFatigue = debugSettings.InfiniteFatigueFor(request.Account) });
            }
            if (request.Action == DevelopmentAction.PcRoom)
            {
                if (debugSettings is null) throw new InvalidOperationException("网吧身份开关仅支持在线服务");
                if (request.Primary >= 0) debugSettings.PremiumPcRoom = request.Primary == 1;
                return "OK " + JsonSerializer.Serialize(new { premiumPcRoom = debugSettings.PremiumPcRoom });
            }
            if (request.Action is DevelopmentAction.SupportCompanion or DevelopmentAction.SupportCompanions or DevelopmentAction.SupportCompanionProfile)
            {
                if (debugSettings is null) throw new InvalidOperationException("支援兵选择仅支持在线服务");
                if (request.Primary >= 0)
                {
                    if (request.Action == DevelopmentAction.SupportCompanionProfile)
                    {
                        var configuration = new SupportCompanionConfiguration(request.Primary, request.Args[0], request.Args[1], request.Args[2]);
                        foreach (var kind in GameDebugSettings.SupportCompanionKinds(configuration.SelectionMask))
                            if (!debugSettings.SupportProfiles.HasProfile(DungeonCompanion.BaseId(kind), configuration.TierFor(kind)))
                                throw new InvalidDataException("缺少所选支援兵档次与套装的配套PVF资源，未修改配置");
                        debugSettings.SupportConfiguration = configuration;
                    }
                    else if (request.Action == DevelopmentAction.SupportCompanions) debugSettings.SupportCompanions = request.Primary;
                    else debugSettings.SupportCompanion = (SupportCompanionKind)request.Primary;
                }
                return "OK " + JsonSerializer.Serialize(SupportCompanionState(debugSettings));
            }
            if (request.Action == DevelopmentAction.SummonWangFugui)
            {
                if (debugSettings is null) throw new InvalidOperationException("王富贵开关仅支持在线服务");
                if (request.Primary >= 0) debugSettings.SummonWangFugui = request.Primary == 1;
                return "OK " + JsonSerializer.Serialize(new { summonWangFugui = debugSettings.SummonWangFugui });
            }
            if (request.Action == DevelopmentAction.SummonGuangbing)
            {
                if (debugSettings is null) throw new InvalidOperationException("光兵开关仅支持在线服务");
                if (request.Primary >= 0) debugSettings.SummonGuangbing = request.Primary == 1;
                return "OK " + JsonSerializer.Serialize(new { summonGuangbing = debugSettings.SummonGuangbing });
            }
            if (request.Action == DevelopmentAction.SummonFemaleCrusader)
            {
                if (debugSettings is null) throw new InvalidOperationException("奶妈支援兵开关仅支持在线服务");
                if (request.Primary >= 0) debugSettings.SummonFemaleCrusader = request.Primary == 1;
                return "OK " + JsonSerializer.Serialize(new { summonFemaleCrusader = debugSettings.SummonFemaleCrusader });
            }
            if (request.Action == DevelopmentAction.SummonEnchantress)
            {
                if (debugSettings is null) throw new InvalidOperationException("奶萝支援兵开关仅支持在线服务");
                if (request.Primary >= 0) debugSettings.SummonEnchantress = request.Primary == 1;
                return "OK " + JsonSerializer.Serialize(new { summonEnchantress = debugSettings.SummonEnchantress });
            }
            if (request.Action == DevelopmentAction.CashShopExpiration)
            {
                if (cashShop is null) throw new InvalidOperationException("商城期限调试开关仅支持在线服务");
                if (request.Primary >= 0) cashShop.IgnoreAbsoluteExpiration = request.Primary == 1;
                return "OK " + JsonSerializer.Serialize(new { ignoreAbsoluteExpiration = cashShop.IgnoreAbsoluteExpiration });
            }
            if (request.Action == DevelopmentAction.CashShopUsablePeriod)
            {
                if (cashShop is null) throw new InvalidOperationException("商城相对期限调试开关仅支持在线服务");
                if (request.Primary >= 0) cashShop.IgnoreUsablePeriod = request.Primary == 1;
                return "OK " + JsonSerializer.Serialize(new { ignoreUsablePeriod = cashShop.IgnoreUsablePeriod });
            }
            if (request.Action == DevelopmentAction.Item)
                return SendItem(request, mailbox ?? throw new InvalidOperationException("邮件服务未装配"),
                    items ?? throw new InvalidOperationException("物品资源未装配"));
            if (request.Action == DevelopmentAction.ItemInfo)
                return DescribeItem(request.Primary, items ?? throw new InvalidOperationException("物品资源未装配"));
            var live = find(request.Account);
            if (request.Action == DevelopmentAction.Items)
            {
                // 只读：在线时经原 owner 读取（当前角色取已提交的 Selected），离线时拒绝接管取得租约。
                var character = live is not null ? live.InspectCharacter(request.Name) :
                    WithLease(owners, request.Account, lease => LoadByName(repository, lease, request.Name));
                return DescribeInventory(character, items);
            }
            if (request.Action is DevelopmentAction.BlackDiamond or DevelopmentAction.GoldCard)
            {
                var kind = request.Action switch
                {
                    DevelopmentAction.BlackDiamond => CardMembershipKind.BlackDiamond,
                    _ => CardMembershipKind.GoldCard
                };
                long expires = request.Primary == 0 ? 0 : DateTimeOffset.UtcNow.AddDays(request.Primary).ToUnixTimeSeconds();
                var membership = live is not null ? live.SetCardMembership(request.Name,kind,expires) :
                    WithLease(owners,request.Account,lease => repository.SetCardMembership(lease,request.Name,kind,expires));
                return "OK "+JsonSerializer.Serialize(new {request.Account,kind,expires,
                    ContractType = kind == CardMembershipKind.BlackDiamond ? CardMembership.BlackDiamondType : CardMembership.DevilContractType,
                    Service0Enabled = CardMembership.DevilContractService0Enabled,
                    membership.GoldCardUsed,DailyLimit=CardMembership.DevilContractService0Enabled ? CardMembership.GoldCardDailyLimit : 0})+
                    " 已保存账号会员资格；新通关结算使用新资格。";
            }
            if (request.Action == DevelopmentAction.GrowOptions)
            {
                var roster = live is null ? WithLease(owners, request.Account, repository.ListRoster) : live.Roster();
                var role = roster.SingleOrDefault(value => string.Equals(value.Name, request.Name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("角色不存在");
                return FormatGrowthOptions(role.Job, role.GrowType, progress ?? throw new InvalidOperationException("职业资源未装配"));
            }
            if (!request.Writes)
            {
                var rows = live is null ? WithLease(owners, request.Account, repository.List) : live.QueryCharacters();
                return FormatQuery(request, rows);
            }

            if (request.Action == DevelopmentAction.Gold)
            {
                var character = live is not null ? live.SetCharacterGold(request.Name, (uint)request.Primary) :
                    WithLease(owners, request.Account, lease => SetGold(repository, lease, request));
                return "OK " + Summary(character) + " 该角色金币已设为 " + character.Inventory.Gold + "。客户端回到选角并再次进入后刷新。";
            }
            if (request.Action is DevelopmentAction.Level or DevelopmentAction.Grow)
            {
                var reset = progress ?? throw new InvalidOperationException("等级和职业技能资源未装配");
                var edit = request.ToProgressEdit();
                var character = live is not null ? live.ResetProgress(edit, reset) : WithLease(owners, request.Account, lease =>
                {
                    var target = repository.ListRoster(lease).SingleOrDefault(value => string.Equals(value.Name, request.Name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException("角色不存在");
                    var before = repository.LoadCharacter(lease, target.Slot);
                    return repository.ResetProgress(lease, reset.Prepare(before, edit));
                });
                string note = "";
                if (request.Action == DevelopmentAction.Grow && catalog is not null)
                    (character, note) = FinishGrowthQuests(repository, owners, live, request, reset, catalog, character);
                return "OK " + Summary(character) + (request.Action == DevelopmentAction.Level
                    ? " 已写入。保留已学技能、快捷栏、指令与连招，SP/TP按新等级总额（含额外点数）减已学费用重算。客户端回到选角并再次进入后刷新。"
                    : " 已写入。双技能树已重建，SP/TP恢复为当前等级的完整额度，保留已登记的额外点数。客户端回到选角并再次进入后刷新。") + note;
            }
            var progressEdit = request.ToProgressEdit();
            if (request.Action == DevelopmentAction.QuestAdd && catalog is not null &&
                catalog.Quests.TryGet((int)request.Primary, out var quest) && CyclicQuestGrade(quest.Grade))
                progressEdit = progressEdit with { DailyPeriod = QuestCycle.Day(DateTimeOffset.UtcNow) };
            var updated = live is null ? WithLease(owners, request.Account, lease => repository.UpdateProgress(lease, progressEdit)) : live.UpdateProgress(progressEdit);
            return "OK " + Summary(updated) + Written;
        }
        catch (InvalidOperationException ex) when (ex.Message == "Stale account generation")
        {
            throw new InvalidOperationException("账号世代已变化，请重试");
        }
    }

    static T WithLease<T>(AccountOwners owners, string account, Func<AccountOwners.Lease, T> action)
    {
        // 拒绝接管，避免开发命令断开正在游戏的连接。
        if (!owners.TryAcquire(account, static () =>
        {
        }, DuplicateLoginPolicy.Reject, out var lease, out var reason) || lease is null)
            throw new InvalidOperationException(reason == OwnerRejectReason.DuplicateAccountOwner ? "账号正在使用，请重试" : "无法取得账号");
        using (lease)
            return action(lease);
    }

    static string FormatGrowthOptions(byte job, byte grow, CharacterProgressReset progress)
    {
        var options = progress.GetOptions(job);
        return "OK " + JsonSerializer.Serialize(new
        {
            job, first = grow & 15, second = grow >> 4,
            options = new { baseName = options.BaseName, growTypes = options.GrowTypes.Select(value =>
                new { value = value.Value, label = value.Label, awakenings = value.Awakenings }) }
        });
    }

    static string FormatQuery(DevelopmentRequest request, Character[] rows)
    {
        if (request.Action == DevelopmentAction.List)
            return "OK count=" + rows.Length + (rows.Length == 0 ? "" : " | " + string.Join(" | ", rows.Select(Summary)));
        var match = rows.Where(c => string.Equals(c.Name, request.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (match.Length != 1)
            throw new InvalidDataException("角色不存在");
        var character = match[0];
        return request.Action switch
        {
            DevelopmentAction.Show => "OK " + Summary(character),
            DevelopmentAction.Quests => "OK " + character.Name + " quests=" + string.Join(',', character.CompletedQuests),
            DevelopmentAction.Skills => "OK " + character.Name + " skills=" + string.Join(',', character.Skills.Select(s => s.Id + ":" + s.Level)),
            _ => throw new InvalidDataException("不是查询命令")
        };
    }

    static string Summary(Character character)
    {
        string returnPoint = character.Return is { } back ? back.Town + "/" + back.Area + "/" + back.X + "/" + back.Y : "-";
        return character.Name + " id=" + character.Id + " slot=" + character.Slot +
            " job=" + character.Job + " grow=" + character.GrowType + " level=" + character.Level +
            " story=" + character.AcceptedStoryLevel + " rev=" + character.Revision +
            " pos=" + character.Position.Town + "/" + character.Position.Area + "/" + character.Position.X + "/" + character.Position.Y +
            " ret=" + returnPoint + " quests=" + character.CompletedQuests.Length + " skills=" + character.Skills.Length + " gold=" + character.Inventory.Gold +
            (character.Learning.Initialized ? " sp=" + character.Learning.Trees.Single(tree => tree.Context == character.Learning.ActiveContext).Sp + " tp=" + character.Learning.Trees.Single(tree => tree.Context == character.Learning.ActiveContext).Tp : "");
    }
}
