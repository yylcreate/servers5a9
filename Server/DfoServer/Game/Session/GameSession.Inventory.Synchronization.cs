using DfoServer.Game.Inventory.Models;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    public InventoryCommitReceipt? ReadInventoryForSynchronization() => owner.Execute(() =>
        Ready && Selected is { } character ? InventoryReceipt(character) : null);

    // 整批已按严格receipt准入；后续同角色提交不能截断旧快照，换角/场景仍使其失效。
    internal bool CanContinueInventorySynchronization(InventoryCommitReceipt receipt) => owner.Execute(() =>
        Ready && receipt.Generation == owner.Generation && SelectionEpoch == receipt.SelectionEpoch &&
        Selected?.Id == receipt.Character.Id && Phase == receipt.Phase &&
        formalDungeon?.Run.Snapshot.Identity == receipt.DungeonIdentity);
}
