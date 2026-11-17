using DfoServer.Game.ImperialArena;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    public ImperialArenaChallengePreparation? PrepareImperialArenaChallenge(IImperialArenaChallengeStore store,
        ImperialArenaCatalog catalog, DateTimeOffset now) => owner.Execute(() =>
        Ready && Phase == SessionPhase.Town && ChannelEntry?.Type == 39 && Selected is { Level: >= 90 } selected &&
        !selected.IsPvpPrivate && !HasPendingTownQuestCommit && pendingRental is null
            ? new ImperialArenaChallengePreparation(selected, owner.Generation, SelectionEpoch,
                store.ReadImperialArenaChallenge(owner, catalog, ImperialArenaPeriod.At(now))) : null);

    public ImperialArenaChallengeCommit? CommitImperialArenaChallenge(IImperialArenaChallengeStore store, ImperialArenaCatalog catalog,
        ImperialArenaChallengeClaim claim) => owner.Execute(() =>
    {
        if (!CanPublishImperialArenaChallenge(claim) || ImperialArenaPeriod.At((timeProvider ?? TimeProvider.System).GetUtcNow()) != claim.Challenge.Period ||
            HasPendingTownQuestCommit || pendingRental is not null) return null;
        var commit = store.ClaimImperialArenaChallenge(owner, catalog, claim);
        commit = commit with { Delivery = InstallClearRewards(commit.Delivery is { } delivery ? [delivery] : [], commit.Duplicate) };
        return commit;
    });

    public bool CanPublishImperialArenaChallenge(ImperialArenaChallengeCommit commit) => owner.Execute(() =>
        Ready && Phase == SessionPhase.Town && ChannelEntry?.Type == 39 && owner.Generation == commit.Claim.Generation &&
        SelectionEpoch == commit.Claim.Epoch && ReferenceEquals(Selected, commit.Delivery?.Character ?? commit.Claim.Character));

    public bool CanPublishImperialArenaChallenge(ImperialArenaChallengeClaim claim) => owner.Execute(() =>
        Ready && Phase == SessionPhase.Town && ChannelEntry?.Type == 39 && owner.Generation == claim.Generation &&
        SelectionEpoch == claim.Epoch && ReferenceEquals(Selected, claim.Character));
}
