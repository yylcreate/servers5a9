using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Settings;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Strongway2019;

internal sealed record Strongway2019EventRow(byte Id, ushort Progress, bool Claimed);
internal sealed record Strongway2019EventState(int Week, long Revision, bool Active,
    ImmutableArray<Strongway2019EventRow> Rows);
internal sealed record Strongway2019EventPlan(DateTimeOffset At, Strongway2019EventState State, byte Id, InventoryItem Item);
internal sealed record Strongway2019EventCommit(Strongway2019EventState State, uint MailId);

internal interface IStrongway2019EventStore
{
    Strongway2019EventState ReadStrongway2019Event(AccountOwners.Lease owner, DateTimeOffset at);
    Strongway2019EventCommit ClaimStrongway2019Event(AccountOwners.Lease owner, Character expected,
        Strongway2019EventPlan plan);
}

internal sealed class Strongway2019EventService(IStrongway2019EventStore store, ItemCatalog items,
    GameDebugSettings settings, TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    internal int Week => Strongway2019RewardPeriod.At(clock.GetUtcNow()).Week;
    public static ushort Goal(byte id) => id switch { 0 => 1, 1 => 3, 2 or 3 => 5, 4 => 1, _ => 0 };
    public static int Reward(byte id) => id switch
    {
        0 or 1 => 490012735, 2 => 490012736, 3 or 4 => 490012737,
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };
    public Strongway2019EventState Read(AccountOwners.Lease owner) => store.ReadStrongway2019Event(owner, clock.GetUtcNow());
    public Strongway2019EventPlan? Prepare(AccountOwners.Lease owner, byte id)
    {
        if (id >= 5) return null;
        var now = clock.GetUtcNow();
        var state = store.ReadStrongway2019Event(owner, now);
        var row = state.Rows[id];
        if (!state.Active || row.Claimed || row.Progress < Goal(id)) return null;
        var template = items.Get(Reward(id));
        var core = InventoryRewardGrantService.Create(template, 1, now,
            shopExpiration: settings.IgnoreCashShopAbsoluteExpiration, ignoreUsablePeriod: settings.IgnoreCashShopUsablePeriod);
        if (core.IsExpired(now.ToUnixTimeSeconds())) return null;
        return new(now, state, id, InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Main, 0), core));
    }
    public Strongway2019EventCommit Claim(AccountOwners.Lease owner, Character expected, Strongway2019EventPlan plan) =>
        store.ClaimStrongway2019Event(owner, expected, plan with { At = clock.GetUtcNow() });
}
