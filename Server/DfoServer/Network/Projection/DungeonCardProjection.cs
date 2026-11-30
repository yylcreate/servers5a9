using DfoServer.Game.Currency;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Game.Inventory.Services;
using DfoServer.Network.Handlers;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection.Inventory;

namespace DfoServer.Network.Projection;

// 每连接只有一个翻牌计时任务：普通牌从首次ACK70写出起计时，不随选择或重复握手续期。
internal sealed class DungeonCardProjection(GameConnectionContext context, ServerLog log,
    InventoryProjection? inventory = null, PartyDungeonService? partyDungeons = null,
    QuestCompletionHandler? hopeCompletion = null, Func<Exception,bool>? isBusy = null,
    TimeProvider? clock = null, TimeSpan? selectionDuration = null) : IAsyncDisposable
{
    sealed record PendingDelivery(FormalDungeonReceipt Receipt, InventoryResult? Inventory, uint? MailId,
        bool RunHope, bool PaidCardMission);

    sealed class SelectionWindow(FormalDungeonReceipt receipt, TimeSpan duration)
    {
        public FormalDungeonReceipt Receipt { get; } = receipt;
        public TimeSpan Duration { get; } = duration;
        public TaskCompletionSource<long?> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<PendingDelivery> Deliveries { get; } = new(2);
    }

    TimeProvider Clock => clock ?? TimeProvider.System;

    CancellationTokenSource? cancellation;
    Task pending = Task.CompletedTask;
    readonly object deliveryGate = new();
    SelectionWindow? selectionWindow;

    internal static async Task PublishSelectionAsync(GameConnectionContext context, FormalDungeonReceipt receipt,
        DungeonCardView view, DungeonCardView?[]? snapshot, string action)
    {
        var scene = context.PartyCardScene;
        bool ordered = snapshot is not null && context.DispatchGates?.HasShared == true;
        bool Current() => (ordered ? context.Session.CanPublishPartyCards(receipt) : context.Session.CanPublishCardView(receipt, view)) &&
            (snapshot is null || scene is not null && ReferenceEquals(context.Session.PartyDungeon, scene.Instance) &&
                (ordered ? scene.Instance.CanPublishCardSnapshot(snapshot) : scene.Instance.IsCardSnapshotCurrent(snapshot)));
        await context.Reply(CmdPacketType.SELECT_CARD, DungeonSettlementPackets.CardSelected(view, snapshot), action, Current);
    }

    public async Task OpenOrdinaryAsync(FormalDungeonReceipt receipt, byte[] rights)
    {
        const string action = "formal_card_rights";
        bool Current() => context.Session.CanPublishPartyCards(receipt);
        if (selectionDuration is not { Ticks: > 0 } duration)
        {
            await context.Reply(CmdPacketType.CARD_SELECT_RIGHT_STATE, rights, action, Current);
            await StartAsync(receipt);
            return;
        }
        if (!context.Session.ScheduleFormalDungeonCard(receipt))
        {
            await context.Reply(CmdPacketType.CARD_SELECT_RIGHT_STATE, rights, action, Current);
            return;
        }
        var window = new SelectionWindow(receipt, duration);
        await StartRevealAsync(receipt, window);

        // 组队ACK只入队，不持共享门禁等待慢连接；写出后才启动本人的选牌时钟。
        if (!context.Sender.TryPost(1, (ushort)CmdPacketType.CARD_SELECT_RIGHT_STATE, rights, action, Current, written: () =>
        {
            long openedAt = Clock.GetTimestamp();
            window.Opened.TrySetResult(context.Session.OpenFormalDungeonCardWindow(receipt, openedAt, duration) ? openedAt : null);
        }))
            throw new IOException("Card rights send queue unavailable");
    }

    public Task StartAsync(FormalDungeonReceipt receipt) =>
        (receipt.Entry.IsTournament ? context.Session.ScheduleTournamentCard(receipt) : context.Session.ScheduleFormalDungeonCard(receipt))
            ? StartRevealAsync(receipt, null) : Task.CompletedTask;

    async Task StartRevealAsync(FormalDungeonReceipt receipt, SelectionWindow? window)
    {
        await StopAsync();
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
        lock (deliveryGate) selectionWindow = window;
        pending = RevealAsync(receipt, window, cancellation.Token);
    }

    async Task RevealAsync(FormalDungeonReceipt expected, SelectionWindow? window, CancellationToken stop)
    {
        try
        {
            // 大会及未启用延迟投影的夹具沿用原自动翻牌。
            if (window is null) await Task.Delay(TimeSpan.FromSeconds(4), stop);
            else
            {
                if (await window.Opened.Task.WaitAsync(stop) is not { } openedAt) return;
                var remaining = window.Duration - Clock.GetElapsedTime(openedAt);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, Clock, stop);
            }
            bool retryHope = false;
            bool retryMission = false;
            for (int attempt = 0; ; attempt++)
            {
                bool retryReveal = false;
                using (var gates = await DispatchGateScope.EnterAsync(context, stop))
                {
                    using var publication = !gates.HasShared ? null : context.Sender.QueuePublication(() => context.Owner.IsCurrent && !context.Stop.IsCancellationRequested);
                    if (expected.Entry.IsTournament)
                    {
                        FormalTournamentCardResult? tournament = null;
                        try { tournament = context.Session.RevealTournamentCards(expected); }
                        catch (Exception error) when (attempt < 24 && isBusy?.Invoke(error) == true)
                        {
                            retryReveal = true;
                            log.Write("formal_card_reveal_busy", new { Connection = context.Id, expected.Snapshot.Identity, Attempt = attempt + 1 });
                        }
                        if (!retryReveal)
                        {
                            if (tournament is null) return;
                            await PublishTournamentAsync(context, tournament, inventory, "formal_tournament_auto_reveal");
                            log.Write("formal_tournament_reward_selected", new { Connection = context.Id, expected.Snapshot.Identity,
                                tournament.Choices, tournament.Complete, tournament.Duplicate, tournament.MailId, Automatic = true });
                            return;
                        }
                    }
                    else
                    {
                        if (window is not null && !context.Session.LockFormalDungeonCardChoices(expected)) return;
                        FormalFreeCardResult? result = null;
                        try { result = context.Session.RevealFormalDungeonCard(expected); }
                        catch (Exception error) when (attempt < 24 && isBusy?.Invoke(error) == true)
                        {
                            retryReveal = true;
                            log.Write("formal_card_reveal_busy", new { Connection = context.Id, expected.Snapshot.Identity, Attempt = attempt + 1 });
                        }
                        catch (Exception error) when (window is not null && error is not OutOfMemoryException)
                        {
                            // 自动选牌失败不阻止已经提交的手动牌刷新。
                            await CompleteWindowAsync(window);
                            throw;
                        }
                        if (!retryReveal)
                        {
                            if (result is null)
                            {
                                if (window is not null) await CompleteWindowAsync(window);
                                return;
                            }
                            var receipt = result.Receipt;
                            var view = context.Session.FormalCardState(receipt) ?? throw new InvalidOperationException("自动翻牌展示已失效");
                            var instance = context.Session.PartyDungeon;
                            var snapshot = instance?.RecordCard(context.Session, view);
                            await PublishSelectionAsync(context, receipt, view, snapshot, "formal_free_card_auto_reveal");
                            if (instance is not null && snapshot is not null)
                                partyDungeons?.PublishSettlementCard(instance, context.Session, snapshot);
                            if (window is not null)
                            {
                                await ScheduleDeliveryAsync(receipt, result.Inventory, result.MailId);
                                await CompleteWindowAsync(window);
                            }
                            else
                            {
                                if (result.Inventory is { } changed)
                                    await (inventory ?? throw new InvalidOperationException("自动翻牌缺少库存投影")).RefreshAsync(context, changed);
                                if (result.MailId is not null) context.Session.NotifyMailbox(receipt.Character.Id);
                            }
                            // 仅有已完成任务会在牌面提交后通过既有原子领奖合同自动交付；未达成条件时静默跳过。
                            if (hopeCompletion is not null)
                            {
                                try { await hopeCompletion.CompleteHopeAfterCardAsync(context); }
                                catch (Exception error) when (isBusy?.Invoke(error) == true)
                                {
                                    retryHope = true;
                                    log.Write("formal_hope_reward_busy", new { Connection = context.Id, receipt.Snapshot.Identity });
                                }
                                catch (IOException error) when (error.InnerException is { } inner && isBusy?.Invoke(inner) == true)
                                {
                                    retryMission = true;
                                    log.Write("formal_hope_mission_busy", new { Connection = context.Id, receipt.Snapshot.Identity });
                                }
                            }
                            log.Write("formal_free_card_revealed", new { Connection = context.Id, receipt.Snapshot.Identity });
                            break;
                        }
                    }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200), stop);
            }
            while (retryHope || retryMission)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), stop);
                using var gates = await DispatchGateScope.EnterAsync(context, stop);
                using var publication = !gates.HasShared ? null : context.Sender.QueuePublication(() => context.Owner.IsCurrent && !context.Stop.IsCancellationRequested);
                if (!context.Session.CanPublishDungeonCard(expected)) return;
                try
                {
                    if (retryHope)
                    {
                        await hopeCompletion!.CompleteHopeAfterCardAsync(context);
                        retryHope = false;
                    }
                    else
                    {
                        await BattlePassMissionProjection.RefreshAsync(context);
                        retryMission = false;
                    }
                }
                catch (Exception error) when (isBusy?.Invoke(error) == true) { }
                catch (IOException error) when (error.InnerException is { } inner && isBusy?.Invoke(inner) == true)
                {
                    retryHope = false;
                    retryMission = true;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || context.Stop.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log.Write(expected.Entry.IsTournament ? "formal_tournament_reward_failed" :
                window is not null ? "formal_card_delivery_failed" : "formal_free_card_failed",
                new { Connection = context.Id, expected.Snapshot.Identity, Error = error.Message });
        }
    }

    internal static async Task PublishTournamentAsync(GameConnectionContext context, FormalTournamentCardResult result,
        InventoryProjection? inventory, string action)
    {
        await context.Reply(CmdPacketType.TOURNAMENT_REWARD_SELECT,
            DungeonSettlementPackets.TournamentSelection(result.Receipt.PartySlot, result.Reward, result.Choices.AsSpan()), action,
            () => context.Session.CanPublishTournamentCards(result));
        if (result.Inventory is { } changed)
            await (inventory ?? throw new InvalidOperationException("大会领奖缺少库存投影")).RefreshAsync(context, changed);
        if (result.MailId is not null) context.Session.NotifyMailbox(result.Receipt.Character.Id);
    }

    public Task ScheduleDeliveryAsync(FormalDungeonReceipt receipt, InventoryResult? inventoryResult, uint? mailId,
        bool runHope = false, bool paidCardMission = false)
    {
        if (inventoryResult is null && mailId is null && !runHope && !paidCardMission)
            return Task.CompletedTask;
        var delivery = new PendingDelivery(receipt, inventoryResult, mailId, runHope, paidCardMission);
        lock (deliveryGate)
        {
            if (selectionWindow is { } window && SameCardIdentity(window.Receipt, receipt))
            {
                // 同一行重放仍答复牌面，窗口内最多保留一次免费和一次付费投影。
                if (!window.Deliveries.Any(item => item.PaidCardMission == paidCardMission))
                    window.Deliveries.Add(delivery);
                return Task.CompletedTask;
            }
        }
        return DeliverBatchAsync(receipt, [delivery]);
    }

    static bool SameCardIdentity(FormalDungeonReceipt first, FormalDungeonReceipt second) =>
        first.Generation == second.Generation && first.SelectionEpoch == second.SelectionEpoch &&
        first.Snapshot.Identity == second.Snapshot.Identity;

    public async Task FlushDeliveryAsync()
    {
        SelectionWindow? window;
        lock (deliveryGate) window = selectionWindow;
        if (window is null || !context.Session.LockFormalDungeonCardChoices(window.Receipt)) return;
        cancellation?.Cancel();
        await CompleteWindowAsync(window);
    }

    async Task CompleteWindowAsync(SelectionWindow window)
    {
        lock (deliveryGate)
        {
            if (!ReferenceEquals(selectionWindow, window)) return;
            selectionWindow = null;
        }
        await DeliverBatchAsync(window.Receipt, window.Deliveries);
    }

    async Task DeliverBatchAsync(FormalDungeonReceipt expected, IReadOnlyList<PendingDelivery> batch)
    {
        if (batch.Count == 0 || !context.Session.CanPublishPartyCards(expected) ||
            context.Session.ReadInventoryForSynchronization() is not { } snapshot ||
            snapshot.Generation != expected.Generation || snapshot.SelectionEpoch != expected.SelectionEpoch ||
            snapshot.DungeonIdentity != expected.Snapshot.Identity) return;
        bool Continue() => context.Owner.IsCurrent && !context.Stop.IsCancellationRequested &&
            context.Session.CanContinueCardRewardPublication(snapshot);
        // 当前快照按原库存守卫准入。已经排在退场应答前的帧，只按同一选角复核。
        using var publication = context.Sender.IsPublicationQueued ? context.Sender.QueuePublication(Continue) : null;

        var rewards = batch.Select(item => item.Inventory).OfType<InventoryResult>()
            .Where(result => result.Plan is { Changed: true }).ToArray();
        if (rewards.Length != 0)
        {
            var projection = inventory ?? throw new InvalidOperationException("翻牌缺少库存投影");
            var before = rewards[0].Plan!.Before;
            var after = rewards[^1].Plan!.After;
            bool contiguous = after == snapshot.Character.Inventory &&
                (rewards.Length == 1 || rewards[0].Plan!.After == rewards[1].Plan!.Before);
            if (contiguous)
            {
                var combined = new InventoryPlan(before, after, "dungeon_card_reward");
                var receipt = new InventoryCommitReceipt(snapshot.Character, snapshot.Generation, snapshot.SelectionEpoch)
                {
                    Phase = snapshot.Phase,
                    DungeonIdentity = snapshot.DungeonIdentity,
                    PreviousQuests = rewards.Select(item => item.Receipt!.PreviousQuests).FirstOrDefault(previous => previous is not null),
                    PreviousSkillSwitchInventory = rewards[0].Receipt!.PreviousSkillSwitchInventory
                };
                await projection.RefreshAsync(context, new(true, 0, combined) { Receipt = receipt });
                if (!combined.ChangedCurrencies.Contains(CurrencyKind.Gold) &&
                    rewards.Any(item => item.Plan!.ChangedCurrencies.Contains(CurrencyKind.Gold)))
                {
                    var gold = new InventorySlot(InventoryListType.Main, ItemSlotBoundService.CurrencySlot(CurrencyKind.Gold)!.Value);
                    await context.Notify(NotiPacketType.UPDATE_ITEM_LIST,
                        InventoryPackets.Delta(after, gold.List, [gold], index: snapshot.Index), "dungeon_card_gold_sync", Continue);
                }
            }
            else
            {
                // 期间执行了其他资产业务：不重放旧差量，只按翻牌确实触及的资产刷新当前绝对值。
                foreach (var reward in rewards)
                    await projection.ResynchronizeCommittedAsync(context, snapshot, reward.Receipt!, reward.Plan!);
            }
        }
        if (batch.Any(item => item.MailId is not null)) context.Session.NotifyMailbox(snapshot.Character.Id);
        if (batch.LastOrDefault(item => item.PaidCardMission) is { } paid)
        {
            DfoServer.Game.Session.BattlePassMissionSessionState? state;
            try { state = context.Session.ReadBattlePassMissionState((paid.Receipt.BattlePassMissionClock ?? TimeProvider.System).GetUtcNow()); }
            catch (System.Data.Common.DbException error)
            {
                throw new IOException("Committed paid card mission publication failed", error);
            }
            if (state is { State.Active: true })
                await context.Notify(NotiPacketType.BATTLE_PASS_INFO_MISSION, state.State.ToPayload(), "battle_pass_golden_paid_card",
                    () => Continue() && context.Session.CanPublishInventory(state.Receipt));
        }
        if (batch.Any(item => item.RunHope) && hopeCompletion is not null)
            await hopeCompletion.CompleteHopeAfterCardAsync(context);
    }

    async Task StopAsync()
    {
        if (cancellation is not null)
        {
            await cancellation.CancelAsync();
            await pending;
            cancellation.Dispose();
            cancellation = null;
        }
        lock (deliveryGate) selectionWindow = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
