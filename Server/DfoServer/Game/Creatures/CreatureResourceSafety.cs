using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Creatures;

// 这两只移植宠物缺少真实技能图源；撤售不能保护已经穿戴的旧角色。
// 只限制实体加载，不删除资产、技能或预加载声明。完整依赖修复后才能解除。
internal static class CreatureResourceSafety
{
    public const string UnavailableReason = "creature_resource_unavailable";
    public const string CapacityReason = "creature_resource_recovery_capacity";
    public const string RecoveryReason = "creature_resource_recovery";
    public const string UnavailableMessage = "该宠物的技能资源暂未齐全，目前不能穿戴或幻化。宠物已保留，修复后可继续使用。";
    public const string CapacityMessage = "已穿戴的宠物暂时缺少技能资源，为避免闪退，本次未进入游戏。请用GM卸下宠物，或在宠物背包腾出足够空格后重试。";
    public const string RecoveredMessage = "已将缺少技能资源的宠物卸回宠物背包，原有属性和培养数据均已保留。资源修复前暂不能穿戴或幻化。";

    public static bool Unavailable(int itemId) => itemId is 400991111 or 400991112;
    public static bool Blocks(InventorySlot slot, int itemId) =>
        slot.List == InventoryListType.Equipment && slot.Index is 26 or 33 && Unavailable(itemId);

    // 允许旧异常实例卸下及整理；拒绝交换、进化等任何新引入的穿戴身份。
    public static bool IntroducesUnavailable(InventoryPlan plan) => plan.ChangedSlots.Any(slot =>
        plan.AfterIndex.Find(slot) is { } after && Blocks(slot, after.Core.ItemId) &&
        (plan.BeforeIndex.Find(slot) is not { } before || before.Uid != after.Uid || before.Core.ItemId != after.Core.ItemId));

    public static InventoryResult Recover(Character character)
    {
        var before = character.Inventory;
        var worn = before.Items.Where(item => Blocks(item.Position, item.Core.ItemId))
            .OrderBy(item => item.Position.Index).ToArray();
        if (worn.Length == 0) return new(true, 0);
        var planned = before.Items.ToDictionary(item => item.Position);
        var (start, end) = ItemSlotBoundService.Range(ItemKind.Creature, before);
        foreach (var item in worn)
        {
            InventorySlot? free = null;
            for (short index = start; index <= end; index++)
            {
                var slot = new InventorySlot(InventoryListType.Pet, index);
                if (!planned.ContainsKey(slot)) { free = slot; break; }
            }
            // 整批规划，不足时不提交已找到的部分空位；不借邮件分配新UID。
            if (free is null) return InventoryResult.Reject(96) with { RejectReason = CapacityReason };
            planned.Remove(item.Position);
            planned.Add(free.Value, item with { Position = free.Value });
        }
        var after = before with { Items = planned.Values.OrderBy(item => item.Position.List)
            .ThenBy(item => item.Position.Index).ToImmutableArray() };
        after.Validate();
        return new(true, 0, new(before, after, RecoveryReason, new(character)));
    }
}

internal sealed class CreatureResourceCapacityException() : Exception(CreatureResourceSafety.CapacityReason);
internal sealed class CreatureResourceUnavailableException() : Exception(CreatureResourceSafety.UnavailableReason);
