using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class PartyProjection
{
    public static void Notice(GameConnectionContext context, PartyNotice notice)
    {
        bool Guard() => notice.Recipient.Actor.IsCurrent() && (notice.Guard?.Invoke() ?? true);
        void Post(NotiPacketType opcode, byte[] body, string action) => context.Sender.Post(0, (ushort)opcode, body, action, Guard);
        void Actor(PublicCharacterSnapshot identity) => Post(NotiPacketType.USERINFO,
            TownPackets.Actor(identity.Character, identity.PvpGrade, identity.Channel, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), identity.AdventureName,
                identity.Phase is SessionPhase.Dungeon or SessionPhase.Settlement ? ActorSceneState.Dungeon : ActorSceneState.Town,
                identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType, marriage: context.MarriageAppearance), "party_actor");
        if (notice.Kind == PartyNoticeKind.SettlementCard && notice.Dungeon is { } dungeon)
        {
            if (context.Stop.IsCancellationRequested || context.PartyCardScene is not { } scene ||
                !ReferenceEquals(scene.Instance, dungeon) || !ReferenceEquals(context.Session.PartyDungeon, dungeon)) return;
            IReadOnlyList<DfoServer.Game.Dungeons.DungeonCardView?> cards = notice.CardEvent.IsDefault
                ? dungeon.CardSnapshot() : notice.CardEvent;
            var own = cards[scene.Receipt.PartySlot] ?? new DfoServer.Game.Dungeons.DungeonCardView(null, false, null) { Slot = scene.Receipt.PartySlot };
            bool Current() => Guard() && !context.Stop.IsCancellationRequested &&
                ReferenceEquals(context.Session.PartyDungeon, dungeon) && context.Session.CanPublishPartyCards(scene.Receipt) &&
                (notice.CardEvent.IsDefault ? dungeon.IsCardSnapshotCurrent(cards) : dungeon.CanPublishCardSnapshot(cards));
            context.Sender.Post(1, (ushort)CmdPacketType.SELECT_CARD,
                DungeonSettlementPackets.CardSelected(own, cards), "party_card_selected", Current);
            return;
        }
        if (notice.Kind == PartyNoticeKind.Refused)
        {
            context.Sender.Post(1, (ushort)CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(133), "party_refused", Guard);
            return;
        }
        if (notice.Kind is PartyNoticeKind.Invite or PartyNoticeKind.Accepted && notice.Peer is { } peer)
        {
            PartyInviteDisplay? display = notice.Kind == PartyNoticeKind.Invite
                ? notice.InviteDisplay ?? throw new InvalidOperationException("组队邀请缺少显示资料") : null;
            Actor(peer.Identity);
            Post(notice.Kind == PartyNoticeKind.Invite ? NotiPacketType.REQUEST_PEER : NotiPacketType.RESPONSE_PEER,
                PartyPackets.Peer(peer.Actor.Character.Id, 0, notice.PeerId, display), "party_peer");
        }
        else if (notice.Party is { } party)
        {
            var channel = party.Members[0].Identity.Channel;
            var members = party.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray();
            byte[] Realtime() => PartyPackets.Realtime(party.Members.Select(m => (m.Actor.Character.Id, m.Slot)).ToArray());
            long membership = notice.Recipient.ExistingPartyJoinVersion;
            bool joiningExisting = (notice.Kind is PartyNoticeKind.Updated or PartyNoticeKind.SceneChanged or PartyNoticeKind.LeaderChanged) &&
                notice.Recipient.Actor.Session.PartyDungeon is null && context.PartyJoinRosterPending(membership);
            if (notice.Kind == PartyNoticeKind.FrameChanged && notice.Peer is { } changed)
            {
                // 仓库回执不更新Data+488；先安装变化者，再由名册消费者重绘边框。
                // 不重发完整Player、血蓝、端点或主机，避免干扰正在进行的战斗与面板。
                // 远端慢队列不能因源角色移动或无关库存revision而吞掉唯一刷新；出队时读取最新不可变角色。
                bool actorPrepared = false;
                byte[]? PrepareActor()
                {
                    if (changed.Actor.Session.Selected is not { } current || current.Id != changed.Identity.Character.Id) return null;
                    var body = TownPackets.Actor(current, changed.Identity.PvpGrade, changed.Identity.Channel,
                            adventureName: changed.Identity.AdventureName,
                            sceneState: changed.Identity.Phase is SessionPhase.Dungeon or SessionPhase.Settlement
                                ? ActorSceneState.Dungeon : ActorSceneState.Town, premiumPcRoom: changed.Identity.PremiumPcRoom, returningAdventurerType: changed.Actor.Session.ReturningAdventurerType, marriage: context.MarriageAppearance);
                    actorPrepared = true;
                    return body;
                }
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.USERINFO, 65520, PrepareActor,
                    "party_frame_actor", Guard, allowShorter: true);
                context.Sender.Post(0, (ushort)NotiPacketType.PARTY_INFO, PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings), "party_frame_members", () => actorPrepared && Guard());
                return;
            }
            if (notice.Kind == PartyNoticeKind.SceneChanged && !joiningExisting)
            {
                // 只恢复切区者的队伍栏；重复Actor会替换客户端成员引用并触发入队音效。
                Post(NotiPacketType.PARTY_INFO, PartyPackets.Information(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, false, party.Settings), "party_scene_info");
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO, Realtime(), "party_scene_realtime");
                return;
            }
            if (notice.Kind == PartyNoticeKind.LeaderChanged && !joiningExisting)
            {
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_host");
                Post(NotiPacketType.PARTY_INFO, PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings), "party_leader_info");
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO, Realtime(), "party_leader_realtime");
                return;
            }
            if (notice.Kind == PartyNoticeKind.Updated && notice.Recipient.Actor.Session.PartyDungeon is not null)
            {
                // 副本中离队只更新名册，不能重建幸存者Actor或用城镇100%覆盖战斗血蓝。
                Post(NotiPacketType.PARTY_INFO, PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings), "party_dungeon_members");
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_dungeon_members_host");
                return;
            }
            bool fullUpdate = notice.Kind == PartyNoticeKind.Updated || joiningExisting;
            if (fullUpdate)
            {
                foreach (var member in party.Members)
                    if (member.Actor.Session.PublicCharacter(member.Actor.Character.Id) is { } current) Actor(current);
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
                    PartyPackets.Realtime(party.Members.Select(m => (m.Actor.Character.Id, m.Slot)).ToArray()), "party_realtime");
            }
            byte[] Endpoints() => PartyPackets.Endpoints(party.Members.Where(m => m.Actor.Session.PartyEndpoint is not null)
                .Select(m => new PartyEndpointRow(m.Actor.Character.Id, m.Actor.Session.PartyEndpoint!, m.Actor.Session.PeerAccount)).ToArray());
            if (fullUpdate || notice.Kind == PartyNoticeKind.Endpoints)
            {
                Post(NotiPacketType.USER_UDP_IP_PORT, Endpoints(), "party_endpoints");
            }
            if (notice.Kind == PartyNoticeKind.Endpoints) return;
            // 原生WALKOUT先按旧槽查Actor；清名册后再通知会静默。两帧共用原接收者守卫。
            if (notice.Kind == PartyNoticeKind.Removed && notice.RemovalReason == PartyRemovalReason.Kicked)
                Post(NotiPacketType.WALKOUT, PartyPackets.Kicked(notice.Recipient.Slot), "party_kicked");
            byte channelNumber = checked((byte)channel.Number);
            byte[] roster = PartyPackets.Information(party.Id, channel.ServerIndex, channelNumber, members,
                party.Leader, notice.Kind == PartyNoticeKind.Removed, party.Settings);
            if (joiningExisting)
            {
                var reinstall = PartyPackets.JoiningExisting(party.Id, channel.ServerIndex, channelNumber, members, party.Leader, party.Settings);
                // 发送时复核，避免同一入队的后续更新再清一次本队。
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.PARTY_INFO, reinstall.Length,
                    () => context.PartyJoinRosterPending(membership) ? reinstall : roster, "party_info", Guard,
                    allowShorter: true, written: () => context.PartyJoinRosterWritten(membership));
            }
            else Post(NotiPacketType.PARTY_INFO, roster, "party_info");
            if (fullUpdate)
            {
                // 成员增减后的名册可替换成员对象，端点和血条必须安装到最终对象。
                Post(NotiPacketType.USER_UDP_IP_PORT, Endpoints(), "party_endpoints_after_roster");
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
                    PartyPackets.Realtime(party.Members.Select(m => (m.Actor.Character.Id, m.Slot)).ToArray()), "party_realtime_after_roster");
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_host");
            }
        }
    }
}
