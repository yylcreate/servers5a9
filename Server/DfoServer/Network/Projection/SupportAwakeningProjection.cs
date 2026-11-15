using DfoServer.Game.Chat;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class SupportAwakeningProjection
{
    public static bool TrySend(GameConnectionContext context, ChatSend send)
    {
        byte awakening = SupportAwakening.FromChat(send);
        if (awakening == 0 || context.SupportPartyScene is not { } scene ||
            scene.Receipt.SupportMembers.IsEmpty || !Current()) return false;
        uint sequence = checked(context.SupportCommandSequence + 1);
        byte[] body = DungeonSupportPackets.Awakening(scene.Receipt, scene.Serial, awakening, sequence);
        if (!context.Sender.TryPost(0, DungeonSupportPackets.Opcode, body, "support_awakening", Current))
            throw new IOException("支援觉醒指令入队失败");
        context.SupportCommandSequence = sequence;
        return true;

        bool Current() => context.Session.Phase == SessionPhase.Dungeon &&
            ReferenceEquals(context.SupportPartyScene, scene) &&
            context.Session.CanPublishNativeScene(scene.Receipt);
    }
}
