using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Network.Builders;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed partial class TownProjection
{
    // 每次目录发布均恢复真实余额；同模板跨活动去重，初始/换角/关活动只用13静默替换。
    internal async Task CalendarItemsAsync(GameConnectionContext context, IReadOnlyList<EventInfoDesignPage> pages,
        Func<bool>? canSend = null)
    {
        if (items is null || context.Session.Selected is not { } character || canSend?.Invoke() == false) return;
        long epoch = context.Session.SelectionEpoch;
        // 攻坚商店按声明读 list44/45 的持有量，不读 1460 的每周已获得数。
        // 不渝之咏没有活动页登记，仍并入同一槽序，供随后的 14 增量使用。
        int[] calendarIds = pages.Where(page => page.Visible).SelectMany(page => page.ShowItemIds).Distinct().Order()
            .Where(id => id > 0 && items.Get(id).AccountMaterial is not null).ToArray();
        int[] ids = AccountMaterialProjectionIds(context, pages);
        var previous = context.ActivityCalendarItems;
        bool same = previous is { } current && current.Epoch == epoch && current.ItemIds.SequenceEqual(ids);
        if (ids.Length == 0 && previous is not { ItemIds.Length: > 0 }) return;
        bool clearPrevious = previous is { ItemIds.Length: > 0, Epoch: var previousEpoch } && previousEpoch == epoch && !same;
        bool introduceBalance = !same && ids.Any(id => character.Inventory.AccountWallet.Material(id).Balance > 0);
        // 活动页始终全量替换。没有活动页时，不把全零的攻坚材料插进选角的 108/639 之间。
        context.ActivityCalendarItems = (epoch, ids);
        if (calendarIds.Length == 0 && !clearPrevious && !introduceBalance) return;
        long now = timer.GetUtcNow().ToUnixTimeSeconds();
        var inventory = character.Inventory;
        byte[][] bodies =
        [
            ActivityCalendarItemPackets.Full(ActivityCalendarItemPackets.RaidList, inventory.AccountWallet,
                CalendarMaterialIds(ids, common: false)),
            SpecialFull(context, inventory, InventoryListType.AccountCommon, now)
        ];
        foreach (byte[] body in bodies)
            await context.Notify(NotiPacketType.ITEM_LIST, body, "activity_calendar_items",
                () => canSend?.Invoke() != false && context.Session.SelectionEpoch == epoch &&
                    context.Session.Selected?.Id == character.Id && context.ActivityCalendarItems?.ItemIds == ids);
    }

    internal byte[] SpecialFull(GameConnectionContext context, InventorySnapshot inventory, InventoryListType list,
        long? utcSeconds = null)
    {
        if (list != InventoryListType.AccountCommon || items is null)
            return InventoryPackets.SpecialFull(inventory, list, utcSeconds);
        int[] ids = CommonInventoryMaterialIds(CalendarMaterialIds(CurrentCalendarMaterialIds(context), common: true),
            inventory, inventory.AccountWallet);
        return ActivityCalendarItemPackets.Full(ActivityCalendarItemPackets.CommonList, inventory.AccountWallet,
            ids, inventory, utcSeconds ?? timer.GetUtcNow().ToUnixTimeSeconds());
    }

    internal Task SyncCommonCalendarSlotsAsync(GameConnectionContext context, InventorySnapshot before,
        Character character, Func<bool>? canSend = null)
    {
        long epoch = context.Session.SelectionEpoch;
        int[] calendarIds = CurrentCalendarMaterialIds(context);
        bool Current() => canSend?.Invoke() != false && context.Session.SelectionEpoch == epoch &&
            context.Session.Selected?.Id == character.Id && CurrentCalendarMaterialIds(context) == calendarIds;
        return PublishCommonMaterialChangesAsync(context, before.AccountWallet, before, character.Inventory, calendarIds, Current);
    }

    async Task PublishCommonMaterialChangesAsync(GameConnectionContext context, AccountWallet beforeWallet,
        InventorySnapshot? before, InventorySnapshot after, int[] calendarIds, Func<bool> canSend)
    {
        if (items is null || !canSend()) return;
        const byte list = ActivityCalendarItemPackets.CommonList;
        int[] reserved = CalendarMaterialIds(calendarIds, common: true);
        int[] oldIds = CommonInventoryMaterialIds(reserved, before ?? after, beforeWallet);
        int[] newIds = CommonInventoryMaterialIds(reserved, after, after.AccountWallet);
        if (!oldIds.AsSpan().SequenceEqual(newIds))
        {
            await context.Notify(NotiPacketType.ITEM_LIST, ActivityCalendarItemPackets.Full(list, after.AccountWallet,
                newIds, after, timer.GetUtcNow().ToUnixTimeSeconds()), "account_common_inventory_resync", canSend);
            return;
        }
        if (newIds.Length == 0) return;
        foreach (var (body, obtained) in ActivityCalendarItemPackets.Changes(list, beforeWallet, after.AccountWallet, newIds, before, after))
            await context.Notify(obtained ? NotiPacketType.UPDATE_ITEM_LIST : NotiPacketType.UPDATE_ITEM_LIST_NOT_NOTICE,
                body, obtained ? "activity_calendar_item_obtained" : "activity_calendar_item_committed", canSend);
    }

    static int[] CurrentCalendarMaterialIds(GameConnectionContext context) =>
        context.ActivityCalendarItems is { } calendar && calendar.Epoch == context.Session.SelectionEpoch ? calendar.ItemIds : [];

    int[] CalendarMaterialIds(int[] ids, bool common) =>
        ids.Where(id => items!.Get(id).AccountMaterial!.CommonInventory == common).ToArray();

    int[] CommonInventoryMaterialIds(int[] reserved, InventorySnapshot inventory, AccountWallet wallet)
    {
        if (commonBalanceMaterials is not { Count: > 0 } || wallet.Materials.Count == 0)
            return reserved;
        // 实体和既有活动槽优先；其他共通余额只在为正时占空余槽，超出显示容量的余额仍保留。
        int free = ItemSlotBoundService.AccountCommonCapacity - reserved.Length -
            inventory.Items.Count(item => item.Position.List == InventoryListType.AccountCommon);
        return free <= 0 ? reserved :
            [.. reserved, .. wallet.Materials.Where(row => row.Value.Balance > 0 &&
                commonBalanceMaterials.Contains(row.Key) && !reserved.Contains(row.Key))
                .Select(row => row.Key).Order().Take(free)];
    }

    // 活动登记与攻坚额度材料去重后按模板升序固定槽；零余额不占全量包，增加时仍用原槽。
    int[] AccountMaterialProjectionIds(GameConnectionContext context, IReadOnlyList<EventInfoDesignPage> pages)
    {
        var selected = new HashSet<int>();
        foreach (int id in pages.Where(page => page.Visible).SelectMany(page => page.ShowItemIds))
            if (id > 0 && items!.Get(id).AccountMaterial is not null) selected.Add(id);
        foreach (int id in items!.RaidAccountMaterialLimits.Keys)
            if (items.TryGet(id, out var template) && template.AccountMaterial is not null) selected.Add(id);
        // 谋略战召唤界面直接查询list45；券和硬币并入共享槽序，领取、消耗及重连沿同一投影。
        if (context.MonsterMockBattle is { Enabled: true } battle)
            foreach (int id in battle.AccountMaterialIds)
                if (items.TryGet(id, out var template) && template.AccountMaterial is not null) selected.Add(id);
        return selected.Order().ToArray();
    }

}
