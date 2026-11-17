using System.Buffers.Binary;
using DfoServer.Game.Strongway2019;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed class Strongway2019EventHandler(Strongway2019EventService service) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands) =>
        commands.Register(CmdPacketType.EVENT_REWARD, ClaimAsync, nameof(Strongway2019EventHandler));
    async Task<CommandResult> ClaimAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length < 2 || BinaryPrimitives.ReadUInt16LittleEndian(request.Body) != 312) return CommandResult.Unhandled;
        if (request.Kind != 1) return CommandResult.Handled;
        ushort id = request.Body.Length == 4 ? BinaryPrimitives.ReadUInt16LittleEndian(request.Body.AsSpan(2)) : ushort.MaxValue;
        var use = id < 5 && !context.BlocksTownActions ? context.Session.UseStrongway2019Event(service, (byte)id) : null;
        bool Guard() => context.Owner.IsCurrent && (use is null || context.Session.CanPublishStrongway2019Event(use));
        await context.Reply(CmdPacketType.EVENT_REWARD, Strongway2019EventPackets.Ack(use?.MailId > 0, (byte)id),
            "strongway_event_claim", Guard);
        if (use is not null)
        {
            await context.Notify(NotiPacketType.AGIT_WAR_SPEC_EVENT, Strongway2019EventPackets.State(use.State), "strongway_event_state", Guard);
            if (use.MailId != 0) await context.Notify(NotiPacketType.MAILBOX_ALARM, [1, 0], "strongway_event_mail", Guard);
        }
        return CommandResult.Handled;
    }
}
