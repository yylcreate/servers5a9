using DfoServer.Game.Strongway2019;

namespace DfoServer.Game.Session;

internal sealed record Strongway2019EventUse(long Epoch, ushort CharacterId, Strongway2019EventState State, uint MailId);

internal sealed partial class GameSession
{
    internal Strongway2019EventUse? UseStrongway2019Event(Strongway2019EventService service, byte? claim = null)
    {
        var capture = owner.Execute(() => Selected is not null && (claim is null || Ready && Phase == SessionPhase.Town)
            ? (Selected, SelectionEpoch) : default);
        if (capture.Selected is null) return null;
        var plan = claim is { } id ? service.Prepare(owner, id) : null;
        return owner.Execute<Strongway2019EventUse?>(() =>
        {
            if (claim is not null && (!Ready || Phase != SessionPhase.Town) ||
                !ReferenceEquals(Selected, capture.Selected) || SelectionEpoch != capture.SelectionEpoch) return null;
            var commit = plan is null ? null : service.Claim(owner, Selected, plan);
            return new(SelectionEpoch, Selected.Id, commit?.State ?? service.Read(owner), commit?.MailId ?? 0);
        });
    }
    internal bool CanPublishStrongway2019Event(Strongway2019EventUse use) => owner.IsCurrent && owner.Execute(() =>
        SelectionEpoch == use.Epoch && Selected?.Id == use.CharacterId);
}
