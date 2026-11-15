using DfoServer.Game.Chat;

namespace DfoServer.Game.Dungeons;

internal static class SupportAwakening
{
    // 完整单字消息才是本人支援指令；不修剪、不解析物品链接或机器命名空间。
    public static byte FromChat(ChatSend send) => Enum.IsDefined((ChatRequestType)send.Type) && send.TextLength == 1
        ? send.Text switch { "1" => (byte)1, "2" => (byte)2, _ => (byte)0 } : (byte)0;
}
