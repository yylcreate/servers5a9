using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.GameWorld.Guilds;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    GuildHallWaitClock? guildHallWait;
    long guildHallWaitDay;
    long guildHallWaitStartedUnix;
    int guildHallWaitConsumed;
    bool guildHallWaitCapped;
    long guildHallWaitNextDeadlineUnix;
    uint? guildHallWaitPublishedDeadline;

    public Action<GuildHallWaitDeadlineNotice>? GuildHallWaitDeadlineArrived { get; set; }

    void ResetGuildHallWaitClock(bool clearPublishedDeadline)
    {
        guildHallWait = null;
        guildHallWaitDay = 0;
        guildHallWaitStartedUnix = 0;
        guildHallWaitConsumed = 0;
        guildHallWaitCapped = false;
        guildHallWaitNextDeadlineUnix = 0;
        if (clearPublishedDeadline) guildHallWaitPublishedDeadline = null;
    }

    // 私有setter只失效本会话计时，不访问存储、网络或其他账号锁。
    void InvalidateGuildHallWait(Character? before, Character? after)
    {
        if (before?.Id != after?.Id)
        {
            ResetGuildHallWaitClock(clearPublishedDeadline: true);
            return;
        }
        if (before?.Guild?.Id != after?.Guild?.Id ||
            before?.Position != after?.Position &&
            (before is null || after is null ||
             towns.IsGuildHall(before.Position, completed) != towns.IsGuildHall(after.Position, completed)))
            ResetGuildHallWaitClock(clearPublishedDeadline: false);
    }

    bool TryEnsureGuildHallWait(IGuildHallWaitStore store, GuildHallWaitCatalog rules, TimeProvider time,
        out GuildManagementIdentity? actor, out ushort characterId, out long epoch)
    {
        actor = null;
        characterId = Selected?.Id ?? 0;
        epoch = SelectionEpoch;
        if (!Ready || Phase != SessionPhase.Town || Selected is not { Guild.Id: > 0 } character ||
            !towns.IsGuildHall(character.Position, completed) || CaptureGuildManagement() is not { } captured)
        {
            ResetGuildHallWaitClock(clearPublishedDeadline: false);
            return false;
        }
        actor = captured;
        long now = time.GetUtcNow().ToUnixTimeSeconds();
        long today = GuildAttendanceDay.Start(now);
        if (guildHallWait is not null && guildHallWaitDay != today)
        {
            guildHallWaitDay = today;
            guildHallWaitStartedUnix = now;
            guildHallWaitConsumed = 0;
            guildHallWaitCapped = false;
            guildHallWaitNextDeadlineUnix = checked(now + rules.IntervalSeconds);
        }
        if (guildHallWait is null)
        {
            var membership = store.ReadGuildHallWaitMembership(captured);
            if (membership is null || membership.GuildId != character.Guild.Id)
            {
                ResetGuildHallWaitClock(clearPublishedDeadline: false);
                return false;
            }
            int dailyPoints = store.ReadGuildHallWaitDailyPoints(captured, today);
            guildHallWait = new(membership, time);
            guildHallWaitDay = today;
            guildHallWaitStartedUnix = now;
            guildHallWaitConsumed = 0;
            guildHallWaitCapped = dailyPoints >= rules.DailyMaximum;
            guildHallWaitNextDeadlineUnix = guildHallWaitCapped ? 0L : checked(now + rules.IntervalSeconds);
        }
        return true;
    }

    GuildHallWaitDeadlineNotice? TakeGuildHallWaitDeadlineIfChanged(ushort characterId, long epoch)
    {
        if (characterId == 0) return null;
        if (guildHallWait is null)
        {
            if (guildHallWaitPublishedDeadline is > 0)
            {
                guildHallWaitPublishedDeadline = 0u;
                return new(characterId, epoch, 0u);
            }
            return null;
        }
        uint desired = guildHallWaitCapped ? 0u : checked((uint)Math.Clamp(guildHallWaitNextDeadlineUnix, 1L, uint.MaxValue));
        if (guildHallWaitPublishedDeadline == desired) return null;
        guildHallWaitPublishedDeadline = desired;
        return new(characterId, epoch, desired);
    }

    public GuildHallWaitDeadlineNotice? SyncGuildHallWaitDeadline(IGuildHallWaitStore store, GuildHallWaitCatalog rules, TimeProvider time)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!Ready || Phase != SessionPhase.Town || Selected is not { } character) return null;
                _ = TryEnsureGuildHallWait(store, rules, time, out _, out _, out _);
                return TakeGuildHallWaitDeadlineIfChanged(character.Id, SelectionEpoch);
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    public GuildContributionCommit? TickGuildHallWait(IGuildHallWaitStore store, GuildHallWaitCatalog rules, TimeProvider time) =>
        TickGuildHallWait(store, rules, time, out _);

    public GuildContributionCommit? TickGuildHallWait(IGuildHallWaitStore store, GuildHallWaitCatalog rules, TimeProvider time,
        out GuildHallWaitDeadlineNotice? notice)
    {
        GuildHallWaitDeadlineNotice? pendingNotice = null;
        try
        {
            var commit = owner.Execute(() =>
            {
                if (!TryEnsureGuildHallWait(store, rules, time, out var actor, out ushort characterId, out long epoch))
                {
                    pendingNotice = Ready && Phase == SessionPhase.Town ? TakeGuildHallWaitDeadlineIfChanged(characterId, epoch) : null;
                    return null;
                }
                if (guildHallWaitCapped)
                {
                    pendingNotice = TakeGuildHallWaitDeadlineIfChanged(characterId, epoch);
                    return null;
                }
                var credit = guildHallWait!.Prepare(rules);
                if (credit is null)
                {
                    pendingNotice = TakeGuildHallWaitDeadlineIfChanged(characterId, epoch);
                    return null;
                }
                long now = time.GetUtcNow().ToUnixTimeSeconds();
                var result = store.CreditGuildHallWait(actor!, credit, rules, now);
                if (!result.MembershipCurrent)
                {
                    ResetGuildHallWaitClock(clearPublishedDeadline: false);
                }
                else
                {
                    guildHallWait.Complete(credit, result, rules);
                    if (result.DailyPoints >= rules.DailyMaximum)
                    {
                        guildHallWaitCapped = true;
                        guildHallWaitNextDeadlineUnix = 0;
                    }
                    else if (result.Contribution is { Success: true, Points: > 0 })
                    {
                        guildHallWaitCapped = false;
                        guildHallWaitConsumed += credit.Periods;
                        guildHallWaitNextDeadlineUnix = Math.Max(now + 1L,
                            checked(guildHallWaitStartedUnix + (guildHallWaitConsumed + 1L) * rules.IntervalSeconds));
                    }
                }
                pendingNotice = TakeGuildHallWaitDeadlineIfChanged(characterId, epoch);
                return result.Contribution;
            });
            notice = pendingNotice;
            return commit;
        }
        catch (InvalidOperationException) when (!owner.IsCurrent)
        {
            notice = null;
            return null;
        }
    }
}
