using System.Buffers.Binary;
using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Network.Builders;

internal static class DazzlementTowerPackets
{
    // 006F8F20 的 type0 读取 u8(0)/i32(clearedFloors,+68)/u8(allCleared,+6C)/i32(usedToday,+70)/u8(hasUnclaimedWeekly,+78)。
    public static byte[] State(byte usedToday, int clearedFloors = 0, byte allCleared = 0, byte hasUnclaimedWeekly = 0)
    {
        if (usedToday > 1 || clearedFloors < 0 || allCleared > 1 || hasUnclaimedWeekly > 1)
            throw new InvalidDataException("眩惑日准入或层进度状态越界");
        using var stream = new MemoryStream(11);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)0);
        writer.Write(clearedFloors);
        writer.Write(allCleared);
        writer.Write((int)usedToday);
        writer.Write(hasUnclaimedWeekly);
        return stream.ToArray();
    }

    // 006F8F20 的 type3 依次读取 type0(10B) + type1(slotCount:u8 + 4*(claimed:u8,unlocked:u8,itemId:u32,itemCount:u32))
    // + type2(stashCount:u16 + N*(itemId:u32[0xFFFFFFFF=空],itemCount:u32))。
    internal static DazzlementProgressView ToDefaultView(DazzlementTowerProgress progress, DazzlementTowerAdmission period, byte usedToday)
    {
        var effective = progress.ForPeriod(period.Week);
        bool hasUnclaimedWeekly = effective.Week < period.Week && effective.HasUnclaimedUnlockedReward;
        var slotViews = ImmutableArray.CreateBuilder<DazzlementSelectSlotView>(DazzlementTowerCatalog.SelectSlotCount);
        slotViews.Add(new(
            Claimed: effective.BasicRewardClaimed,
            Unlocked: effective.BasicRewardCount > 0,
            ItemId: effective.BasicRewardCount > 0 ? 10307465 : 0,
            ItemCount: effective.BasicRewardCount));
        foreach (var slot in effective.Slots)
            slotViews.Add(new(slot.Claimed, slot.Unlocked, slot.ItemId, slot.ItemCount));
        return new(
            ClearedFloors: effective.ClearedFloors,
            AllCleared: effective.ClearedFloors >= 7,
            UsedToday: usedToday,
            HasUnclaimedWeeklySettlement: hasUnclaimedWeekly,
            Slots: slotViews.MoveToImmutable(),
            Stash: effective.Stash);
    }

    public static byte[] StateFull(DazzlementProgressView progress)
    {
        if (progress.UsedToday > 1 || progress.ClearedFloors < 0 || progress.Slots.Length != DazzlementTowerCatalog.SelectSlotCount)
            throw new InvalidDataException("眩惑完整状态载荷非法");
        using var stream = new MemoryStream(1 + 10 + 1 + 4 * 10 + 2 + progress.Stash.Length * 8);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)3);
        writer.Write(progress.ClearedFloors);
        writer.Write((byte)(progress.AllCleared ? 1 : 0));
        writer.Write((int)progress.UsedToday);
        writer.Write((byte)(progress.HasUnclaimedWeeklySettlement ? 1 : 0));

        writer.Write((byte)progress.Slots.Length);
        foreach (var slot in progress.Slots)
        {
            writer.Write((byte)(slot.Claimed ? 1 : 0));
            writer.Write((byte)(slot.Unlocked ? 1 : 0));
            writer.Write(checked((uint)slot.ItemId));
            writer.Write(checked((uint)slot.ItemCount));
        }

        writer.Write(checked((ushort)progress.Stash.Length));
        foreach (var entry in progress.Stash)
        {
            if (entry.IsEmpty)
            {
                writer.Write(uint.MaxValue);
                writer.Write(0u);
            }
            else
            {
                writer.Write(checked((uint)entry.ItemId));
                writer.Write(checked((uint)entry.Count));
            }
        }
        return stream.ToArray();
    }

    // 006F96E0 注册 NOTI 1606 -> 006F9480：u32 stashIndex + u32 itemId + u32 itemCount（12B）。
    public static byte[] UpdateInventorySlot(int stashIndex, int itemId, int itemCount)
    {
        if (stashIndex < 0) throw new InvalidDataException("眩惑储物箱索引非法");
        using var stream = new MemoryStream(12);
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((uint)stashIndex));
        writer.Write(itemId <= 0 ? uint.MaxValue : checked((uint)itemId));
        writer.Write(itemId <= 0 ? 0u : checked((uint)itemCount));
        return stream.ToArray();
    }

    // 006F96E0 注册 NOTI 1607 -> 006F8070：u32 clearTimeMs + u32 clearedFloor + u8 dropCount + dropCount*(u32 itemId, u32 itemCount)。
    public static byte[] ClearReward(uint clearTimeMilliseconds, int clearedFloor, IReadOnlyList<(int ItemId, int Count)> items)
    {
        if (clearedFloor <= 0 || items.Count > byte.MaxValue || items.Any(row => row.ItemId <= 0 || row.Count <= 0))
            throw new InvalidDataException("眩惑通关通知载荷非法");
        using var stream = new MemoryStream(9 + items.Count * 8);
        using var writer = new BinaryWriter(stream);
        writer.Write(clearTimeMilliseconds);
        writer.Write(checked((uint)clearedFloor));
        writer.Write(checked((byte)items.Count));
        foreach (var (itemId, count) in items)
        {
            writer.Write(checked((uint)itemId));
            writer.Write(checked((uint)count));
        }
        return stream.ToArray();
    }

    // 006F96E0 注册 NOTI 1608 -> 006F8390：count:u8，逐项长度前缀名称及 job:u8。
    public static byte[] Bindings(DazzlementTowerBindingNotice notice)
    {
        var members = notice.Bindings.Where(row => row.CharacterId is not null).ToArray();
        if (members.Length > DazzlementTowerState.CharacterLimit || members.Any(row => row.Name.Length == 0 || row.Job > 15))
            throw new InvalidDataException("眩惑绑定通知的角色名单非法");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((byte)members.Length));
        foreach (var member in members)
        {
            PacketEncoding.WriteString(writer, member.Name);
            writer.Write(member.Job);
        }
        return stream.ToArray();
    }

    // 006F96E0 注册 NOTI 1609 -> 006F9520：u8 slotIndex(0..3) + 10B SelectSlot(claimed:u8, unlocked:u8, itemId:u32, itemCount:u32)。
    public static byte[] UpdateSelectSlot(byte slotIndex, DazzlementSelectSlotView slot)
    {
        if (slotIndex >= DazzlementTowerCatalog.SelectSlotCount)
            throw new InvalidDataException("眩惑选择槽索引越界");
        using var stream = new MemoryStream(11);
        using var writer = new BinaryWriter(stream);
        writer.Write(slotIndex);
        writer.Write((byte)(slot.Claimed ? 1 : 0));
        writer.Write((byte)(slot.Unlocked ? 1 : 0));
        writer.Write(checked((uint)slot.ItemId));
        writer.Write(checked((uint)slot.ItemCount));
        return stream.ToArray();
    }

    // 006F96E0 注册 CMD 1592 ACK -> 006F84C0：成功=[1]，失败=[0, u16 err]（err=0x7B 提示未验证二级密码，其余提示领取失败 (%d)）。
    public static byte[] ClaimReplySuccess() => [1];

    public static byte[] ClaimReplyError(ushort error)
    {
        if (error == 0) throw new InvalidDataException("眩惑领奖失败码不能为 0");
        byte[] buffer = new byte[3];
        buffer[0] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1, 2), error);
        return buffer;
    }

    // 006F6980 发送 CMD 1592 C2S（33B）：u8 count(4) + 4 * (i32 stashSlotIndex, u32 itemId)。
    public static bool TryParseClaimRequest(ReadOnlySpan<byte> body, out ImmutableArray<DazzlementRewardSelection> selections)
    {
        selections = [];
        if (body.Length != 1 + DazzlementTowerCatalog.SelectSlotCount * 8 ||
            body[0] != DazzlementTowerCatalog.SelectSlotCount)
            return false;
        var builder = ImmutableArray.CreateBuilder<DazzlementRewardSelection>(DazzlementTowerCatalog.SelectSlotCount);
        int offset = 1;
        for (int i = 0; i < DazzlementTowerCatalog.SelectSlotCount; i++)
        {
            int stashSlot = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(offset, 4));
            uint rawItemId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(offset + 4, 4));
            if (rawItemId > int.MaxValue) return false;
            builder.Add(new(stashSlot, (int)rawItemId));
            offset += 8;
        }
        selections = builder.MoveToImmutable();
        return true;
    }
}
