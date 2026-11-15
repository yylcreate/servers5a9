using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.ImperialArena;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    ClearRewardDelivery? InstallClearRewards(IEnumerable<ClearRewardDelivery> deliveries, bool refresh = false)
    {
        if (Selected is not { } selected) return null;
        var current = selected;
        var mails = ImmutableArray.CreateBuilder<uint>();
        foreach (var delivery in deliveries)
        {
            if (delivery.Character.Id != selected.Id) continue;
            refresh |= delivery.Character.Revision < current.Revision ||
                new InventoryPlan(delivery.Inventory.Before, current.Inventory, "clear_reward_install").Changed;
            current = delivery.Character;
            mails.AddRange(delivery.MailIds);
        }
        // 上次可能已提交部分奖励后中断；按当前owner重读实际资产，不重发已消费权益。
        if (refresh) current = repository.LoadCharacter(owner, selected.Slot);
        if (current.Id != selected.Id || current.Revision < selected.Revision)
            throw new InvalidOperationException("通关奖励恢复的角色身份或版本已变化");
        var inventory = new InventoryPlan(selected.Inventory, current.Inventory, "clear_reward");
        if (!inventory.Changed && current.Revision == selected.Revision && mails.Count == 0) return null;
        Selected = current with { WeddingHall = selected.WeddingHall, Disguise = selected.Disguise };
        return new(Selected, inventory, mails.ToImmutable());
    }

    internal ClearRewardDelivery? CompleteImperialArenaRewards(IImperialArenaStore store, Guid? instance = null) => owner.Execute(() =>
        InstallClearRewards(store.CompleteImperialArenaDeliveries(owner, instance), refresh: true));
}
