namespace DfoServer.Game.Raids;

internal sealed partial class AntonRaidBattle
{
    readonly Dictionary<ushort, byte> fiendwarRewardCards = [];
    bool fiendwarMovieElapsed;

    // 客户端电影回调丢失时，按资源演出期限开放牌面；不补造任何成员的659确认。
    TimeSpan? FiendwarMovieRemainingLocked()
    {
        if (!HasFiendwarMovieBarrierLocked() || current.State != AntonRaidBattleState.Reward ||
            current.ClockFaulted || LukeMovieBarrierReadyLocked()) return null;
        return FiendwarMovieDeadlineRemainingLocked();
    }

    TimeSpan FiendwarMovieDeadlineRemainingLocked() => RewardMovieRemainingLocked(0);

    // 已选卡位和离线成员沿原事务交付，在线尚未选牌的成员仍可在选牌期限内操作。
    bool CanDeliverFiendwarRewardAfterMovieLocked(RaidPhaseEligibility eligibility) =>
        eligibility.Eligible && eligibility.Offers.Any(offer => !rewards.Contains((eligibility.Character, eligibility.Phase, offer.Kind))) &&
        (fiendwarRewardCards.ContainsKey(eligibility.Character) ||
            !members.Keys.Any(actor => actor.Character == eligibility.Character && actor.IsCurrent));

    bool ExpireFiendwarMovieLocked()
    {
        if (FiendwarMovieRemainingLocked() != TimeSpan.Zero) return false;
        fiendwarMovieElapsed = true;
        current = current with { Revision = checked(current.Revision + 1) };
        _ = AdvanceAfterRewards(Instance, current.Revision);
        return true;
    }

    // 只给正式完成事务已密封Present集合的漩涡创建演出义务；无资格不是失败或空奖励。
    bool HasFiendwarMovieBarrierLocked() => Kind == RaidKind.Fiendwar && lukeCompletion is not null &&
        lukeSettlements.ContainsKey(current.Phase) && lukePhaseCommits.ContainsKey(current.Phase);

    internal bool FiendwarRewardExpired
    { get { lock (gate) return Kind == RaidKind.Fiendwar && LukeRewardRemainingLocked() == TimeSpan.Zero; } }

    internal byte AutomaticFiendwarCard(ushort character, byte frozen)
    { lock (gate) return Kind == RaidKind.Fiendwar ? fiendwarRewardCards.GetValueOrDefault(character, frozen) : frozen; }

    internal bool CanConfirmFiendwarMovie(RaidActor actor, AntonRaidBattleView view)
    {
        lock (gate) return HasFiendwarMovieBarrierLocked() && actor.IsCurrent && members.ContainsKey(actor) &&
            ReferenceEquals(current, view) && view.State == AntonRaidBattleState.Reward &&
            !view.ClockFaulted && !view.PhaseExpired &&
            lukeSettlements[view.Phase].Members.Any(member => member.Character == actor.Character && member.Present) &&
            !lukeMovieDeparted.Contains((view.Phase, actor.Character));
    }

    internal bool CompleteFiendwarMovie(RaidActor actor, AntonRaidBattleView view)
    {
        lock (gate)
        {
            if (!CanConfirmFiendwarMovie(actor, view) || !lukeMovieCompleted.Add((view.Phase, actor.Character))) return false;
            if (LukeMovieBarrierReadyLocked()) _ = AdvanceAfterRewards(Instance, current.Revision);
            return true;
        }
    }

    internal bool FiendwarMovieCardsReady(AntonRaidBattleView view, RaidActor? actor = null)
    {
        lock (gate) return HasFiendwarMovieBarrierLocked() && ReferenceEquals(current, view) &&
            view.State == AntonRaidBattleState.Reward && !view.ClockFaulted && !view.PhaseExpired &&
            (actor is null ? LukeMovieBarrierReadyLocked() : actor.IsCurrent && members.ContainsKey(actor) &&
                (fiendwarMovieElapsed || lukeMovieCompleted.Contains((view.Phase, actor.Character))));
    }
}
