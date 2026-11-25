using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Dungeons;
using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Game.Dungeons;

internal sealed record PartyDungeonReservation(AccountOwners.Lease Owner, Character Expected,
    uint NextObjectKey, DungeonEntryCharge Charge, PartyDungeonIncount? Incount = null)
{
    public EvildomWarSeatEntry? EvildomWar { get; init; }
    // 仅原漩涡Run签发；writer及SQL在实例锁外，最后COMMIT才进入目标身份的原子边界。
    public Action<Guid, DfoServer.Game.Raids.FiendwarDungeonTarget, Action>? FiendwarCommit { get; init; }
    public DfoServer.Game.Raids.FiendwarDungeonTarget? FiendwarTarget { get; init; }
}
internal sealed record PartyDungeonIncount(int Dungeon, DungeonIncountPeriod Period, DungeonIncountRow? Row,
    ImmutableArray<AccountIncountCharge> Account, bool Increment);
internal sealed record PartyDungeonEntryCommit(Character Character, ImmutableArray<DungeonEnterCount> EnterCounts)
{
    public ImmutableArray<DfoServer.Game.Guild.GuildDungeonMembership> GuildMemberships { get; init; } = [];
    public long EnteredAt { get; init; }
}
internal sealed record PartyDungeonExitReservation(AccountOwners.Lease Owner, Character Expected, Location Position, InventoryPlan? Inventory)
{
    public PartyHopeExit? Hope { get; init; }
    public Location? ReturnPosition { get; init; }
    public bool Changed => Position != Expected.Position || ReturnPosition is { } back && back != Expected.Return || Inventory is not null || Hope is not null;
}
internal sealed record PartyHopeExit(OperationHopeCatalog Catalog, ActiveMainQuest Acceptance);
internal enum PartyDungeonExitKind { SelectionReturn, ResultReturn, ResultSelection, HellSelection, EvildomWarRetreat, FiendwarKeyRecovery, FiendwarDefeat }

// 全员入场费用和尝试号必须在同一事务提交，不能由协调器依次调用单人提交。
internal interface IPartyDungeonStore
{
    PartyDungeonEntryCommit[] CommitPartyDungeonEntry(IReadOnlyList<PartyDungeonReservation> reservations);
    Character[] CommitPartyDungeonExit(IReadOnlyList<PartyDungeonExitReservation> reservations);
    Character[]? TryCommitPartyDungeonRecoveryExit(IReadOnlyList<PartyDungeonExitReservation> reservations, out string? failureReason)
    {
        failureReason = null;
        return CommitPartyDungeonExit(reservations);
    }
}
