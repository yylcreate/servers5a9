using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    public DazzlementTowerNotice? CaptureDazzlementTower(bool onlyForSelection = false, DazzlementTowerCatalog? catalog = null) => owner.Execute(() =>
    {
        if (Selected is not { } character) return null;
        if (onlyForSelection && (!towns.Areas.TryGetValue((character.Position.Town, character.Position.Area), out var area) ||
            area.DungeonWorldMap is not { } world || !towns.DungeonMaps.TryGetValue(world, out var map) ||
            !map.Options.Any(option => option.DungeonId == 7601))) return null;
        var period = DazzlementTowerAdmission.At(IncountNow());
        var (state, progress) = repository.LoadDazzlementTowerSnapshot(owner, character.Id);
        if (state.Week > period.Week) return null;
        var effectiveCatalog = catalog;
        var view = effectiveCatalog is not null
            ? progress.ToView(period, effectiveCatalog, state.UsedToday(character.Id, period))
            : ToDefaultDazzlementView(progress, period, state.UsedToday(character.Id, period));
        return new DazzlementTowerNotice(owner.Generation, SelectionEpoch, character,
            new(period, state.Week == period.Week ? state.Bindings : []), view);
    });

    static DazzlementProgressView ToDefaultDazzlementView(DazzlementTowerProgress progress, DazzlementTowerAdmission period, byte usedToday)
    {
        var effective = progress.ForPeriod(period.Week);
        bool hasUnclaimedWeekly = effective.Week < period.Week && effective.HasUnclaimedUnlockedReward;
        var slotViews = ImmutableArray.CreateBuilder<DazzlementSelectSlotView>(DazzlementTowerCatalog.SelectSlotCount);
        slotViews.Add(new(
            Claimed: effective.BasicRewardClaimed,
            Unlocked: effective.BasicRewardCount > 0,
            ItemId: effective.BasicRewardCount > 0 ? 10307465 : 0,
            ItemCount: effective.BasicRewardCount));
        foreach (var slot in effective.Slots)
            slotViews.Add(new(slot.Claimed, slot.Unlocked, slot.ItemId, slot.ItemCount));
        return new(
            ClearedFloors: effective.ClearedFloors,
            AllCleared: effective.ClearedFloors >= 7,
            UsedToday: usedToday,
            HasUnclaimedWeeklySettlement: hasUnclaimedWeekly,
            Slots: slotViews.MoveToImmutable(),
            Stash: effective.Stash);
    }

    public bool CanPublishDazzlementTower(DazzlementTowerNotice notice) => owner.Execute(() =>
        owner.Generation == notice.Generation && SelectionEpoch == notice.Epoch && ReferenceEquals(Selected, notice.Character) &&
        notice.Binding.Period == DazzlementTowerAdmission.At(IncountNow()));

    public DazzlementClaimResult? ClaimDazzlementTowerRewards(
        DazzlementTowerCatalog catalog,
        IReadOnlyList<DazzlementRewardSelection> selections,
        ItemCatalog items,
        GoldLimitCatalog goldLimits,
        EpicPieceCatalog pieces,
        out long generation,
        out long epoch,
        out Character? before)
    {
        long capturedGeneration = 0;
        long capturedEpoch = 0;
        Character? capturedBefore = null;
        var result = owner.Execute(() =>
        {
            // 选图界面仍是 MapSelect。客户端在世界地图上领上周奖励，不能只允许城镇相位。
            if (!Ready || formalDungeon is not null || Selected is not { } expected ||
                Phase is not (SessionPhase.Town or SessionPhase.MapSelect)) return null;
            capturedGeneration = owner.Generation;
            capturedEpoch = SelectionEpoch;
            capturedBefore = expected;
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var period = DazzlementTowerAdmission.At(IncountNow());
            var claim = repository.ClaimDazzlementTowerRewards(
                owner, expected, period, catalog, selections, items, goldLimits, pieces, now);
            if (claim.Accepted && !ReferenceEquals(claim.Character, expected))
                Selected = claim.Character;
            return claim;
        });
        generation = capturedGeneration;
        epoch = capturedEpoch;
        before = capturedBefore;
        return result;
    }
}
