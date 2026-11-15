using System.Collections.Immutable;

namespace DfoServer.Game.Dungeons;

// 支援只占显示位，不成为在线成员、加载屏障或奖励参与者。
internal sealed record DungeonSupportMember(byte Slot, DungeonPlannedMonster Actor)
{
    public ushort ObjectKey => Actor.ObjectKey;
    public int BaseId => Actor.AiCharacter!.Id;
}

internal static class DungeonSupportParty
{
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
            .Select((actor, index) => new DungeonSupportMember(free[index], actor))];
    }

    internal static bool IsCompanion(DungeonPlannedMonster actor) => actor is
        { IsFriendly: true, IsBlocking: false, CanReportDeath: false, AiCharacter: { Faction: "[character]" } source } &&
        DungeonCompanion.IsCompanionRow(source.Id);
}
