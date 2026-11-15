using System.Buffers.Binary;
using DfoServer.Game.Party;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection;

namespace DfoServer.Network.Handlers;

internal sealed class PlayerInteractionHandler(PartyService parties, OnlineSessionDirectory online, ServerLog log, PartyDungeonService? partyDungeons = null,
    RaidHandler? raids = null, TownProjection? town = null, DfoServer.Game.Pvp.PvpArenaService? arena = null,
    TradeHandler? trade = null) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.SET_UDP_IP_PORT, EndpointAsync, nameof(PlayerInteractionHandler));
        commands.Register(CmdPacketType.REMOTE_PEER_PACKET, DirectoryAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.REQUEST_PEER, RequestAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.RESPONSE_PEER, ResponseAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.SET_PARTY_INFO, InformationAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.LEAVE_PARTY, LeaveAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.WALKOUT_PARTY_MEMBER, LeaveAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.CHANGE_HOST, TransferLeaderAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.CALL_PARTY_MEMBER_REALTIME_INFO, RealtimeAsync, nameof(PlayerInteractionHandler), UserStateRequirement.WorldReady);
    }
    async Task<CommandResult> RealtimeAsync(GameConnectionContext context, Packet request)
    {
        if (context.Session.CaptureSocialActor() is not { } actor) return CommandResult.Handled;
        long membership = context.Session.PartyMembershipVersion;
        var party = parties.Current(context.Session);
        var rows = party?.Members.Select(member => (member.Actor.Character.Id, member.Slot)).ToArray() ?? [];
        await context.Notify(NotiPacketType.PARTY_MEMBER_REALTIME_INFO, PartyPackets.Realtime(rows), "party_realtime_request",
            () => actor.IsCurrent() && context.Session.PartyMembershipVersion == membership &&
                (party is null ? parties.Current(context.Session) is null : parties.IsCurrent(party)));
        return CommandResult.Handled;
    }
    Task<CommandResult> DirectoryAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length < 3 || request.Body[2] != 1 || context.PartyDirectory is null)
            return Task.FromResult(CommandResult.Unhandled);
        var query = PartyRequests.Directory(request.Body);
        // 路由头不是寻址授权；只能查询本连接当前角色的目录。
        if (context.Session.Selected?.Id != query.Actor || context.Session.Phase != SessionPhase.Town)
            return Task.FromResult(CommandResult.Handled);
        context.PartyDirectory.Query(query);
        return Task.FromResult(CommandResult.Handled);
    }
    async Task<CommandResult> InformationAsync(GameConnectionContext context, Packet request)
    {
        var (operation, settings) = PartyRequests.Information(request.Body);
        var result = parties.SetInformation(context.Session, operation, settings, context.BlocksTownActions);
        log.Write(result.Accepted ? "party_information_updated" : "party_rejected", new { Connection = context.Id,
            Operation = operation, settings.Capacity, settings.Dungeon, result.Error });
        if (!result.Accepted)
            await context.Reply(CmdPacketType.SET_PARTY_INFO, SocialPackets.Ack(result.Error), "party_information_rejected");
        else
            parties.Publish(result.Notices);
        return CommandResult.Handled;
    }
    Task<CommandResult> EndpointAsync(GameConnectionContext context, Packet request)
    {
        var endpoint = PartyRequests.Endpoint(request.Body);
        context.Session.SetPartyEndpoint(endpoint);
        log.Write("party_endpoint", new { Connection = context.Id, endpoint.Nat, endpoint.Port, endpoint.Mtu });
        parties.Publish(parties.EndpointChanged(context.Session));
        if (arena is not null && context.Session.CurrentPvpArena is not null)
            arena.Publish(arena.EndpointChanged(context.Session));
        return Task.FromResult(CommandResult.Handled);
    }
    async Task<CommandResult> RequestAsync(GameConnectionContext context, Packet request)
    {
        if (trade is not null && await trade.TryInviteAsync(context, request)) return CommandResult.Handled;
        if (request.Body.Length >= 3 && request.Body[2] == 10 && raids is not null)
            return await raids.RequestPeerAsync(context, request);
        if (CharacterRequests.TryPeerMenu(request.Body, out ushort target))
        {
            var supportScene = context.SupportPartyScene;
            var support = supportScene is null ? null : context.Session.PublicAccountSupport(supportScene.Receipt, target);
            var identity = support ?? online.PublicCharacter(target);
            if (identity is null || identity.Channel != context.Channel || context.Session.CaptureSocialActor() is not { } actor)
                return CommandResult.Handled;
            ushort partyId = parties.PartyId(target);
            await context.Notify(NotiPacketType.REQUEST_PEER, TownPackets.PeerMenu(target, partyId), "player_menu",
                () => actor.IsCurrent() && identity.IsUnchanged() && parties.PartyId(target) == partyId &&
                    (support is null || ReferenceEquals(context.SupportPartyScene, supportScene)));
            return CommandResult.Handled;
        }
        var body = request.Body;
        if (body.Length < 3 || body[2] != 0) return CommandResult.Unhandled;
        if (body.Length != 13) throw new InvalidDataException("组队邀请请求长度错误");
        target = BinaryPrimitives.ReadUInt16LittleEndian(body);
        uint peer = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(3));
        var result = online.FindReadyCharacter(target) is { } other ? parties.Invite(context.Session, other, peer, context.BlocksTownActions) : new PartyResult(3, []);
        log.Write(result.Accepted ? "party_invited" : "party_rejected", new { Connection = context.Id, Target = target, result.Error });
        var replied = context.Reply(CmdPacketType.REQUEST_PEER, result.Accepted ? [1] : PartyPackets.Failure(result.Error), "party_invite_result");
        parties.Publish(result.Notices);
        await replied;
        return CommandResult.Handled;
    }
    async Task<CommandResult> ResponseAsync(GameConnectionContext context, Packet request)
    {
        if (trade is not null && await trade.TryRespondAsync(context, request)) return CommandResult.Handled;
        if (request.Body.Length >= 3 && request.Body[2] == 10 && raids is not null)
            return await raids.ResponsePeerAsync(context, request);
        var body = request.Body;
        if (body.Length < 3 || body[2] != 0) return CommandResult.Unhandled;
        if (body.Length != 7 && (body.Length != 9 || BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(7)) != 0x85))
            throw new InvalidDataException("组队回应长度或拒绝标记错误");
        ushort target = BinaryPrimitives.ReadUInt16LittleEndian(body);
        var result = parties.Respond(context.Session, target, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(3)), body.Length == 7, context.BlocksTownActions);
        log.Write(result.Accepted ? "party_responded" : "party_rejected", new { Connection = context.Id, Target = target,
            Accept = body.Length == 7, result.Error });
        var replied = body.Length == 7 || !result.Accepted
            ? context.Reply(CmdPacketType.RESPONSE_PEER, result.Accepted ? PartyPackets.Response(target) : PartyPackets.Failure(result.Error), "party_response_result")
            : Task.CompletedTask;
        parties.Publish(result.Notices);
        await replied;
        return CommandResult.Handled;
    }
    async Task<CommandResult> TransferLeaderAsync(GameConnectionContext context, Packet request)
    {
        byte slot = PartyRequests.Leader(request.Body);
        var result = parties.TransferLeader(context.Session, slot, context.BlocksTownActions);
        log.Write(result.Accepted ? "party_leader_changed" : "party_rejected", new { Connection = context.Id,
            request.Opcode, TargetSlot = slot, result.Error });
        // ACK121成功分支已确认；失败提示的业务含义尚未确认，不借用其它命令错误码。
        if (!result.Accepted) return CommandResult.Handled;
        var replied = context.Reply(CmdPacketType.CHANGE_HOST, [1], "party_leader_result");
        parties.Publish(result.Notices);
        await replied;
        return CommandResult.Handled;
    }
    async Task<CommandResult> LeaveAsync(GameConnectionContext context, Packet request)
    {
        bool kick = request.Opcode == (ushort)CmdPacketType.WALKOUT_PARTY_MEMBER;
        if (request.Body.Length != (kick ? 1 : 0)) throw new InvalidDataException("离队请求长度错误");
        if (!kick && context.Session.CurrentPvpArena is not null && arena is not null)
        {
            arena.Publish(arena.Leave(context.Session));
            return CommandResult.Handled;
        }
        // 普通频道取消快速组队发空13；仅无真实队伍的选图上下文按取消恢复，不能伪造实际离队成功。
        if (!kick && town is not null && await town.RestoreDungeonSelectionAsync(context, CmdPacketType.LEAVE_PARTY))
            return CommandResult.Handled;
        if (!kick && context.Session.ReadPvpPractice() is { } practice)
        {
            var left = context.Session.EndPvpPractice(practice);
            if (left is not null)
            {
                await context.Notify(NotiPacketType.PVP_SEAT_STATE, PvpTrainingPackets.LeaveSeat(left.Actor.Character.Id, left.Mode is null ? (byte)6 : (byte)10),
                    "pvp_practice_left", () => context.Session.CanPublishPvpPractice(left, removed: true));
                TownProjection.QueuePvpReturn(context, left.Actor.Character,
                    () => context.Session.CanPublishPvpPractice(left, removed: true));
            }
            return CommandResult.Handled;
        }
        if (!kick && context.Session.ReadPvpTraining() is { } training)
        {
            var left = context.Session.EndPvpTraining(training.InstanceId);
            if (left is not null)
            {
                await context.Notify(NotiPacketType.PVP_SEAT_STATE, PvpTrainingPackets.LeaveSeat(left.Run.Entry.Expected.Id,
                    left.Run.Entry.IsCombo ? (byte)6 : (byte)10), "pvp_training_left",
                    () => context.Session.CanPublishPvpTraining(left));
                TownProjection.QueuePvpReturn(context, left.Run.Entry.Expected,
                    () => context.Session.CanPublishPvpTraining(left));
            }
            else await context.Reply(CmdPacketType.LEAVE_PARTY, SocialPackets.Ack(19), "pvp_training_leave_rejected");
            return CommandResult.Handled;
        }
        if (context.Session.PartyDungeon is { } instance && partyDungeons is not null)
        {
            using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, instance.Members);
            var departure = partyDungeons.Depart(context.Session, kick ? request.Body[0] : null);
            log.Write(departure.Error == 0 ? "party_left" : "party_rejected", new { Connection = context.Id,
                request.Opcode, departure.Error, Instance = instance.Id, KickSlot = kick ? (byte?)request.Body[0] : null });
            try { await context.Reply((CmdPacketType)request.Opcode, SocialPackets.Ack(departure.Error), "party_leave_result"); }
            finally
            {
                await PartyDungeonProjection.PublishAsync(departure.DungeonNotices.Where(n => n.Kind != PartyDungeonNoticeKind.Departure));
                parties.Publish(departure.PartyNotices);
                await PartyDungeonProjection.PublishAsync(departure.DungeonNotices.Where(n => n.Kind == PartyDungeonNoticeKind.Departure));
            }
            return CommandResult.Handled;
        }
        var result = parties.Leave(context.Session, kick ? request.Body[0] : null, context.BlocksTownActions);
        log.Write(result.Accepted ? "party_left" : "party_rejected", new { Connection = context.Id, request.Opcode, result.Error });
        // 魔界大战开战记录绑定队伍快照与选角代次：退队后 CurrentParty 不再等于记录里的快照，开战自动失效。
        var replied = context.Reply((CmdPacketType)request.Opcode, SocialPackets.Ack(result.Error), "party_leave_result");
        parties.Publish(result.Notices);
        await replied;
        return CommandResult.Handled;
    }
}
