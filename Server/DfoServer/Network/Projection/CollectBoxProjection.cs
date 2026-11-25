using System.Collections.Immutable;
using System.Text;
using DfoServer.Game.Characters;
using DfoServer.Game.CollectBox;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class CollectBoxProjection(CollectBoxCatalog boxes, TimeProvider? clock = null,
    EpicCollectionCatalog? epic = null, CollectBoxEntry? nativeBox = null)
{
    readonly TimeProvider timer = clock ?? TimeProvider.System;
    internal bool HasEpicDisplayBoxes => epic is not null && nativeBox is null;

    public async Task InitializeAsync(GameConnectionContext context)
    {
        var character = context.Session.Selected ?? throw new InvalidOperationException("宝珠收集箱初始化缺少角色");
        if (epic is not null)
        {
            await RefreshEpicAsync(context, initializing: true);
            return;
        }

        byte selected = Selected(character);
        long now = timer.GetUtcNow().ToUnixTimeSeconds();
        foreach (var box in boxes.Entries)
            await context.Notify(NotiPacketType.COLLECT_BOX,
                CollectBoxPackets.State(box, character.CollectBox, selected, now), "collectbox_initialize");
    }

    public Task RefreshAsync(GameConnectionContext context, CollectBoxCommitReceipt receipt, byte box)
    {
        if (!boxes.TryGet(box, out var entry))
            throw new InvalidOperationException("提交结果引用未配置宝珠收集箱");
        byte selected = Selected(receipt.Character);
        return context.Notify(NotiPacketType.COLLECT_BOX,
            CollectBoxPackets.State(entry, receipt.Character.CollectBox, selected, timer.GetUtcNow().ToUnixTimeSeconds()),
            "collectbox_refresh", () => context.Session.CanPublishCollectBox(receipt));
    }

    internal Task SubscribeAsync(GameConnectionContext context, ReadOnlySpan<byte> body)
    {
        if (epic is null || nativeBox is null || body.Length is < 45 or > 49 || !context.Session.Ready ||
            context.Session.Selected is not { } character)
            return Task.CompletedTask;

        var fields = Encoding.ASCII.GetString(body).Split(' ');
        if (fields is not [EpicCollectionPackets.Title, var nonce, var characterText] ||
            !HelperRequests.Identity(nonce, characterText, out ushort id) || id != character.Id)
            return Task.CompletedTask;

        long epoch = context.Session.SelectionEpoch;
        long now = timer.GetTimestamp();
        if (context.EpicCollectionSubscription is { } previous && previous.Epoch == epoch &&
            timer.GetElapsedTime(previous.RequestedAt, now) < TimeSpan.FromMilliseconds(250))
            return Task.CompletedTask;
        context.EpicCollectionSubscription = (epoch, nonce, now);
        return RefreshEpicAsync(context);
    }

    internal async Task RefreshEpicAsync(GameConnectionContext context, bool initializing = false)
    {
        if (epic is null || (!initializing && !context.Session.Ready) ||
            context.Session.Selected is not { } character)
            return;
        var owned = character.Inventory.EpicCollection;
        long epoch = context.Session.SelectionEpoch;
        var position = (epoch, owned.Count);
        bool SameSelection() => context.Owner.IsCurrent && context.Session.SelectionEpoch == epoch &&
            context.Session.Selected?.Id == character.Id;
        bool CanPublish() => SameSelection() && context.Session.Selected!.Inventory.EpicCollection.SetEquals(owned);

        if (context.EpicCollectionDisplay != position)
        {
            long now = timer.GetUtcNow().ToUnixTimeSeconds();
            if (nativeBox is null)
            {
                byte selected = initializing ? (byte)EpicCollectionCatalog.DisplayBoxCount : (byte)0;
                var nativeFrames = boxes.Entries.OrderByDescending(box => box.Index).Select(box =>
                    new GameConnectionSender.BatchFrame(0, (ushort)NotiPacketType.COLLECT_BOX,
                        DisplayBoxPacket(box, owned, selected, now), "epic_collection_native_box")).ToArray();
                await context.Sender.SendBatch(nativeFrames, CanPublish, SameSelection);
            }
            else
            {
                var state = BuildNativeState(epic, nativeBox, owned);
                await context.Notify(NotiPacketType.COLLECT_BOX,
                    CollectBoxPackets.State(nativeBox, state, nativeBox.Index, now),
                    "epic_collection_native_effects", CanPublish);
            }
            if (CanPublish())
                context.EpicCollectionDisplay = position;
        }

        if (nativeBox is null || context.EpicCollectionSubscription is not { } subscription || subscription.Epoch != epoch)
            return;
        var galleryPosition = (epoch, owned.Count, subscription.Nonce);
        if (context.EpicCollectionGalleryDisplay == galleryPosition)
            return;

        bool SameSubscription() => SameSelection() && context.EpicCollectionSubscription?.Nonce == subscription.Nonce;
        var frames = EpicCollectionPackets.Gallery(epic, owned, character.Id, epoch, subscription.Nonce)
            .Select(body => new GameConnectionSender.BatchFrame(0, (ushort)NotiPacketType.AAS_TIPS, body, "epic_collection_gallery"))
            .ToArray();
        await context.Sender.SendBatch(frames, () => CanPublish() && SameSubscription(), SameSelection);
        if (CanPublish() && SameSubscription())
            context.EpicCollectionGalleryDisplay = galleryPosition;
    }

    internal async Task BrowseEpicAsync(GameConnectionContext context, byte requested)
    {
        long epoch = context.Session.SelectionEpoch;
        var character = context.Session.Selected;
        if (!HasEpicDisplayBoxes || !context.Session.Ready || context.Session.Phase != SessionPhase.Town ||
            character is null || !boxes.TryGet(requested, out var box))
        {
            await context.Reply(CmdPacketType.SELECT_COLLECTBOX,
                CollectBoxPackets.Mutation(CollectBoxResult.Reject(CollectBoxService.ErrorUnavailable)), "epic_collection_browse_rejected");
            return;
        }

        bool SameSelection() => context.Owner.IsCurrent && context.Session.SelectionEpoch == epoch &&
            context.Session.Ready && context.Session.Phase == SessionPhase.Town && context.Session.Selected?.Id == character.Id;
        await context.Sender.SendBatch(
        [
            new(1, (ushort)CmdPacketType.SELECT_COLLECTBOX, CollectBoxPackets.Selected(requested), "epic_collection_browse"),
            new(0, (ushort)NotiPacketType.COLLECT_BOX,
                DisplayBoxPacket(box, character.Inventory.EpicCollection, 0, timer.GetUtcNow().ToUnixTimeSeconds()),
                "epic_collection_browse_refresh")
        ], () => SameSelection() && context.Session.Selected!.Inventory.EpicCollection.SetEquals(character.Inventory.EpicCollection),
            SameSelection);
    }

    static byte[] DisplayBoxPacket(CollectBoxEntry box, ImmutableSortedSet<int> owned, byte selected, long now)
    {
        var collected = box.Slots.Where(slot => owned.Contains(slot.ItemId))
            .Select(slot => new CollectedBoxItem(box.Index, slot.PhysicalSlot, slot.ItemId)).ToImmutableArray();
        return CollectBoxPackets.State(box, new(selected, collected, []), selected, now);
    }

    internal static CollectBoxState BuildNativeState(EpicCollectionCatalog epic, CollectBoxEntry nativeBox,
        ImmutableSortedSet<int> owned)
    {
        Span<int> counts = stackalloc int[3];
        counts.Clear();
        foreach (int id in owned)
            if (epic.TryGet(id, out var entry))
                counts[(entry.Level - 85) / 5]++;
        var items = ImmutableArray.CreateBuilder<CollectedBoxItem>();
        foreach (var slot in nativeBox.Slots)
        {
            int index = slot.Metadata - EpicCollectionCatalog.FirstNativeReward;
            int group = index / EpicCollectionCatalog.BitsPerGrade;
            int bit = index % EpicCollectionCatalog.BitsPerGrade;
            if ((counts[group] & (1 << bit)) != 0)
                items.Add(new(nativeBox.Index, slot.PhysicalSlot, slot.ItemId));
        }
        return new(nativeBox.Index, items.ToImmutable(), []);
    }

    byte Selected(Character character) => boxes.TryGet(character.CollectBox.SelectedBox, out _)
        ? character.CollectBox.SelectedBox : boxes.Entries[0].Index;
}
