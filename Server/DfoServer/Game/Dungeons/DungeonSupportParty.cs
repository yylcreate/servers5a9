using System.Collections.Immutable;

namespace DfoServer.Game.Dungeons;

// 支援占用队伍显示槽，但不成为在线成员、加载屏障或结算参与者。
internal sealed record DungeonSupportMember(byte Slot, DungeonPlannedMonster Actor)
{
    public ushort ObjectKey => Actor.ObjectKey;
    public int BaseId => Actor.AiCharacter!.Id;
    public AccountSupportCharacter? Source { get; init; }
}

internal static class DungeonSupportParty
{
    // 资料只取本局已授权名册；对象key、固定模板及任意离线角色ID均不是查询权限。
    public static AccountSupportCharacter? FindCharacter(ImmutableArray<DungeonSupportMember> members, ushort characterId)
    {
        if (characterId == 0 || members.IsDefault || members.Length > 3) return null;
        AccountSupportCharacter? found = null;
        foreach (var member in members)
        {
            if (member.Source?.Character.Id != characterId) continue;
            if (found is not null || member.Slot >= 4 || !IsCompanion(member.Actor) ||
                !ReferenceEquals(member.Source, member.Actor.AccountSupport)) return null;
            found = member.Source;
        }
        return found;
    }

    public static ImmutableArray<DungeonSupportMember> Arrange(IEnumerable<byte> playerSlots,
        IEnumerable<DungeonPlannedMonster> companions)
    {
        var players = playerSlots.ToArray();
        if (players.Length is < 1 or > 4 || players.Any(slot => slot >= 4) ||
            players.Distinct().Count() != players.Length)
            throw new ArgumentException("真人成员槽必须唯一且位于四人队伍内", nameof(playerSlots));
        var actors = companions.ToArray();
        if (actors.Any(actor => !IsCompanion(actor) || actor.ObjectKey == 0) ||
            actors.Select(actor => actor.ObjectKey).Distinct().Count() != actors.Length)
            throw new ArgumentException("支援名册只能绑定本局唯一的专用友方演员", nameof(companions));
        var free = Enumerable.Range(0, 4).Select(slot => (byte)slot).Except(players).ToArray();
        return [.. actors.OrderBy(actor => actor.ObjectKey).Take(free.Length)
            .Select((actor, index) => new DungeonSupportMember(free[index], actor) { Source = actor.AccountSupport })];
    }

    internal static bool IsCompanion(DungeonPlannedMonster actor) => actor is
        { IsFriendly: true, IsBlocking: false, CanReportDeath: false, AiCharacter: { Faction: "[character]" } source } &&
        DungeonCompanion.IsCompanionRow(source.Id) && (actor.AccountSupport is not { } account ||
            account.Character.Id != 0 && !account.Character.IsPvpPrivate &&
            AccountSupportCharacter.AiFor(account.Character.Job, account.Character.GrowType) == account.AiKind &&
            source.Id == DungeonCompanion.BaseId(account.AiKind) && actor.MonsterId == account.TemplateId &&
            actor.CandidateLevel == account.Character.Level);
}
