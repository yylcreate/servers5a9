using DfoServer.Game.Session;
using DfoServer.Game.Strongway2019;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class Strongway2019ProfileProjection(IStrongway2019StatisticsStore store, int startDelaySeconds,
    IStrongway2019RewardStore? rewards = null, Strongway2019EventService? activity = null)
{
    internal Strongway2019StatisticsCommit? Commit(GameConnectionContext context, Strongway2019RewardPreparation expected) =>
        context.Session.CommitStrongway2019Statistics(expected, store);

    internal async Task InformationAsync(GameConnectionContext context, Func<bool>? canSend = null, bool refreshEvent = false)
    {
        await EventAsync(context, canSend, force: refreshEvent);
        if (context.Session.ChannelEntry?.Type != 55) return;
        var selected = context.Session.Selected;
        long epoch = context.Session.SelectionEpoch;
        var state = context.Session.ReadStrongway2019Statistics(store);
        if (selected is null || state is null) return;
        var account = rewards is null ? null : context.Session.ReadStrongway2019AccountRewards(rewards);
        bool Current() => context.Owner.IsCurrent && context.Session.SelectionEpoch == epoch &&
            ReferenceEquals(context.Session.Selected, selected) && (canSend?.Invoke() ?? true);
        var body = Strongway2019ProfilePackets.CharacterData(state, startDelaySeconds);
        var userBody = account is { } snapshot ? Strongway2019ProfilePackets.UserData(snapshot.Challenge, snapshot.Matching) : null;
        if (context.Stop.IsCancellationRequested) return;
        try
        {
            await context.Notify(NotiPacketType.DPL_E_CHARAC_DATA, body, "strongway_character_history", Current);
            if (userBody is not null && Current() && !context.Stop.IsCancellationRequested)
                await context.Notify(NotiPacketType.DPL_E_USER_DATA, userBody, "strongway_account_rewards", Current);
        }
        // 成绩和奖励提交不在此隔离范围内；单连接发送失败不阻止原比赛其余成员结算。
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
    internal bool NeedsEventRefresh(GameConnectionContext context) => activity is not null &&
        context.Strongway2019EventDisplay != (context.Session.SelectionEpoch, activity.Week);

    internal async Task EventAsync(GameConnectionContext context, Func<bool>? canSend = null, bool force = false)
    {
        if (activity is null || !force && !NeedsEventRefresh(context) || context.Session.UseStrongway2019Event(activity) is not { } use) return;
        bool Guard() => context.Session.CanPublishStrongway2019Event(use) && (canSend?.Invoke() ?? true);
        try
        {
            bool sent = await context.Sender.SendConfirmedAsync(0, (ushort)NotiPacketType.AGIT_WAR_SPEC_EVENT,
                Strongway2019EventPackets.State(use.State), "strongway_event_state", Guard);
            if (sent && Guard()) context.Strongway2019EventDisplay = (use.Epoch, use.State.Week);
        }
        // 一名成员发送失败不能打断原比赛其余成员的结算通知。
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}
