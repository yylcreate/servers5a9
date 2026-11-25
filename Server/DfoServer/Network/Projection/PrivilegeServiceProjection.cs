using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class PrivilegeServiceProjection
{
    public static async Task SelectionAsync(GameConnectionContext context, DfoServer.Game.Characters.CharacterRosterSnapshot selection)
    {
        if (context.Session.CapturePrivilegeSelection(selection) is not { } snapshot) return;
        bool Current() => context.Session.CanPublishRoster(snapshot.Selection);
        // 首次选角03B51C00先检查活动2484，再查009789A0资格缓存。
        // 此入口仅用于新连接首份名册；入城仍由TownProjection发布完整活动目录，不能用此最小表刷新城镇。
        await context.NotifyProtected(NotiPacketType.EVENT_INFO,
            SeriaLuckPackets.EventInfoCompressed([PrivilegeServicePackets.WindowEventId], includeSeriaLuck: false),
            "privilege_selection_event", Current);
        // 00978F60只缓存62个槽，不重画选角；目录和资格都必须在NOTI2之前到达。
        await context.Notify(NotiPacketType.PRIVILEGE_SERVICE_BUY_CHARAC_VIEW, PrivilegeServicePackets.Roster(snapshot),
            "privilege_selection_roster", Current);
    }

    public static async Task PostAsync(GameConnectionContext context, DfoServer.Game.Inventory.Models.InventoryCommitReceipt? expected = null,
        bool initialization = false, bool refreshActor = false)
    {
        if (context.Session.CapturePrivilegeService(initialization) is not { } snapshot) return;
        bool Current() => context.Session.CanPublishPrivilegeService(snapshot, initialization) &&
            (expected is null || context.Session.CanPublishInventory(expected));
        using var publication = context.Sender.QueuePublication(Current);
        await context.Notify(NotiPacketType.PRIVILEGE_SERVICE_BUY_CHARAC_VIEW, PrivilegeServicePackets.Roster(snapshot),
            "privilege_character_roster", Current);
        await context.Notify(NotiPacketType.PRIVILEGE_SERVICE_BUY_INFO,
            PrivilegeServicePackets.Information(snapshot.Receipt.Character.Inventory.PrivilegeService, snapshot.At),
            "privilege_service_info", Current);
        // 1721只接受副本队伍槽位（02D97CA0限定0..7），不能把角色UID作为参数。
        // 沿已有Actor协议安装同一已提交资格，城镇购买也能立即生效。
        if (refreshActor)
            await context.Notify(NotiPacketType.USERINFO,
                TownPackets.Actor(context.Session.ReadSkillCharacter(snapshot.Receipt.Character),
                    context.Session.ReadPvpGrade(snapshot.Receipt.Character), context.Channel,
                    utcSeconds: snapshot.At.ToUnixTimeSeconds(), adventureName: context.Session.ReadAdventureName(),
                    sceneState: snapshot.Receipt.Phase is DfoServer.Game.Session.SessionPhase.Dungeon or
                        DfoServer.Game.Session.SessionPhase.Settlement ? ActorSceneState.Dungeon : ActorSceneState.Town,
                    premiumPcRoom: context.Session.PremiumPcRoom,
                    returningAdventurerType: context.Session.ReturningAdventurerType, marriage: context.MarriageAppearance),
                "privilege_actor_committed", Current);
    }
}
