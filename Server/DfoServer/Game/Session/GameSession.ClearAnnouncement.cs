using DfoServer.Game.Dungeons;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    // 专用调用方已核对各玩法的持久终局回执；这里只领取原Run的一次展示资格，不保存平行实例表。
    internal bool TryClaimDungeonClearAnnouncement(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (!Ready || Phase != SessionPhase.Settlement || receipt.Generation != owner.Generation ||
            receipt.SelectionEpoch != SelectionEpoch || Selected?.Id != receipt.Character.Id ||
            formalDungeon is not { ClearAnnouncementClaimed: false } dungeon ||
            dungeon.Run.Snapshot.Identity != receipt.Snapshot.Identity) return false;
        dungeon.ClearAnnouncementClaimed = true;
        return true;
    });
}
