using DfoServer.Game.Characters;
using DfoServer.Game.Town;

namespace DfoServer.Game.Raids;

internal sealed record FiendwarAreaEncounter(RaidParty Raid, RaidParty Members, AntonRaidBattle Battle,
    int Source, int Dungeon, AreaRequest Request, FiendwarDungeonTarget Target);
internal sealed record FiendwarAreaTravelReservation(RaidActor Actor, Character Expected, TownTravelPlan Plan,
    long Generation, long Epoch, Func<FiendwarTransitionReceipt, Task<bool>> Publish,
    Action<FiendwarTransitionReceipt> Restore)
{
    internal Guid PendingId { get; init; }
}
// 只授权本次遇敌过渡的展示；不能作为真实城镇旅行或Selected提交回执。
internal sealed record FiendwarTransitionReceipt(AntonRaidBattle.FiendwarPending Pending, RaidActor Actor,
    Character Expected, Character Display, long Generation, long SelectionEpoch, bool Restoring = false);
internal sealed record FiendwarAreaTravelReceipt(RaidActor Actor, FiendwarTransitionReceipt Transition,
    Func<FiendwarTransitionReceipt, Task<bool>> Publish);

// 同一次原生36确认的全员位置只允许在一个事务中保存。
internal interface IFiendwarAreaTravelStore
{
    Character[] CommitFiendwarAreaTravel(IReadOnlyList<FiendwarAreaTravelReservation> reservations,
        Func<bool> current, Func<Action, Character[], bool> commit);
}
