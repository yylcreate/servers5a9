using System.Runtime.CompilerServices;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers.Inventory;

internal sealed class ItemChangeHandler(InventoryItemChangeService changes, InventoryProjection inventory, ServerLog log)
    : IGameCommandModule
{
    // 同一个 Packet 的 SQLite 忙锁重试复用原计划或已提交结果，不为后续独立请求缓存转换。
    readonly ConditionalWeakTable<Packet, Attempt> attempts = new();

    sealed class Attempt
    {
        public Character? Character;
        public InventoryResult? Planned;
        public InventoryResult? Result;
        public InventorySlot Product;
    }

    public void Register(GameCommandRegistry commands) =>
        commands.Register(CmdPacketType.TRANSFORMATION_ITEM, HandleAsync, nameof(ItemChangeHandler));

    async Task<CommandResult> HandleAsync(GameConnectionContext context, Packet packet)
    {
        var capture = context.Owner.Execute(() => (context.Session.SelectionEpoch, context.Session.Phase));
        bool SameSelection() => context.Owner.Execute(() =>
            context.Session.SelectionEpoch == capture.SelectionEpoch && context.Session.Phase == capture.Phase);
        if (!ItemChangeRequests.TryRead(packet.Body, out var request))
        {
            log.Write("item_change", new { Connection = context.Id, Accepted = false, Reason = "malformed_request" });
            await context.Reply(CmdPacketType.TRANSFORMATION_ITEM, ItemChangePackets.Rejected(InventoryItemChangeService.Rejection),
                "item_change_rejected", SameSelection);
            return CommandResult.Handled;
        }

        var attempt = attempts.GetOrCreateValue(packet);
        var result = attempt.Result ??= context.BlocksTownActions
            ? InventoryItemChangeService.Reject("blocked_town_action")
            : context.Session.PlanAndCommitInventory(character =>
            {
                if (attempt.Planned is null)
                {
                    attempt.Character = character;
                    attempt.Planned = changes.Plan(character, request, out attempt.Product);
                }
                return ReferenceEquals(attempt.Character, character) ? attempt.Planned :
                    InventoryItemChangeService.Reject("inventory_changed");
            }, InventoryItemChangeService.Rejection, usedItem: request.Source, useTarget: request.Target);

        if (result.Accepted)
        {
            var receipt = result.Receipt ?? throw new InvalidOperationException("道具转换缺少库存提交回执");
            bool CanSend() => context.Session.CanPublishInventory(receipt);
            var output = receipt.Index.Find(attempt.Product) ??
                throw new InvalidOperationException("已提交的转换产物没有落入结果槽");
            // 882成功消费者会立即查槽播放演出，不能先ACK再安装成果或使用未提交的实例。
            await inventory.RefreshAsync(context, result);
            await context.Reply(CmdPacketType.TRANSFORMATION_ITEM, ItemChangePackets.Changed(output.Position),
                "item_change_committed", CanSend);
            log.Write("item_change", new { Connection = context.Id, Character = receipt.Character.Id,
                request.TargetItemId, SourceSlot = request.Source.Index, ResultItemId = output.Core.ItemId,
                ResultList = output.Position.List, ResultSlot = output.Position.Index, result.Accepted, Revision = receipt.Character.Revision });
        }
        else
        {
            log.Write("item_change", new { Connection = context.Id, request.TargetItemId, SourceSlot = request.Source.Index,
                result.Accepted, result.Error, Reason = result.RejectReason ?? "session_or_use_rejected" });
            await context.Reply(CmdPacketType.TRANSFORMATION_ITEM, ItemChangePackets.Rejected(result.Error),
                "item_change_rejected", SameSelection);
        }
        attempts.Remove(packet);
        return CommandResult.Handled;
    }
}
