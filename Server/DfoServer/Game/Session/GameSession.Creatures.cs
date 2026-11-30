using DfoServer.Game.Creatures;
using DfoServer.Game.Inventory.Models;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    sealed record CreatureFeedUse(ConsumableUseRequest Request, long SelectionEpoch, long Timestamp, int CoolTime, int CoolGroup);
    readonly Dictionary<int, CreatureFeedUse> creatureFeedUses = new();
    readonly Dictionary<ConsumableUseRequest, CreatureFeedUse> earlierCreatureFeedUses = new();
    sealed class CreatureClock(ushort characterId, long epoch, long uid, CreatureDetail detail, long timestamp, long frequency)
    {
        public Guid CycleId { get; } = Guid.NewGuid();
        public ushort CharacterId { get; } = characterId;
        public long Epoch { get; } = epoch;
        public long Uid { get; } = uid;
        public int BaseAmount { get; set; } = detail.Satiety * 36000 + detail.SatietyFraction;
        public long Timestamp { get; set; } = timestamp;
        public long DueTimestamp { get; set; } = checked(timestamp + 60 * frequency);
        public long Units { get; set; }
        public bool Fighting { get; set; }
        public int FoodRate { get; set; }
    }
    CreatureClock? creatureClock;

    public CreatureClockTicket? PrepareCreatureTick(CreatureService service)
    {
        var selected = owner.Execute(() => Ready ? Selected : null);
        var item = selected is null ? null : service.Equipped(selected, service.Clock.GetUtcNow().ToUnixTimeSeconds());
        bool itemGrowth = item is not null && service.Catalog.Get(item.Core.ItemId)?.UsesExperienceItems == true;
        int foodRate = selected is null ? 0 : service.FoodConsumptionRate(selected, service.Clock.GetUtcNow().ToUnixTimeSeconds());
        return owner.Execute(() =>
        {
            if (!Ready || Selected is null || !ReferenceEquals(Selected, selected)) return null;
            if (itemGrowth || item?.Creature is not { Mode: 0 } detail)
            {
                creatureClock = null;
                return (CreatureClockTicket?)null;
            }
            long now = service.Clock.GetTimestamp(), frequency = service.Clock.TimestampFrequency;
            if (creatureClock is not { } clock || clock.CharacterId != Selected.Id || clock.Epoch != SelectionEpoch || clock.Uid != item.Uid)
                creatureClock = clock = new(Selected.Id, SelectionEpoch, item.Uid, detail, now, frequency);
            int amount = detail.Satiety * 36000 + detail.SatietyFraction;
            if (amount != clock.BaseAmount)
            {
                clock.BaseAmount = amount;
                clock.Units = 0;
                clock.Timestamp = now;
            }
            long seconds = Math.Max(0, (long)service.Clock.GetElapsedTime(clock.Timestamp, now).TotalSeconds);
            if (seconds > 0)
            {
                long elapsed = Math.Min(seconds, 36000);
                clock.Units = Math.Clamp(clock.BaseAmount + clock.Units + (clock.Fighting ? -elapsed * 6 * (100L + clock.FoodRate) : elapsed * 100),
                    0, 3600000) - clock.BaseAmount;
                clock.Timestamp = seconds > 36000 ? now : checked(clock.Timestamp + seconds * frequency);
            }
            // 首次进图加载沿用城镇休息，过房加载沿用战斗；不在冻结的加载阶段写入角色资产。
            if (Phase != SessionPhase.Loading) clock.Fighting = Phase == SessionPhase.Dungeon && formalDungeon?.Entry.HasFreeCombatConsumption != true;
            clock.FoodRate = foodRate;
            bool revive = Phase == SessionPhase.Town && clock.BaseAmount + clock.Units < 36000;
            return new CreatureClockTicket(clock.CycleId, clock.CharacterId, clock.Epoch, clock.Uid, clock.DueTimestamp, clock.Units, revive);
        });
    }

    public InventoryResult SettleCreatureTick(CreatureClockTicket expected, CreatureService service, bool force = false)
    {
        var next = PrepareCreatureTick(service);
        if (next is null || next.CycleId != expected.CycleId || !force && !next.Revive && service.Clock.GetTimestamp() < next.DueTimestamp)
            return InventoryResult.Reject(123);
        bool Current() => creatureClock?.CycleId == next.CycleId && SelectionEpoch == next.SelectionEpoch &&
            Selected?.Id == next.CharacterId && Selected.Inventory.Find(CreatureRules.EquippedSlot)?.Uid == next.Uid;
        var result = PlanAndCommitInventory(character => service.ShiftSatiety(character, next.Units, next.Revive,
            service.Clock.GetUtcNow().ToUnixTimeSeconds()), 123, requireTown: false, allowSettlement: false, additionalGuard: Current);
        if (result.Accepted) owner.Execute(() =>
        {
            if (Current() && creatureClock is { } clock && Selected!.Inventory.Find(CreatureRules.EquippedSlot)?.Creature is { } detail)
            {
                clock.BaseAmount = detail.Satiety * 36000 + detail.SatietyFraction;
                clock.Units = 0;
                clock.DueTimestamp = checked(service.Clock.GetTimestamp() + 60 * service.Clock.TimestampFrequency);
            }
            return true;
        });
        return result;
    }

    public ConsumableUseResult FeedCreature(ConsumableUseRequest request, CreatureService service, bool activityBlocked = false)
    {
        var captured = owner.Execute(() => (Guard: UseGuard(), Character: CanUseConsumable() ? Selected : null));
        ConsumableUseResult Reject(string reason) => new(ConsumableUseOutcome.Rejected, reason, Guard: captured.Guard);
        var feed = service.Catalog.Feed(request.ItemId);
        if (feed is null && RecentCreatureFeed(request, service))
            return new(ConsumableUseOutcome.CloseConnection, "creature-ambiguous-repeat");
        if (activityBlocked || captured.Character is not { } character ||
            !service.RecognizesFeed(character, request.ItemId, service.Clock.GetUtcNow().ToUnixTimeSeconds()))
            return Reject("invalid-state-or-feed");
        int coolTime = feed?.CoolTime ?? service.Catalog.GrowthFood(request.ItemId)?.CoolTime ??
            service.Catalog.ExperienceItem(request.ItemId)?.CoolTime ?? 0;
        int coolGroup = service.Catalog.CooldownGroup(request.ItemId);
        var planned = service.Feed(character, request, service.Clock.GetUtcNow().ToUnixTimeSeconds());
        return owner.Execute(() =>
        {
            if (!CanPublishConsumable(captured.Guard) || !CanUseConsumable())
                return new ConsumableUseResult(ConsumableUseOutcome.CloseConnection, "creature-state-changed");
            if (!CanUseDungeonItem(request.ItemId)) return Reject("grief-item-not-allowed-or-exhausted");
            // 缺省冷却按模板独立；只有PVF声明同组时才互相限制，不能把所有宠物道具绑在最后一次喂食上。
            if (RecentCreatureFeed(request, service))
                return feed is null
                    ? new ConsumableUseResult(ConsumableUseOutcome.CloseConnection, "creature-ambiguous-repeat")
                    : Reject("creature-feed-cooldown");
            // 城镇可连续补饱食。满饱食续用增益、副本和显式共享组仍按资源冷却。
            bool restoreSatietyInTown = Phase == SessionPhase.Town && feed is not null && coolGroup < 0 &&
                character.Inventory.Find(CreatureRules.EquippedSlot)?.Creature is { Satiety: < 100 };
            if (!restoreSatietyInTown && creatureFeedUses.Values.Any(previous =>
                previous.SelectionEpoch == SelectionEpoch && previous.CoolGroup == coolGroup &&
                service.Clock.GetElapsedTime(previous.Timestamp) < TimeSpan.FromMilliseconds(coolTime)))
                return Reject("creature-feed-cooldown");
            if (!planned.Accepted) return Reject("creature-feed-source");
            var source = character.Inventory.Find(request.Position)!;
            if (source.IsExpired(service.Clock.GetUtcNow().ToUnixTimeSeconds())) return Reject("creature-feed-expired");
            if (planned.Plan is { } feedPlan)
                planned = planned with { Plan = feedPlan.WithAfter(feedPlan.After, usedItems: [new(request.ItemId, 1)]) };
            var committed = CommitInventory(character, planned);
            if (!committed.Accepted) return Reject(committed.RejectReason ?? "creature-feed-commit-rejected");
            CommitDungeonItemUse(request.ItemId);
            long now = service.Clock.GetTimestamp();
            if (restoreSatietyInTown)
            {
                foreach (var previous in earlierCreatureFeedUses.Values.Where(use => !InCreatureFeedReplayWindow(use, service, now)).ToArray())
                    earlierCreatureFeedUses.Remove(previous.Request);
                if (creatureFeedUses.TryGetValue(request.ItemId, out var lastUse) && InCreatureFeedReplayWindow(lastUse, service, now))
                    earlierCreatureFeedUses[lastUse.Request] = lastUse;
            }
            creatureFeedUses[request.ItemId] = new(request, SelectionEpoch, now, coolTime, coolGroup);
            return new ConsumableUseResult(ConsumableUseOutcome.Committed, "creature-fed", committed, UseGuard()) { SourceUid = source.Uid };
        });
    }

    public bool RecentCreatureFeed(ConsumableUseRequest request, CreatureService service) => owner.Execute(() =>
    {
        long now = service.Clock.GetTimestamp();
        return creatureFeedUses.TryGetValue(request.ItemId, out var latest) && latest.Request == request &&
            InCreatureFeedReplayWindow(latest, service, now) ||
            earlierCreatureFeedUses.TryGetValue(request, out var earlier) && InCreatureFeedReplayWindow(earlier, service, now);
    });

    bool InCreatureFeedReplayWindow(CreatureFeedUse use, CreatureService service, long now) =>
        use.SelectionEpoch == SelectionEpoch && service.Clock.GetElapsedTime(use.Timestamp, now) < TimeSpan.FromMilliseconds(use.CoolTime);
}
