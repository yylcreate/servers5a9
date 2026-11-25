using DfoServer.Game.Raids;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed record RaidCombatDisplayIdentity(Game.Session.GameSession Session, Game.Accounts.AccountOwners.Lease Owner,
    long SelectionEpoch, ushort Character, Guid Instance, int Phase, AntonRaidBattleState State, bool AntonPreparing, bool PhaseExpired)
{
    public static RaidCombatDisplayIdentity Capture(RaidActor actor, AntonRaidBattleView view) =>
        new(actor.Session, actor.Owner, actor.Epoch, actor.Character, view.Instance, view.Phase, view.State, view.AntonPreparing || view.LukePreparing,
            view.PhaseExpired);
}

internal static partial class RaidCombatProjection
{
    public static void Notice(GameConnectionContext context, AntonRaidBattleView view, RaidActor actor)
    {
        bool Guard() => context.Session.CanPublishRaidBattle(actor, view);
        // 卢克首个Run策略尚无奖励记录，不能借安徒恩投影打开空窗口。
        if (view.State == AntonRaidBattleState.Reward && context.Session.CurrentRaidBattle(actor)?.Kind == RaidKind.Luke &&
            context.Session.RaidCombatResult(view) is null) return;
        bool preyStateFirst = false;
        if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Luke } luke)
            PostLukeSnapshot(context, luke, view, Guard);
        else if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Prey } prey)
        {
            // 587先安装二阶段并关闭旧控件，新符号随后交给新阶段上下文消费。
            preyStateFirst = !prey.PreyGuide && view.Phase == 1 && view.State == AntonRaidBattleState.Fighting && !view.PhaseExpired;
            if (preyStateFirst) PostState(context, view, actor, Guard, "raid_phase_state");
            PostPreySnapshot(context, prey, view, Guard);
        }
        else if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Fiendwar } fiendwar)
        {
            PostFiendwarSnapshot(context, fiendwar, view, Guard);
            context.FiendwarResidentEntry?.Notice(view, actor);
        }
        else if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Anton } anton)
        {
            // DGN HP与资源SET共享原symbol快照；沿已证583读宽同步本次提交。
            foreach (var row in anton.DungeonSnapshot(view))
            {
                if (!context.Owner.Execute(() => Guard() && DungeonChanged(context, view.Instance, row.Id, row.State))) continue;
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_CHANGE_DUNGEON_STATE,
                    RaidCombatPackets.DungeonState(row.Id, 0, row.State), "raid_dungeon_state",
                    () => Guard() && DungeonChanged(context, view.Instance, row.Id, row.State),
                    () => RecordAntonDungeon(context, view.Instance, row.Id, row.State));
            }
            if (anton.HasAntonRewards || anton.PhaseProgress)
                PostAntonSnapshot(context, anton, view, Guard);
        }
        // 正式安徒恩失败先写601，再由写后回调安排原退场/665；SQL或发送失败都不提前离团。
        if (!(view.PhaseExpired && context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Anton, HasAntonRewards: true }) ||
            context.AntonFailureResult.Post(context, actor, view))
            context.LukePhaseExit?.Notice(view, actor);
        if (context.Session.CurrentRaidBattle(actor)?.Kind == RaidKind.Prey && !view.PhaseExpired)
            context.PreyBoarding?.Notice(view, actor);
        if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Anton or RaidKind.Luke or RaidKind.Prey } statusBattle)
        {
            PostStatus(context, statusBattle, view, Guard);
            PostRetryEligibility(context, Guard);
        }
        else if (context.Session.CurrentRaidBattle(actor)?.Kind == RaidKind.Fiendwar)
            PostRetryEligibility(context, Guard);
        if (view.PhaseExpired)
        {
            PostPreyFailure(context, view, actor, Guard);
            PostRoster(context, view, actor, Guard);
            return;
        }
        if (!preyStateFirst) PostState(context, view, actor, Guard, "raid_phase_state");
        if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Luke } resultsBattle)
        {
            context.LukeResults.PostTeam(context, actor, resultsBattle, view);
        }
        PostRoster(context, view, actor, Guard);
        if (view.State is AntonRaidBattleState.Reward or AntonRaidBattleState.Completed)
        {
            RaidClearProjection.Refresh(context, Guard);
            // 两条原阶段writer都在提交后沿此通知；任务不依赖实际领奖，且不重放原终结。
            if (context.Session.ReadBattlePassRaidCompletionState(actor,view) is {} mission)
                context.Sender.Post(0,(ushort)NotiPacketType.BATTLE_PASS_INFO_MISSION,mission.State.ToPayload(),
                    "battle_pass_raid_completion",()=>Guard() && context.Session.CanPublishInventory(mission.Receipt));
        }
    }

    static bool TryBuildRetryEligibility(GameConnectionContext context, Func<bool> current,
        out ((Guid Run, bool Available) Display, byte[] Body, Func<bool> CanSend, Action Written) item)
    {
        if (context.Session.RaidDungeonResultFocus() is not { } receipt)
        {
            item = default;
            return false;
        }
        bool available = context.Session.CanRetryRaidResultDungeon();
        var display = (Run: receipt.Snapshot.Identity.InstanceId, Available: available);
        item = (display, DungeonSettlementPackets.RetryEligibility(available),
            () => current() &&
                context.Session.RaidDungeonResultFocus()?.Snapshot.Identity.InstanceId == display.Run &&
                context.Session.CanRetryRaidResultDungeon() == available && context.RaidRetryDisplay != display,
            () => context.RaidRetryDisplay = display);
        return true;
    }

    static void PostRetryEligibility(GameConnectionContext context, Func<bool> current)
    {
        if (!TryBuildRetryEligibility(context, current, out var item)) return;
        // 261只控制按钮资格。必须有全分队已提交的清图事实，不能借HP0、战况Clear或普通结果页推定。
        // 261只携带资格位；称号等合法提交会替换角色快照，写帧时重捕获同一真实清图实例，
        // 不拿排队前的资产receipt去触发结算快照异常，也不能给后来进入的新实例发旧按钮。
        context.Sender.Post(0, (ushort)NotiPacketType.EPLP_RECHALLENGE,
            item.Body, "raid_result_retry_eligibility", item.CanSend, item.Written);
    }

    internal static Task RefreshRetryEligibilityAsync(GameConnectionContext context, Func<bool> current)
    {
        if (!TryBuildRetryEligibility(context, current, out _)) return Task.CompletedTask;
        PostRetryEligibility(context, current);
        return context.Sender.DrainAsync();
    }

    static void PostRoster(GameConnectionContext context, AntonRaidBattleView view, RaidActor actor, Func<bool> current)
    {
        context.Owner.Execute(() =>
        {
            if (!current() || context.Session.CaptureRaidRoster(actor) is not { Started: { } started } party ||
                started.InstanceId != view.Instance || context.Session.CurrentRaidBattle(actor)?.RosterClears(view) is not { } clears) return false;
            // 02349A20的mode2同时替换实时阶段与成员表，不依赖pending、不打开窗口。
            // 591/op3会强制开窗，仅保留给原有建队、编队流程。
            var body = RaidPackets.Information(2, party.Key, party.TitleBytes, party.Type, party.Leader,
                DfoServer.Game.Characters.CharacterName.Encoding.GetBytes(party.LeaderName), RaidProjection.Members(party),
                RaidProjection.DisplayState(party, view, context), checked((byte)view.Phase), guide: party.Guide, clearCounts: clears, recruitRoles: party.RecruitRoles,
                preyPositions: RaidProjection.PreyPositions(party), preyLocations: RaidProjection.PreyLocations(party, view),
                preyRetryDeadlines: RaidProjection.PreyRetryDeadlines(party, view));
            bool Guard() => current() && actor.Session.HasRaidKey(actor, party.Key) &&
                (context.RaidRosterDisplay is not { } displayed || !body.AsSpan().SequenceEqual(displayed));
            context.Sender.Post(1, (ushort)CmdPacketType.REQUEST_RAID_INFO, body, "raid_clear_counts", Guard,
                () => context.RaidRosterDisplay = body);
            return true;
        });
    }

    internal static void PostAntonSnapshot(GameConnectionContext context, AntonRaidBattle battle,
        AntonRaidBattleView view, Func<bool> current, bool restore = false)
    {
        if (battle.Kind != RaidKind.Anton || view.Instance != battle.Instance ||
            !view.Symbols.TryGetValue("[is exist infection dungeon]", out int infected) ||
            !view.Symbols.TryGetValue("[infection dungeon index]", out int infectionDungeon)) return;
        bool Guard() => current() && battle.IsCurrent(view);
        // 585尾值保留感染身份；01DCF210会对非零身份置symbol7=1，随后583恢复本次真实开闭值及剩余HP。
        var key = new AntonSymbolDisplayKey(view.Instance, view.Phase, context.Session.SelectionEpoch, context.Sender.Epoch);
        bool Full() => restore || context.AntonSymbols.Key != key;
        // 585先写出并调用RecordInfection重置Key；583必须独立判定本场景是否尚未写出过完整符号基线。
        bool SymbolsFull() => restore || context.AntonSymbols.SymbolsKey != key;
        // 仅向已在本场景中的接收者执行本次炸团；进图、重连及显式恢复只安装状态。
        var killEvent = (view.Instance, view.AntonKillAllEvent);
        if (view.AntonKillAllEvent != 0)
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_SET_SYMBOL,
                RaidCombatPackets.Symbols([(102, view.Symbols["[kill all character]"])]), "anton_kill_all_event",
                () => Guard() && !Full() && context.AntonKillAllDisplay != killEvent,
                () => context.AntonKillAllDisplay = killEvent);
        IReadOnlyList<(int Id, GameWorld.Raids.RaidDungeonState State)> published = [];
        // 585与586共用01DD9DD0，重复Clear也会弹横幅；在FIFO实际写帧时过滤。
        context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_DUNGEON_STATE,
            6 + battle.DungeonSnapshot(view).Length * 5,
            () =>
            {
                published = battle.DungeonSnapshot(view).Where(row =>
                    DungeonChanged(context, view.Instance, row.Id, row.State)).ToArray();
                if (!Full() && published.Count == 0 && context.AntonSymbols.Infection == infectionDungeon) return null;
                return RaidCombatPackets.Dungeons(0, published, infectionDungeon);
            }, "raid_dungeon_snapshot", Guard, allowShorter: true, written: () =>
            {
                foreach (var row in published) RecordAntonDungeon(context, view.Instance, row.Id, row.State);
                context.AntonSymbols.RecordInfection(key, infectionDungeon);
            });
        (int Id, int Value)[] publishedSymbols = [];
        context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_SET_SYMBOL,
            1 + battle.SymbolSnapshot(view).Length * 8, () =>
            {
                // 121–125、128是已证影片事件；3–6、9–12是黑色火山孵化召唤事件（[hatchery fail]/[hatchery named create]）：
                // 客户端按当前房间触发器响应每次非零写入；仅在同场景规则事件代变化时投递，进图/重连/恢复只同步基线。
                var symbols = battle.SymbolSnapshot(view);
                publishedSymbols = symbols.Where(row => row.Id is >= 121 and <= 125 or 128
                    ? row.Value != 0 && view.AntonMovieEvents.TryGetValue(row.Id, out long movieEvent) &&
                        (context.AntonMovieDisplayInstance != view.Instance ||
                        context.AntonMovieDisplays.GetValueOrDefault(row.Id) != movieEvent)
                    : row.Id is >= 3 and <= 6 or >= 9 and <= 12
                        ? !SymbolsFull() && row.Value != 0 && view.AntonHatcheryEvents.TryGetValue(row.Id, out long hatcheryEvent) &&
                            (context.AntonHatcheryDisplayInstance != view.Instance ||
                            context.AntonHatcheryDisplays.GetValueOrDefault(row.Id) != hatcheryEvent)
                    : (row.Id != 2 || context.AntonMeteoDisplay != (view.Instance, row.Value)) &&
                        (SymbolsFull() || context.AntonSymbols.Changed(key, row.Id, row.Value))).ToArray();
                return publishedSymbols.Length == 0 ? null : RaidCombatPackets.Symbols(publishedSymbols);
            }, "raid_infection_state", Guard, allowShorter: true, written: () =>
            {
                context.AntonSymbols.Record(key, publishedSymbols);
                context.AntonKillAllDisplay = killEvent;
                foreach (var row in publishedSymbols)
                    if (row.Id == 2) context.AntonMeteoDisplay = (view.Instance, row.Value);
                // 只在当前快照成功写帧后确认。以规则事件代去重，保留未归零的再次SET 1。
                if (context.AntonMovieDisplayInstance != view.Instance)
                {
                    context.AntonMovieDisplays.Clear();
                    context.AntonMovieDisplayInstance = view.Instance;
                }
                foreach (var row in publishedSymbols)
                    if (view.AntonMovieEvents.TryGetValue(row.Id, out long movieEvent))
                        context.AntonMovieDisplays[row.Id] = movieEvent;
                if (context.AntonHatcheryDisplayInstance != view.Instance)
                {
                    context.AntonHatcheryDisplays.Clear();
                    context.AntonHatcheryDisplayInstance = view.Instance;
                }
                foreach (var row in view.AntonHatcheryEvents)
                    context.AntonHatcheryDisplays[row.Key] = row.Value;
            });
        PostAntonTimers(context, battle, view, Guard);
    }

    internal static void PostAntonQuestConditions(GameConnectionContext context, AntonRaidBattleView view,
        RaidActor actor, Func<bool> current)
    {
        if (context.Session.CurrentRaidBattle(actor) is not { Kind: RaidKind.Anton } battle ||
            battle.AntonEligibility(actor.Character, view.Phase)?.AntonQuestProgress is not { } progress) return;
        foreach (var after in progress.After)
        {
            if (!progress.Before.Any(before => before.QuestId == after.QuestId && before.Slot == after.Slot &&
                before.AcceptanceId == after.AcceptanceId && before.ConditionState != after.ConditionState)) continue;
            // 601在客户端触发一次减计数；紧随其后的33安装已提交值，重发也不会累计减计数。
            // 排队期间可能完成其它条件，写帧前只读取同一接取身份的最新权威值。
            context.Sender.PostPrepared(1, (ushort)CmdPacketType.SET_QUEST_TRIGGER, 7, () =>
            {
                if (context.Session.CaptureAntonPhaseQuestConditions(view) is not { } receipt ||
                    !context.Session.CanPublishQuestLifecycle(receipt)) return null;
                var active = receipt.Character.ActiveMainQuests.SingleOrDefault(row =>
                    row.QuestId == after.QuestId && row.Slot == after.Slot && row.AcceptanceId == after.AcceptanceId);
                return active is null ? null : QuestPackets.ClearTrigger(active.QuestId, active.ConditionState);
            }, "anton_phase_quest_conditions", current);
        }
    }

    static bool DungeonChanged(GameConnectionContext context, Guid instance, int dungeon,
        GameWorld.Raids.RaidDungeonState state) => context.AntonDungeonDisplayInstance != instance ||
        !context.AntonDungeonDisplays.TryGetValue(dungeon, out var previous) || previous != state;

    static void RecordAntonDungeon(GameConnectionContext context, Guid instance, int dungeon,
        GameWorld.Raids.RaidDungeonState state)
    {
        if (context.AntonDungeonDisplayInstance != instance)
        {
            context.AntonDungeonDisplays.Clear();
            context.AntonDungeonDisplayInstance = instance;
        }
        context.AntonDungeonDisplays[dungeon] = state;
    }

    internal static void Selection(GameConnectionContext context, Func<bool> current)
    {
        if (context.Session.AntonRaidMap() is not { } map) return;
        var view = map.Battle.View;
        PostAntonSnapshot(context, map.Battle, view, () => current() &&
            context.Session.StartedRaid?.InstanceId == view.Instance && context.Session.CanPublishRaidBattle(map.Actor, view), restore: true);
        if (view.State == AntonRaidBattleState.Fighting && map.Battle.HasAntonRewards)
            PostState(context, view, map.Actor, () => current() && context.Session.CanPublishRaidBattle(map.Actor, view), "anton_selection_phase_state");
    }

    internal static void PostState(GameConnectionContext context, AntonRaidBattleView view, RaidActor actor,
        Func<bool> current, string action, bool sceneFollowsQueuedAreaUsers = false)
    {
        if (context.Session.CurrentRaidBattle(actor)?.Kind == RaidKind.Fiendwar)
        {
            PostFiendwarState(context, view, actor, current);
            return;
        }
        if (view.PhaseExpired) return;
        // 业务Completed并非原生翻牌状态。无资格成员没有牌面可恢复，有资格成员的
        // 末张结果也必须保留原窗口，均不能借587=4重开一个不可选择的空四卡/八卡页。
        if (view.State == AntonRaidBattleState.Completed && context.Session.CurrentRaidBattle(actor) is { } endedBattle)
        {
            if (endedBattle.Kind == RaidKind.Prey)
            { PostPreyResults(context, actor, endedBattle, view); return; }
            if (endedBattle.Kind == RaidKind.Luke) return;
        }
        // Luke的业务Completed与原生state4共用数值，但state4会重新安装翻牌组合对象。
        // 本阶段牌面已打开时，末张600后的业务终结只更新名册/次数，不重建正在播放的第二轮翻牌。
        if (view.State == AntonRaidBattleState.Completed &&
            context.Session.CurrentRaidBattle(actor) is { } completedBattle &&
            (completedBattle.HasAntonRewards ? context.AntonCardsDisplay : context.RaidMovieCards) is { State: AntonRaidBattleState.Reward } cards &&
            (completedBattle.Kind == RaidKind.Luke || completedBattle.HasAntonRewards) &&
            cards.Session == actor.Session && cards.Owner == actor.Owner && cards.SelectionEpoch == actor.Epoch &&
            cards.Character == actor.Character && cards.Instance == view.Instance && cards.Phase == view.Phase)
            return;
        context.Owner.Execute(() =>
        {
            bool preyPreparing = context.Session.CurrentRaidBattle(actor)?.PreyPreparationPending(view) == true;
            bool preyBoarding = view.State == AntonRaidBattleState.Fighting &&
                context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Prey } preyCurrent &&
                (!preyCurrent.PreyGuide || preyPreparing) &&
                context.PreyBoardingPending(view.Instance);
            var identity = RaidCombatDisplayIdentity.Capture(actor, view) with
                { AntonPreparing = view.AntonPreparing || view.LukePreparing || preyPreparing || preyBoarding };
            bool SceneReady()
            {
                if (view.State != AntonRaidBattleState.Reward) return true;
                // 回城已提交不等于客户端已安装24；安徒恩原地电影仍允许在副本场景播放。
                if (context.Session.Phase == Game.Session.SessionPhase.Town && context.Sender.DungeonSceneWritten) return false;
                var battle = context.Session.CurrentRaidBattle(actor);
                if (battle is { Kind: RaidKind.Prey, PreyGuide: true })
                    return context.Session.Phase == Game.Session.SessionPhase.Town && !context.Sender.DungeonSceneWritten &&
                        context.LukePhaseExit?.ReturnPending(view.Instance) != true;
                if (battle is { Kind: RaidKind.Prey, PreyGuide: false })
                    return context.Session.Phase == Game.Session.SessionPhase.Town &&
                        context.LukePhaseExit?.ReturnPending(view.Instance) != true;
                return battle?.Kind != RaidKind.Luke || context.Session.Phase == Game.Session.SessionPhase.Town;
            }
            // 引导退场的24已经排在本包之前。入队时副本场景标记仍在，写帧时再由Show复核；场景未卸下则丢弃。
            if (!sceneFollowsQueuedAreaUsers && !SceneReady()) return false;
            bool completedTeam = view.State == AntonRaidBattleState.Completed &&
                context.Session.CurrentRaidBattle(actor) is { HasAntonRewards: true } formalAnton &&
                formalAnton.AntonEligibility(actor.Character, view.Phase) is { Eligible: true, Source: AntonResourceRewards.Source };
            if (completedTeam && !context.AntonResults.PostTeam(context, actor,
                context.Session.CurrentRaidBattle(actor)!, view)) return false;
            bool Show() => current() && SceneReady() && context.RaidDisplay != identity &&
                (!completedTeam || context.AntonResults.HasTeam(actor, view));
            // 引导的601本地演出和type3结果控制器均使用显示阶段1；业务身份与守卫仍取原阶段。
            byte[] state = view.State == AntonRaidBattleState.Reward &&
                context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Prey, PreyGuide: true }
                ? [(byte)view.State, 1] : RaidCombatPackets.State(view);
            // 587同state/phase仍会重新安装原生动画；601只判断，587成功写帧才确认。
            // 两包在本人owner内连续入队，无网络等待；仅使用Post，不用于QueuePublished的提前guard。
            // 601使用资格提交后冻结的真实阶段统计。
            if (view.State == AntonRaidBattleState.Reward && context.Session.RaidCombatResult(view) is { } result)
            {
                bool resultWritten = false;
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_RESULT, RaidCombatPackets.Result(result).Length,
                    () => context.Session.RaidCombatResult(view) is { } currentResult ? RaidCombatPackets.Result(currentResult) : null,
                    "raid_phase_result", Show, written: () => resultWritten = true);
                PostAntonQuestConditions(context, view, actor, () => resultWritten && actor.IsCurrent &&
                    context.Session.CurrentRaidBattle(actor)?.Instance == view.Instance);
            }
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_STATE,
                preyPreparing || preyBoarding ? [1, checked((byte)view.Phase)] : state, action, Show, () =>
            {
                if (actor.IsCurrent && context.Session.CurrentRaidBattle(actor)?.Instance == view.Instance)
                    context.RaidDisplay = identity;
            });
            if (preyBoarding)
            {
                var flight = (actor.Epoch, actor.Character, view.Instance);
                // 594同时启动原生倒数与飞鸟，开团立即发送；原36及23/24完成前仍保持本人state1。
                context.Sender.Post(0, (ushort)NotiPacketType.PREPARE_START_RAID, [], "prey_boarding_flight",
                    () => current() && context.RaidDisplay == identity && context.PreyFlightDisplay != flight &&
                        context.Session.CurrentRaidBattle(actor)?.View is { State: AntonRaidBattleState.Fighting, PhaseExpired: false, ClockFaulted: false } latest &&
                        context.Session.Phase == Game.Session.SessionPhase.Town &&
                        context.Session.Selected?.Position is { Town: 59, Area: 2 },
                    () => context.PreyFlightDisplay = flight);
            }
            if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Luke } rewardLuke)
                context.LukeResults.PostIneligible(context, actor, rewardLuke, view);
            if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Luke } lukeMovie)
                PostLukeMovieCards(context, actor, lukeMovie, view);
            if (view.State == AntonRaidBattleState.Reward &&
                context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Prey } preyMovie)
                PostPreyResults(context, actor, preyMovie, view);
            if (view.State == AntonRaidBattleState.Reward && view.AntonCardsReady &&
                context.Session.CurrentRaidBattle(actor) is { HasAntonRewards: true } rewardBattle &&
                rewardBattle.RewardPolicy(actor, view.Phase) is { } policy &&
                rewardBattle.AntonEligibility(actor.Character, view.Phase) is { Eligible: true })
            {
                bool teamRequired = policy.Source == AntonResourceRewards.Source;
                if (teamRequired && !context.AntonResults.PostTeam(context, actor, rewardBattle, view)) return false;
                bool Cards() => current() && context.RaidDisplay == identity && context.AntonCardsDisplay != identity &&
                    (!teamRequired || context.AntonResults.HasTeam(actor, view));
                // 只在影片屏障结束后开放共同翻牌组合对象。初始列表不预填本人已选结果。
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_STATE, [4, checked((byte)view.Phase)], "anton_movie_cards", Cards);
                // 选择列表只描述牌面；实际物品结果沿冻结的奖励回执发布。
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MOVIE_SKIP, [], "anton_movie_skip", Cards);
                var kinds = new byte[] { 1, 0 }.Concat(policy.Offers.Any(offer => offer.Kind == 2) ? [2] : Array.Empty<byte>()).ToArray();
                foreach (byte kind in kinds)
                    context.Sender.Post(0, (ushort)NotiPacketType.RAID_REWARD_LIST,
                        AntonRewardPackets.Choices(kind), "anton_card_list", Cards, kind == kinds[^1] ? () => context.AntonCardsDisplay = identity : null);
            }
            if (view.State == AntonRaidBattleState.Intermission &&
                context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Anton } anton)
            {
                // 86顺序STATE→SET_TIMER→REMAIN_TIME；泵写帧时重算剩余值，旧view不能续新阶段。
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_SET_TIMER, 13,
                    () => anton.AntonWaitSeconds(view) is { } seconds && seconds > 0
                        ? RaidCombatPackets.AntonWaitTimer(seconds, checked((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + seconds))) : null,
                    "anton_wait_timer", () => current() && context.RaidDisplay == identity);
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_REMAIN_TIME, 5,
                    () => anton.AntonWaitSeconds(view) is { } seconds
                        ? RaidCombatPackets.AntonWaitRemaining(view.AntonPreparing ? (byte)0 : (byte)1, seconds) : null,
                    "anton_wait_remaining", () => current() && context.RaidDisplay == identity);
                if (view.AntonPreparing)
                    context.Sender.Post(0, (ushort)NotiPacketType.PREPARE_START_RAID, [], "anton_phase2_prepare", current);
            }
            if (view.State == AntonRaidBattleState.Intermission &&
                context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Luke } luke)
            {
                // 597的key1为已证待命标题；不套用Anton绝对时钟或Luke零秒RESET。
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_REMAIN_TIME, 5,
                    () => luke.LukeWaitSeconds(view) is { } seconds ? RaidCombatPackets.AntonWaitRemaining(1, seconds) : null,
                    "luke_wait_remaining", () => current() && context.RaidDisplay == identity);
                if (view.LukePreparing)
                    context.Sender.Post(0, (ushort)NotiPacketType.PREPARE_START_RAID, [], "luke_phase2_prepare", current);
            }
            if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Prey } preparingPrey && preyPreparing)
            {
                // 597仅为导航余时；原生可视倒数及飞鸟由已发送的594负责。
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_REMAIN_TIME, 5,
                    () => preparingPrey.PreyPreparationSeconds(view) is { } seconds ? RaidCombatPackets.AntonWaitRemaining(0, seconds) : null,
                    "prey_prepare_remaining", () => current() && context.RaidDisplay == identity);
            }
            // 778没有阶段字段；对应587确实写出后才可按该phase解释used，不发送P1假计数。
            if (view.Phase == 1 && view.LukePhaseCoinsUsed is { } used)
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_PHASE_COIN_INFO,
                    RaidCombatPackets.PhaseCoins(used), "raid_phase_coins", () => current() && context.RaidDisplay == identity);
            if (!preyPreparing && view.State == AntonRaidBattleState.Fighting && view.PhaseClockGeneration > 0 &&
                context.Session.CurrentRaidBattle(actor) is { } battle && (battle.Kind is RaidKind.Luke or RaidKind.Prey || battle.HasAntonRewards))
            {
                if (battle.Kind == RaidKind.Anton)
                    context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_SET_TIMER, 13,
                        () => battle.LukePhaseSeconds(view.Instance, view.Phase, view.PhaseClockGeneration) is { } remaining
                            ? RaidCombatPackets.AntonWaitTimer(remaining, checked((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + remaining))) : null,
                        "anton_phase_timer", () => current() && context.RaidDisplay == identity);
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_REMAIN_TIME, 5,
                    () => battle.LukePhaseSeconds(view.Instance, view.Phase, view.PhaseClockGeneration) is { } seconds
                        ? RaidCombatPackets.PhaseRemaining(seconds) : null, battle.Kind == RaidKind.Anton ? "anton_phase_remaining" : "luke_phase_remaining",
                    () => current() && context.RaidDisplay == identity);
            }
            return true;
        });
    }

    internal static void PostLukeSnapshot(GameConnectionContext context, AntonRaidBattle battle,
        AntonRaidBattleView view, Func<bool> guard, bool restore = false)
    {
        if (battle.Kind != RaidKind.Luke || view.Instance != battle.Instance) return;
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_SET_SYMBOL,
            RaidCombatPackets.Symbols(battle.SymbolSnapshot(view)), "raid_symbol_snapshot", guard);
        // 覆盖本实例全部15图；非当前phase显式Hide，防上阶段/旧团残留Open。
        // 586缺键会创建记录；不用585未知尾字段改变共享symbol7/8。
        foreach (var row in battle.DungeonSnapshot(view))
        {
            bool EventPending() => row.State == GameWorld.Raids.RaidDungeonState.Clear && battle.HasPendingLukeRunClear(view, row.Id);
            // 已显示的不变状态不占发送队列；仍在写出时复核，显式恢复继续补全非Clear记录。
            if (!context.Owner.Execute(() => guard() && !EventPending() && (restore && row.State != GameWorld.Raids.RaidDungeonState.Clear ||
                DungeonChanged(context, view.Instance, row.Id, row.State)))) continue;
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_CHANGE_DUNGEON_STATE,
                RaidCombatPackets.DungeonState(row.Id, 0, row.State), "raid_dungeon_snapshot",
                // 显式开团恢复补齐非通关记录；Clear仍去重，避免重播横幅。
                () => guard() && !EventPending() && (restore && row.State != GameWorld.Raids.RaidDungeonState.Clear ||
                    DungeonChanged(context, view.Instance, row.Id, row.State)),
                () => RecordAntonDungeon(context, view.Instance, row.Id, row.State));
        }
        PostLukeTimers(context, battle, view, guard);
        PostLukeCards(context, battle, view, guard);
    }

    internal static void PostPreySnapshot(GameConnectionContext context, AntonRaidBattle battle,
        AntonRaidBattleView view, Func<bool> guard)
    {
        if (battle.Kind != RaidKind.Prey || view.Instance != battle.Instance) return;
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_SET_SYMBOL,
            RaidCombatPackets.Symbols(battle.SymbolSnapshot(view)), "prey_symbol_snapshot", guard);
        // 015BCB50/op1启动原生音效与五秒红色警报；只消费真实碰撞/破甲事件，快照重发不重播。
        var warning = (view.Instance, view.PreyWarningEvent);
        if (battle.PreyWarningCurrent(view))
            context.Sender.Post(0, (ushort)NotiPacketType.PREY_RAID, RaidCombatPackets.PreyStatus(1), "prey_ship_warning",
                () => guard() && battle.PreyWarningCurrent(view) && context.PreyWarningDisplay != warning,
                () => context.PreyWarningDisplay = warning);
        foreach (var row in battle.DungeonSnapshot(view))
        {
            if (!context.Owner.Execute(() => guard() && DungeonChanged(context, view.Instance, row.Id, row.State))) continue;
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_CHANGE_DUNGEON_STATE,
                RaidCombatPackets.DungeonState(row.Id, 0, row.State), "prey_dungeon_snapshot",
                () => guard() && DungeonChanged(context, view.Instance, row.Id, row.State),
                row.State != GameWorld.Raids.RaidDungeonState.Clear ? () => RecordAntonDungeon(context, view.Instance, row.Id, row.State) : null);
            if (row.State == GameWorld.Raids.RaidDungeonState.Clear)
                context.Sender.Post(0, (ushort)NotiPacketType.PREY_RAID, RaidCombatPackets.PreyStatus(5, row.Id),
                    "prey_dungeon_cleared", () => guard() && DungeonChanged(context, view.Instance, row.Id, row.State),
                    () => RecordAntonDungeon(context, view.Instance, row.Id, row.State));
        }
        foreach (var timer in view.Timers.Keys.Where(timer => timer.Kind is 1 or 2 or 10001 or 10002))
            context.Sender.PostPrepared(0, (ushort)NotiPacketType.RAID_SET_TIMER, 13,
                () => battle.PreyTimerSeconds(view, timer) is { } seconds
                    // 01DD06B0频道50忽略中列，以now+末列保存截止点；补发只写当前剩余值。
                    ? RaidCombatPackets.LukePositiveTimer(checked((sbyte)(timer.Kind % 10000)), timer.DungeonId, 0, seconds) : null,
                "prey_rule_timer", guard);
        for (byte group = 0; group < 3; group++)
        {
            int target = view.PreyMarkers.GetValueOrDefault(group);
            byte markerGroup = group;
            bool Changed() => context.PreyMarkerDisplays.TryGetValue(markerGroup, out var old)
                ? old != (view.Instance, view.Phase, target) : target != 0;
            if (!context.Owner.Execute(() => guard() && Changed())) continue;
            context.Sender.TryPost(0, (ushort)NotiPacketType.PREY_RAID, RaidCombatPackets.PreyMarker(group, target),
                "prey_marker_snapshot", () => guard() && Changed(),
                () => context.PreyMarkerDisplays[markerGroup] = (view.Instance, view.Phase, target));
        }

    }


}
