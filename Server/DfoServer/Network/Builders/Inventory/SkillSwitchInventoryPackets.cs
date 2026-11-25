using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Skills;

namespace DfoServer.Network.Builders.Inventory;

internal static class SkillSwitchInventoryPackets
{
    public const ushort DungeonEntryOpcode = 0x7FF5;

    public static byte[] Ack() => [];

    public static byte[] Delta(
        SkillSwitchInventoryState state,
        InventorySnapshot inventory,
        IEnumerable<byte> equipmentParts) => Delta(state.Locate(inventory), equipmentParts);

    public static byte[] Delta(
        IEnumerable<LocatedSkillSwitchItem> located,
        IEnumerable<byte> equipmentParts)
    {
        byte[] parts = equipmentParts.Distinct().Order().ToArray();
        if (parts.Length > byte.MaxValue ||
            parts.Any(part => part > SkillSwitchInventoryState.MaximumEquipmentPart))
            throw new InvalidDataException("Buff强化登记差量部位无效");
        var byPart = located.ToDictionary(item => item.Binding.EquipmentPart);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((byte)parts.Length));
        foreach (byte part in parts)
        {
            if (byPart.TryGetValue(part, out LocatedSkillSwitchItem item))
            {
                writer.Write((byte)1);
                writer.Write(part);
                writer.Write(item.ListType);
                writer.Write(item.Slot);
            }
            else
            {
                writer.Write((byte)0);
                writer.Write(part);
                writer.Write(SkillSwitchInventoryState.EmptyListType);
                writer.Write(SkillSwitchInventoryState.EmptySlot);
            }
        }
        return stream.ToArray();
    }

    public static byte[] AllData(SkillSwitchInventoryState state, InventorySnapshot inventory)
    {
        state.Validate();
        LocatedSkillSwitchItem[] located = state.Locate(inventory)
            .OrderBy(item => item.Binding.EquipmentPart).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(state.SkillId);
        writer.Write(checked((byte)located.Length));
        foreach (var item in located)
        {
            writer.Write((byte)1);
            writer.Write(item.Binding.EquipmentPart);
            writer.Write(item.ListType);
            writer.Write(item.Slot);
        }
        return stream.ToArray();
    }

    public static void WriteUserInfo(
        BinaryWriter writer,
        SkillSwitchInventoryState state,
        InventorySnapshot inventory,
        long utcSeconds)
    {
        state.Validate();
        LocatedSkillSwitchItem[] located = state.Locate(inventory)
            .Where(item => item.CanRestoreFromCharacterInfo)
            .OrderBy(item => item.Binding.EquipmentPart).ToArray();
        writer.Write(state.SkillId);
        writer.Write(checked((byte)located.Length));
        foreach (var entry in located)
        {
            writer.Write((byte)0);
            writer.Write(entry.ListType);
            writer.Write(entry.Slot);
            ItemCore core = EffectiveCore(entry.Item, utcSeconds);
            ItemListProtocolWriter.Write(writer, entry.Item.Position.Index, core);
            if (entry.ListType == (byte)InventoryListType.Avatar ||
                entry.ListType == (byte)InventoryListType.Equipment &&
                entry.Binding.EquipmentPart <= 11)
            {
                ItemListProtocolWriter.WriteAvatarSockets(writer, entry.Item.Avatar);
                ItemListProtocolWriter.WriteAvatarColors(writer, entry.Item.Avatar);
            }
        }
    }

    // 此正文供副本内的登记计算读取，不走客户端库存安装或普通登记位置通知。
    public static byte[] DungeonEntry(DungeonSkillSwitchInput input, ulong requestNonce, bool includePrepared = false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(includePrepared ? "DSW2"u8 : "DSW1"u8);
        writer.Write(input.CharacterId);
        writer.Write(input.SkillId);
        writer.Write(input.InstanceId.ToByteArray());
        writer.Write(input.EnteredAt);
        writer.Write(input.ExpertContractExpiresAt);
        writer.Write(input.Job);
        writer.Write(input.GrowType);
        writer.Write(input.Level);
        writer.Write(input.ActiveSkillContext);
        writer.Write(input.EquipmentSlotFlags);
        writer.Write(checked((byte)input.LearnedSkills.Length));
        writer.Write(includePrepared ? (byte)0 : checked((byte)input.WornEquipment.Length));
        writer.Write(includePrepared ? (byte)0 : checked((byte)input.RegisteredEquipment.Length));
        writer.Write(includePrepared ? (byte)0 : checked((byte)input.QuickSlotEquipment.Length));
        writer.Write(includePrepared ? (byte)0 : checked((byte)input.EquippedRunes.Length));
        writer.Write(requestNonce);
        foreach (var skill in input.LearnedSkills)
        {
            writer.Write(skill.Id);
            writer.Write(skill.Level);
        }
        if (includePrepared)
        {
            if (input.ReadPreparedResult() is { } prepared) writer.Write(prepared);
        }
        else
        {
            // 旧客户端仍读取入场物品，由原协议保留其来源和附加数据。
            foreach (var item in input.WornEquipment)
                WriteDungeonItem(writer, item, checked((byte)item.Position.Index));
            foreach (var entry in input.RegisteredEquipment)
                WriteDungeonItem(writer, entry.Item, entry.Binding.EquipmentPart);
            foreach (var item in input.QuickSlotEquipment)
                WriteDungeonItem(writer, item, checked((byte)item.Position.Index));
            foreach (var item in input.EquippedRunes)
                WriteDungeonItem(writer, item, checked((byte)item.Position.Index));
        }
        return stream.ToArray();
    }

    static void WriteDungeonItem(BinaryWriter writer, InventoryItem item, byte part)
    {
        writer.Write(part);
        writer.Write((byte)item.Position.List);
        writer.Write(item.Uid);
        writer.Write(item.Avatar is not null);
        // 快照只创建施放用的临时物品。服务端已经按入场时刻确定资格，临时副本整个实例有效。
        var source = item.Core with { ExpireTime = 0 };
        if (item.Avatar is not null) source = source with { Value = 0 };
        if (item.Creature is not null) source = source with { Marker16 = 0 };
        ItemListProtocolWriter.Write(writer, item.Position.Index, source);
        if (item.Avatar is { } avatar)
        {
            ItemListProtocolWriter.WriteAvatarSockets(writer, avatar);
            ItemListProtocolWriter.WriteAvatarColors(writer, avatar);
        }
    }

    static ItemCore EffectiveCore(InventoryItem item, long utcSeconds)
    {
        if (item.Avatar is not null)
            return item.Core with { Value = item.RemainingSeconds(utcSeconds) };
        if (item.Creature is not null)
            return item.Core with { Marker16 = item.RemainingSeconds(utcSeconds) };
        if (item.Core.IsRental)
            return item.Core with { ExpireTime = item.RemainingSeconds(utcSeconds) };
        return item.Core;
    }
}
