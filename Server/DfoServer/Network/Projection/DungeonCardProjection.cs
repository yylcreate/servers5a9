using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection.Inventory;

namespace DfoServer.Network.Projection;

// 每个连接最多一个翻牌计时任务；重复70不重置时钟，断线取消并等待收尾。
internal sealed class DungeonCardProjection(GameConnectionContext context, ServerLog log,
    InventoryProjection? inventory = null, PartyDungeonService? partyDungeons = null,
    QuestCompletionHandler? hopeCompletion = null, Func<Exception,bool>? isBusy = null) : IAsyncDisposable
{
    CancellationTokenSource? cancellation;
    Task pending = Task.CompletedTask;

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

    public async Task StartAsync(FormalDungeonReceipt receipt)
    {
        if (!(receipt.Entry.IsTournament ? context.Session.ScheduleTournamentCard(receipt) : context.Session.ScheduleFormalDungeonCard(receipt))) return;
        await StopAsync();
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
        pending = RevealAsync(receipt, cancellation.Token);
    }

    async Task RevealAsync(FormalDungeonReceipt expected, CancellationToken stop)
    {
        try
        {
            // df_game_r 的大会选牌定时器47同样为4秒；复用连接取消与收尾，不另建计时任务。
            await Task.Delay(TimeSpan.FromSeconds(4), stop);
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
                        FormalFreeCardResult? result = null;
                        try { result = context.Session.RevealFormalDungeonCard(expected); }
                        catch (Exception error) when (attempt < 24 && isBusy?.Invoke(error) == true)
                        {
                            retryReveal = true;
                            log.Write("formal_card_reveal_busy", new { Connection = context.Id, expected.Snapshot.Identity, Attempt = attempt + 1 });
                        }
                        if (!retryReveal)
                        {
                            if (result is null) return;
                            var receipt = result.Receipt;
                            var view = context.Session.FormalCardState(receipt) ?? throw new InvalidOperationException("自动翻牌展示已失效");
                            var instance = context.Session.PartyDungeon;
                            var snapshot = instance?.RecordCard(context.Session, view);
                            await PublishSelectionAsync(context, receipt, view, snapshot, "formal_free_card_auto_reveal");
                            if (instance is not null && snapshot is not null)
                                partyDungeons?.PublishSettlementCard(instance, context.Session, snapshot);
                            if (result.Inventory is { } changed)
                                await (inventory ?? throw new InvalidOperationException("自动翻牌缺少库存投影")).RefreshAsync(context, changed);
                            if (result.MailId is not null) context.Session.NotifyMailbox(receipt.Character.Id);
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
            log.Write(expected.Entry.IsTournament ? "formal_tournament_reward_failed" : "formal_free_card_failed",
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

    async Task StopAsync()
    {
        if (cancellation is null) return;
        await cancellation.CancelAsync();
        await pending;
        cancellation.Dispose();
        cancellation = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
