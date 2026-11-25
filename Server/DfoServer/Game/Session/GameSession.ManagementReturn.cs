namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    public Func<Func<bool>, Task<bool>>? ReturnToSelectionGuardedRequested { private get; set; }

    public Task<bool> ReturnToSelectionForManagementAsync(string name, ushort characterId, long epoch)
    {
        bool Current() => owner.Execute(() => SelectionEpoch == epoch && Selected is { } selected && selected.Id == characterId &&
            string.Equals(selected.Name, name, StringComparison.OrdinalIgnoreCase));
        return ReturnToSelectionGuardedRequested is { } callback ? callback(Current) : Task.FromResult(false);
    }
}
