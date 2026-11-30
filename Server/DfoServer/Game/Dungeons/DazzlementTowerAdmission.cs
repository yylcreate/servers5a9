using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal sealed record DazzlementTowerBinding(int Slot, ushort? CharacterId, int LastEntryDay, string Name = "", byte Job = 0);
internal sealed record DazzlementTowerBindingNotice(DazzlementTowerAdmission Period, ImmutableArray<DazzlementTowerBinding> Bindings);
internal sealed record DazzlementTowerNotice(long Generation, long Epoch, Character Character,
    DazzlementTowerBindingNotice Binding, DazzlementProgressView Progress)
{
    public byte UsedToday => Progress.UsedToday;
}

internal sealed record DazzlementTowerState(int Week, ImmutableArray<DazzlementTowerBinding> Bindings)
{
    // 国服2019-05规格：每账号每服务器每周最多绑定5个角色，每角色每天入场一次。
    public const int CharacterLimit = 5;

    public byte UsedToday(ushort character, DazzlementTowerAdmission period) =>
        Week == period.Week && Bindings.Any(row => row.CharacterId == character && row.LastEntryDay >= period.Day) ? (byte)1 : (byte)0;

    public string? Rejection(ushort character, DazzlementTowerAdmission admission)
    {
        if (Week > admission.Week) return "dazzlement-period-rollback";
        if (Week != admission.Week) return null;
        var bound = Bindings.SingleOrDefault(row => row.CharacterId == character);
        if (bound is not null)
            return bound.LastEntryDay >= admission.Day ? "dazzlement-daily-entry-exhausted" : null;
        return Bindings.Length >= CharacterLimit ? "dazzlement-weekly-bindings-exhausted" : null;
    }
}

internal sealed record DazzlementTowerAdmission(int Week, int Day)
{
    public static DazzlementTowerAdmission At(DateTimeOffset now) =>
        new(WeeklyDungeonPolicy.WeekKey(now), ShopPurchaseCount.Today(now));
}

internal sealed record DazzlementStashEntry(int ItemId, int Count)
{
    public bool IsEmpty => ItemId <= 0 || Count <= 0;
    public static DazzlementStashEntry Empty { get; } = new(-1, 0);
}

internal sealed record DazzlementSelectSlot(bool Unlocked, bool Claimed, int ItemId, int ItemCount);

internal sealed record DazzlementSelectSlotView(bool Claimed, bool Unlocked, int ItemId, int ItemCount);

internal sealed record DazzlementProgressView(
    int ClearedFloors,
    bool AllCleared,
    byte UsedToday,
    bool HasUnclaimedWeeklySettlement,
    ImmutableArray<DazzlementSelectSlotView> Slots,
    ImmutableArray<DazzlementStashEntry> Stash);

internal sealed record DazzlementFloorClear(
    DazzlementTowerAdmission Admission,
    int DungeonId,
    int Grade,
    byte ClearedFloor,
    int BasicRewardCount,
    int? UnlockedSlot,
    ImmutableArray<(int ItemId, int Count)> StashDrops,
    ImmutableArray<(int ItemId, int Count)> DisplayItems,
    DazzlementTowerProgress Before,
    DazzlementTowerProgress After)
{
    public bool Equals(DazzlementFloorClear? other) => other is not null &&
        Admission == other.Admission &&
        DungeonId == other.DungeonId &&
        Grade == other.Grade &&
        ClearedFloor == other.ClearedFloor &&
        BasicRewardCount == other.BasicRewardCount &&
        UnlockedSlot == other.UnlockedSlot &&
        StashDrops.AsSpan().SequenceEqual(other.StashDrops.AsSpan()) &&
        DisplayItems.AsSpan().SequenceEqual(other.DisplayItems.AsSpan()) &&
        Before == other.Before &&
        After == other.After;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Admission);
        hash.Add(DungeonId);
        hash.Add(Grade);
        hash.Add(ClearedFloor);
        hash.Add(BasicRewardCount);
        hash.Add(UnlockedSlot);
        foreach (var item in StashDrops) hash.Add(item);
        foreach (var item in DisplayItems) hash.Add(item);
        hash.Add(Before);
        hash.Add(After);
        return hash.ToHashCode();
    }
}

internal readonly record struct DazzlementRewardSelection(int StashSlotIndex, int ItemId);

internal sealed record DazzlementClaimResult(
    bool Accepted,
    ushort Error,
    Character Character,
    InventoryPlan? Inventory,
    DazzlementTowerProgress Progress,
    ImmutableArray<int> ClaimedSlots);

internal sealed record DazzlementTowerProgress(
    int Week,
    byte ClearedFloors,
    int BasicRewardCount,
    bool BasicRewardClaimed,
    ImmutableArray<DazzlementSelectSlot> Slots,
    ImmutableArray<DazzlementStashEntry> Stash)
{
    public const int SelectableSlotCount = 3;

    public bool Equals(DazzlementTowerProgress? other) => other is not null &&
        Week == other.Week &&
        ClearedFloors == other.ClearedFloors &&
        BasicRewardCount == other.BasicRewardCount &&
        BasicRewardClaimed == other.BasicRewardClaimed &&
        (Slots.IsDefault ? other.Slots.IsDefault : !other.Slots.IsDefault && Slots.AsSpan().SequenceEqual(other.Slots.AsSpan())) &&
        (Stash.IsDefault ? other.Stash.IsDefault : !other.Stash.IsDefault && Stash.AsSpan().SequenceEqual(other.Stash.AsSpan()));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Week);
        hash.Add(ClearedFloors);
        hash.Add(BasicRewardCount);
        hash.Add(BasicRewardClaimed);
        if (!Slots.IsDefault) foreach (var slot in Slots) hash.Add(slot);
        if (!Stash.IsDefault) foreach (var entry in Stash) hash.Add(entry);
        return hash.ToHashCode();
    }

    public static ImmutableArray<DazzlementSelectSlot> EmptySlots { get; } =
        [new(false, false, 0, 0), new(false, false, 0, 0), new(false, false, 0, 0)];

    public static DazzlementTowerProgress Initial(int week) =>
        new(week, 0, 0, false, EmptySlots, []);

    public bool HasAnyUnlockedReward => BasicRewardCount > 0 || Slots.Any(slot => slot.Unlocked);

    public bool HasUnclaimedUnlockedReward =>
        (BasicRewardCount > 0 && !BasicRewardClaimed) ||
        Slots.Any(slot => slot.Unlocked && !slot.Claimed);

    public DazzlementTowerProgress Normalized()
    {
        var normalizedSlots = Slots.IsDefault || Slots.Length != SelectableSlotCount
            ? EmptySlots
            : Slots;
        var normalizedStash = Stash.IsDefault ? [] : Stash;
        return this with { Slots = normalizedSlots, Stash = normalizedStash };
    }

    public DazzlementTowerProgress ForPeriod(int currentWeek)
    {
        var current = Normalized();
        if (current.Week == 0) return Initial(currentWeek);
        if (current.Week == currentWeek) return current;
        if (current.Week < currentWeek)
            return current.HasUnclaimedUnlockedReward ? current : Initial(currentWeek);
        return current;
    }

    public string? EntryRejection(DazzlementTowerAdmission period, DazzlementTowerCatalog catalog)
    {
        var current = Normalized();
        if (current.Week > period.Week) return "dazzlement-period-rollback";
        var effective = current.ForPeriod(period.Week);
        if (effective.Week < period.Week && effective.HasUnclaimedUnlockedReward)
            return "dazzlement-unclaimed-weekly-reward";
        if (effective.ClearedFloors >= catalog.MaxLayer)
            return "dazzlement-weekly-floors-cleared";
        return null;
    }

    public DazzlementTowerProgress AdvanceFloor(
        DazzlementTowerCatalog catalog,
        int basicCount,
        IReadOnlyList<(int ItemId, int Count)> drops,
        out int? unlockedSlot)
    {
        var current = Normalized();
        if (current.ClearedFloors >= catalog.MaxLayer)
            throw new InvalidOperationException("本周眩惑之塔层数已达上限");
        if (basicCount <= 0)
            throw new InvalidDataException("眩惑之塔基础奖励数量须为正整数");
        byte nextFloor = checked((byte)(current.ClearedFloors + 1));
        unlockedSlot = catalog.UnlockedSlotForFloor(nextFloor);
        var slots = current.Slots.ToBuilder();
        if (unlockedSlot is { } slotIndex)
        {
            var existing = slots[slotIndex - 1];
            slots[slotIndex - 1] = existing with { Unlocked = true };
        }
        var stash = current.Stash.ToBuilder();
        foreach (var (itemId, count) in drops)
        {
            if (itemId <= 0 || count <= 0)
                throw new InvalidDataException("眩惑之塔储物箱掉落物品非法");
            stash.Add(new(itemId, count));
        }
        return current with
        {
            ClearedFloors = nextFloor,
            BasicRewardCount = checked(current.BasicRewardCount + basicCount),
            Slots = slots.ToImmutable(),
            Stash = stash.ToImmutable()
        };
    }

    public DazzlementProgressView ToView(DazzlementTowerAdmission period, DazzlementTowerCatalog catalog, byte usedToday)
    {
        var effective = ForPeriod(period.Week);
        bool hasUnclaimedWeekly = effective.Week < period.Week && effective.HasUnclaimedUnlockedReward;
        var slotViews = ImmutableArray.CreateBuilder<DazzlementSelectSlotView>(DazzlementTowerCatalog.SelectSlotCount);
        slotViews.Add(new(
            Claimed: effective.BasicRewardClaimed,
            Unlocked: effective.BasicRewardCount > 0,
            ItemId: effective.BasicRewardCount > 0 ? catalog.BasicRewardItemId : 0,
            ItemCount: effective.BasicRewardCount));
        foreach (var slot in effective.Slots)
            slotViews.Add(new(slot.Claimed, slot.Unlocked, slot.ItemId, slot.ItemCount));
        return new(
            ClearedFloors: effective.ClearedFloors,
            AllCleared: effective.ClearedFloors >= catalog.MaxLayer,
            UsedToday: usedToday,
            HasUnclaimedWeeklySettlement: hasUnclaimedWeekly,
            Slots: slotViews.MoveToImmutable(),
            Stash: effective.Stash);
    }

    public bool TryPlanClaim(
        DazzlementTowerAdmission period,
        DazzlementTowerCatalog catalog,
        IReadOnlyList<DazzlementRewardSelection> selections,
        out DazzlementTowerProgress after,
        out ImmutableArray<(int ItemId, int Count)> grants,
        out ImmutableArray<int> claimedSlots,
        out ushort error)
    {
        after = this;
        grants = [];
        claimedSlots = [];
        error = 19;

        var current = Normalized();
        if (current.Week > period.Week) return false;
        var effective = current.ForPeriod(period.Week);
        if (selections.Count != DazzlementTowerCatalog.SelectSlotCount) return false;

        bool canClaimNow = effective.Week < period.Week
            ? effective.HasUnclaimedUnlockedReward
            : effective.ClearedFloors >= catalog.MaxLayer && effective.HasUnclaimedUnlockedReward;
        if (!canClaimNow) return false;

        var grantBuilder = ImmutableArray.CreateBuilder<(int ItemId, int Count)>();
        var slotBuilder = ImmutableArray.CreateBuilder<int>();
        var usedStashSlots = new HashSet<int>();
        var nextSlots = effective.Slots.ToBuilder();
        var nextStash = effective.Stash.ToBuilder();
        bool nextBasicClaimed = effective.BasicRewardClaimed;

        // 先解析 1..3 号可选槽；领取 0 号基础奖励且未曾领取时，须同步选满所有已解锁且有库存可领的可选槽，
        // 避免只领 0 号基础奖励后锁死后续周结算重新领取。若旧档已单领 0 号但仍有未领可选槽，则允许补领可选槽。
        int selectedOptional = 0;
        for (int slotIndex = 1; slotIndex < DazzlementTowerCatalog.SelectSlotCount; slotIndex++)
        {
            var selection = selections[slotIndex];
            if (selection.StashSlotIndex == -1 && selection.ItemId == 0) continue;
            var slot = nextSlots[slotIndex - 1];
            if (!slot.Unlocked || slot.Claimed) return false;
            if (selection.StashSlotIndex < 0 || selection.StashSlotIndex >= nextStash.Count) return false;
            if (!usedStashSlots.Add(selection.StashSlotIndex)) return false;
            var stashItem = nextStash[selection.StashSlotIndex];
            if (stashItem.IsEmpty || stashItem.ItemId != selection.ItemId) return false;
            nextStash[selection.StashSlotIndex] = DazzlementStashEntry.Empty;
            nextSlots[slotIndex - 1] = new(true, true, stashItem.ItemId, stashItem.Count);
            grantBuilder.Add((stashItem.ItemId, stashItem.Count));
            slotBuilder.Add(slotIndex);
            selectedOptional++;
        }

        // 0 号位固定为眩惑邪念体基础堆叠奖励，客户端固定发送 stashSlotIndex = -1。
        var basic = selections[0];
        if (basic.StashSlotIndex != -1) return false;
        if (basic.ItemId != 0)
        {
            if (basic.ItemId != catalog.BasicRewardItemId || effective.BasicRewardCount <= 0)
                return false;
            int requiredOptional = Math.Min(
                effective.Slots.Count(slot => slot.Unlocked && !slot.Claimed),
                effective.Stash.Count(entry => !entry.IsEmpty));
            if (selectedOptional < requiredOptional) return false;
            if (!effective.BasicRewardClaimed)
            {
                nextBasicClaimed = true;
                grantBuilder.Insert(0, (catalog.BasicRewardItemId, effective.BasicRewardCount));
                slotBuilder.Insert(0, 0);
            }
        }

        if (grantBuilder.Count == 0) return false;

        var updated = effective with
        {
            BasicRewardClaimed = nextBasicClaimed,
            Slots = nextSlots.ToImmutable(),
            Stash = nextStash.ToImmutable()
        };
        if (updated.Week < period.Week && !updated.HasUnclaimedUnlockedReward)
            updated = Initial(period.Week);

        after = updated;
        grants = grantBuilder.ToImmutable();
        claimedSlots = slotBuilder.ToImmutable();
        error = 0;
        return true;
    }
}
