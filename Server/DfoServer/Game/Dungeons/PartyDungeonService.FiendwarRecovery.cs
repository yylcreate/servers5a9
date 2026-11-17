using DfoServer.Game.Session;

namespace DfoServer.Game.Dungeons;

internal sealed partial class PartyDungeonService
{
    internal PartyDungeonNotice[] ReturnFiendwarDefeat(GameSession reporter, PartyDungeonInstance instance) => instance.Execute(members =>
    {
        if (!members.Any(member => ReferenceEquals(member.Actor.Session, reporter)) ||
            !members.ToHashSet().SetEquals(instance.Members) ||
            members.Any(member => !member.Actor.Session.CanReturnFiendwarDefeat(instance.Id))) return [];
        // 原固定全组共用退出事务；任何一个成员SQL失败时，一个Run/次数/截止都不安装。
        var notices = Exit(store, members, PartyDungeonExitKind.FiendwarDefeat);
        if (notices.Length == 0) return [];
        instance.CompleteFiendwarReturn(members);
        return notices;
    });
}
