using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Inventory.Services;

internal static class InventoryCloneAppearanceService
{
    // 只解除借用的外观和染色，期限、能力、徽章及物品实例均保留。
    internal static AvatarDetail Clear(AvatarDetail avatar) => avatar with
        { ClearAvatarId = 0, ClearAvatarSourceUid = 0, Color1 = 0, Color2 = 0 };

    public static bool ShouldClearCloneTitle(uint cloneTitleItemId, InventorySnapshot inventory, ItemCatalog catalog) =>
        cloneTitleItemId != 0 &&
        (cloneTitleItemId > int.MaxValue ||
         catalog.TryGet((int)cloneTitleItemId, out var source) && source.CannotBeCloneTitle ||
         inventory.Find(new(InventoryListType.Equipment, 13)) is { } worn &&
         catalog.TryGet(worn.Core.ItemId, out var wornTemplate) && wornTemplate.CannotBeHiddenByCloneTitle);

    public static uint? CloneTitleAfter(Character character, InventorySnapshot after, ItemCatalog catalog) =>
        ShouldClearCloneTitle(character.CloneTitleItemId, after, catalog) ? 0u : null;

    // 这里只接受完整库存；名册的Equipment-only快照仍沿上面的模板/穿戴限制检查。
    public static InventoryResult WithOrphanCloneTitleCleanup(Character character, InventoryResult result, long utcSeconds)
    {
        if (!result.Accepted || result.Plan is not { } plan || character.CloneTitleItemId == 0 ||
            plan.CloneTitleItemIdAfter == 0 || plan.After.Items.Any(item =>
                item.Core.ItemId == character.CloneTitleItemId && item.Core.Kind == ItemKind.Equipment &&
                !item.Core.IsRental && !item.IsExpired(utcSeconds) &&
                (item.Position.List is >= InventoryListType.TitleGeneral and <= InventoryListType.TitleEvent ||
                 item.Position.List == InventoryListType.Main || item.Position is { List: InventoryListType.Equipment, Index: 13 })))
            return result;
        return result with { Plan = plan.WithAfter(plan.After, precondition: plan.CharacterPrecondition ?? new(character),
            cloneTitleItemIdAfter: 0) };
    }

    public static InventoryResult PlanCleanup(Character character, ItemCatalog catalog, long? utcSeconds = null)
    {
        var before = character.Inventory;
        var index = new InventoryIndex(before);
        long now = utcSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var changed = false;
        var items = before.Items.Select(item =>
        {
            if (item.Avatar is not { } avatar || avatar.ClearAvatarId == 0 && avatar.ClearAvatarSourceUid == 0 ||
                catalog.Get(item.Core.ItemId) is not { CloneAvatar: true, BorrowAvatarAppearance: true })
                return item;
            if (ValidSource(item.Uid, avatar.ClearAvatarSourceUid, avatar.ClearAvatarId))
                return item;
            changed = true;
            return item with { Avatar = Clear(avatar) };
        }).ToImmutableArray();
        var after = changed ? before with { Items = items } : before;
        // 登录清理自动剔除已不存在的失效部位并调整失效克隆字段，让历史坏预设自愈。
        var presets = after.AvatarPresets.PruneMissing(after);
        foreach (var preset in presets.Presets)
        {
            var parts = preset.Parts.Select(CleanPresetPart).ToImmutableArray();
            if (!AvatarPresetPart.SameContent(preset.Parts, parts))
                presets = presets.With(preset with { Parts = parts });
        }
        if (!ReferenceEquals(presets, after.AvatarPresets))
            after = after with { AvatarPresets = presets };
        var result = new InventoryResult(true, 0,
            new(before, after, "clone_avatar_source_cleanup", new(character))
            {
                CloneTitleItemIdAfter = CloneTitleAfter(character, after, catalog)
            });
        return WithOrphanCloneTitleCleanup(character, result, now);

        AvatarPresetPart CleanPresetPart(AvatarPresetPart part)
        {
            if (part.ClearAvatarId == 0 ||
                index.FindUid(part.ItemUid) is not { Avatar: { } details } host || host.Core.ItemId != part.ItemId ||
                catalog.Get(host.Core.ItemId) is not { CloneAvatar: true, BorrowAvatarAppearance: true })
                return part;
            int sourceId = checked((int)part.ClearAvatarId);
            long sourceUid = part.ClearAvatarSourceUid;
            // 旧预设可能未保存来源 UID。沿用物品自身同模板的有效来源。
            if (sourceUid == 0 && details.ClearAvatarId == sourceId)
                sourceUid = details.ClearAvatarSourceUid;
            return ValidSource(host.Uid, sourceUid, sourceId) ? part :
                part with { ClearAvatarId = 0, ClearAvatarSourceUid = 0, Color1 = 0, Color2 = 0 };
        }

        bool ValidSource(long hostUid, long sourceUid, int sourceId) =>
            sourceId > 0 && sourceUid > 0 && sourceUid != hostUid &&
            index.FindUid(sourceUid) is { Avatar: not null, Position.List: InventoryListType.Avatar } source &&
            source.Core.ItemId == sourceId && !source.IsExpired(now);
    }
}
