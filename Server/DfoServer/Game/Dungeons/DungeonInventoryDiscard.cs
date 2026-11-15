using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using System.Collections.Immutable;

namespace DfoServer.Game.Dungeons;

internal sealed record DungeonInventoryDiscardOrigin(InventoryItem Source, uint Count, long ExpectedRevision);
internal sealed record DungeonInventoryDiscardPreparation(Character Expected, InventoryDiscardPlan Plan, DungeonGroundObject Ground)
{
    internal DungeonInventoryKeyAllocation? Allocation { get; init; }
}

// 只由服务端已冻结集合确定键；凭证不接受客户端指定key，仓储纯验证，不反查在线Ground。
internal sealed class DungeonInventoryKeyAllocation
{
    readonly ImmutableHashSet<ushort> blocked;
    readonly bool wrap;
    internal uint OriginalCursor { get; }
    internal DungeonRunIdentity Identity { get; }
    internal uint Key { get; }
    internal uint ReservedThrough { get; }
    DungeonInventoryKeyAllocation(uint cursor, DungeonRunIdentity identity, ImmutableHashSet<ushort> blocked, bool wrap, uint key)
    {
        OriginalCursor = cursor; Identity = identity; this.blocked = blocked; this.wrap = wrap; Key = key;
        // 仍有同Run高位静态掉落要消费已预留上界，回绕不能降低持久高水位。
        ReservedThrough = Math.Max(cursor, key + 1);
    }
    internal static DungeonInventoryKeyAllocation? Create(uint cursor, DungeonRunIdentity identity, IEnumerable<ushort> occupied, bool wrap)
    {
        if (cursor is < 1 or > 65536 || identity.InstanceId == Guid.Empty || identity.Epoch <= 0) return null;
        var blocked = occupied.Where(key => key is > 0 and < ushort.MaxValue).ToImmutableHashSet();
        uint key = Select(cursor, identity.CharacterId, blocked, wrap);
        return key == 0 ? null : new(cursor, identity, blocked, wrap, key);
    }
    internal bool Matches(Character expected, DungeonGroundObject ground) =>
        expected.DungeonState is { } state && state.NextObjectKey == OriginalCursor && state.LastAttempt == Identity.TaskAttempt &&
        expected.Id == Identity.CharacterId && ground.DeathIdentity == Identity && ground.Reservation.GroundKey == Key &&
        Key is > 0 and < ushort.MaxValue && Key == Select(OriginalCursor, expected.Id, blocked, wrap) &&
        ReservedThrough == Math.Max(OriginalCursor, Key + 1);
    static uint Select(uint cursor, ushort character, ImmutableHashSet<ushort> blocked, bool wrap)
    {
        for (uint key = Math.Max(CharacterDungeonState.FirstObjectKey, cursor); key < ushort.MaxValue; key++)
            if (key != character && !blocked.Contains((ushort)key)) return key;
        if (wrap)
            for (uint key = CharacterDungeonState.FirstObjectKey; key < Math.Min(cursor, ushort.MaxValue); key++)
                if (key != character && !blocked.Contains((ushort)key)) return key;
        return 0;
    }
}
internal sealed record DungeonInventoryDiscardResult(ushort Error, InventoryResult? Inventory = null, DungeonGroundObject? Ground = null);
