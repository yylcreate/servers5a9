using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Inventory.Services;

internal sealed class InventoryItemChangeService(ItemCatalog items, GoldLimitCatalog gold,
    EpicPieceCatalog pieces, TimeProvider? time = null, Func<long, long>? draw = null)
{
    public const string Reason = "item_change";
    public const ushort Rejection = 19;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Func<long, long> random = draw ?? Random.Shared.NextInt64;

    public InventoryResult Plan(Character character, ItemChangeRequest request, out InventorySlot product)
    {
        product = default;
        var before = character.Inventory;
        var now = clock.GetUtcNow();
        long seconds = now.ToUnixTimeSeconds();
        if (request.Source.List != InventoryListType.Main || !ItemChangeRequest.SupportsList(request.Target.List) ||
            request.Source == request.Target)
            return Reject("invalid_slots");
        if (before.Find(request.Source) is not { Uid: > 0, Core.Kind: ItemKind.Consumable } source ||
            !CanConsume(source))
            return Reject("invalid_source");
        if (before.Find(request.Target) is not { Uid: > 0 } target ||
            target.Core.ItemId != request.TargetItemId || !CanConsume(target))
            return Reject("invalid_target");

        try
        {
            if (items.ItemChange(source.Core.ItemId) is not { } definition ||
                items.ActionConsumable(source.Core.ItemId) is not { Label: ItemChangeDefinition.Label } use)
                return Reject("invalid_conversion_tool");
            if (definition.Resolve(target.Core.ItemId) is not { } pool ||
                !items.TryGet(target.Core.ItemId, out var targetTemplate) ||
                !InventoryKindCompatibility.AcceptsKind(target.Core.Kind, targetTemplate))
                return Reject("target_not_in_group");

            // 缺失或不产生实体的表项不能剔除后重分其它权重；882必须能指向实物槽。
            foreach (var candidate in pool.Candidates)
                if (!items.TryGet(candidate.ItemId, out var output) || !CanGrant(output, target.Core.DisjointForbidden))
                    return Reject("invalid_conversion_output");

            var payment = InventoryActionConsumableService.Plan(character, request.Source, use, "[village]", clock, now);
            if (payment.Plan is not { } paid)
                return Reject("source_use_rejected");
            // [need material] 是商店兑换价格；转换只扣券和玩家选择的一件目标。
            var consumed = InventoryDeleteService.Plan(paid.After, request.Target, target.Core.ItemId, 1);
            if (consumed.Plan is not { } cost) return Reject("target_consume_rejected");

            var template = items.Get(pool.Select(random(pool.TotalWeight)));
            var core = InventoryRewardGrantService.Create(template, utcNow: now);
            // 以产物模板创建新实体，保留原实例的交易/分解限制，不能靠转换延长已有期限。
            core = core with
            {
                ExpireTime = target.ExpireTime > 0 && (core.ExpireTime == 0 || target.ExpireTime < core.ExpireTime)
                    ? target.ExpireTime : core.ExpireTime,
                TradeRestriction = target.Core.TradeRestriction,
                DisjointForbidden = target.Core.DisjointForbidden,
                DestructionSoulForbidden = target.Core.DestructionSoulForbidden
            };
            var instance = InventoryRewardGrantService.CreateItem(template,
                new(ItemSlotBoundService.List(template.Kind), 0), core);
            var granted = InventoryRewardGrantService.TryGrantItems(character with { Inventory = cost.After },
                [instance], items, gold, pieces, now);
            if (granted.Plan is not { ChangedSlots: [var installed] } grant)
                return Reject("product_not_placed", granted.Error == 0 ? Rejection : granted.Error);

            long? deadline = paid.CharacterPrecondition?.QualificationExpiresAt;
            if (instance.ExpireTime > 0)
                deadline = Math.Min(deadline ?? long.MaxValue, instance.ExpireTime);
            product = installed;
            return new(true, 0, new InventoryPlan(before, grant.After, Reason,
                new(character, deadline, clock, requirePosition: true)) { UsedItems = paid.UsedItems });
        }
        catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or KeyNotFoundException)
        {
            return Reject("invalid_conversion_resource");
        }

        bool CanConsume(InventoryItem item) => item.Core.Count > 0 && item.Core.EquipmentLockId == 0 &&
            !item.Core.IsRental && !item.IsExpired(seconds) && ItemSlotBoundService.Allows(before, item.Position, item.Core.Kind);
    }

    bool CanGrant(ItemTemplate template, bool disjointForbidden) =>
        ItemChangeRequest.SupportsList(ItemSlotBoundService.List(template.Kind)) &&
        !template.AccountCommonItem && template.AccountMaterial is null && !template.HasAcquisitionEffect &&
        CurrencyWallet.RewardKind(template.Id) is null && !pieces.ByPiece.ContainsKey(template.Id) &&
        (!disjointForbidden || template.Kind == ItemKind.Equipment) &&
        InventoryRewardGrantService.GrantDefinitionError(template, new(template.Id, 1)) is null;

    public static InventoryResult Reject(string reason, ushort error = Rejection) =>
        InventoryResult.Reject(error) with { RejectReason = reason };
}
