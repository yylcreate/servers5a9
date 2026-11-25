using System.Buffers.Binary;
using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Skills;

internal sealed record DungeonSkillSwitchInput(
    ushort CharacterId,
    Guid InstanceId,
    ushort SkillId,
    byte Job,
    byte GrowType,
    byte Level,
    byte ActiveSkillContext,
    byte EquipmentSlotFlags,
    long ExpertContractExpiresAt,
    long EnteredAt,
    ImmutableArray<CharacterSkill> LearnedSkills,
    ImmutableArray<InventoryItem> WornEquipment,
    ImmutableArray<LocatedSkillSwitchItem> RegisteredEquipment,
    ImmutableArray<InventoryItem> QuickSlotEquipment,
    ImmutableArray<InventoryItem> EquippedRunes)
{
    public const int MaximumResultBytes = 4096;
    byte[]? preparedResult;

    public byte[]? ReadPreparedResult() => Volatile.Read(ref preparedResult);

    public bool TryRememberPreparedResult(ReadOnlySpan<byte> body)
    {
        // 结果仅供原角色恢复客户端施放读取，不进入服务端计算或存档。
        if (body.Length is < 8 or > MaximumResultBytes || (body.Length & 3) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(body[6..]) != 0) return false;
        int learned = BinaryPrimitives.ReadUInt16LittleEndian(body);
        if (learned == 0 || !LearnedSkills.Any(skill => skill.Id == SkillId && skill.Level == learned) ||
            BinaryPrimitives.ReadUInt16LittleEndian(body[2..]) == 0) return false;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
        int last = 0;
        var data = body[8..];
        for (int i = 0; i < count; i++)
        {
            if (data.Length < 4) return false;
            int index = BinaryPrimitives.ReadUInt16LittleEndian(data);
            int stage = data[2];
            int pairs = data[3];
            int key = index * 2 + stage;
            if (index == 0 || stage > 1 || pairs == 0 || key <= last || data.Length < 4 + pairs * 8)
                return false;
            for (int j = 0; j < pairs * 2; j++)
                if (!float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(data[(4 + j * 4)..]))) return false;
            data = data[(4 + pairs * 8)..];
            last = key;
        }
        if (!data.IsEmpty) return false;
        return Interlocked.CompareExchange(ref preparedResult, body.ToArray(), null) is null;
    }

    public static DungeonSkillSwitchInput? Capture(Character character, Guid instanceId, long enteredAt)
    {
        var registered = character.SkillSwitchInventory;
        if (registered.SkillId == 0) return null;

        // 登记件和当时穿戴都保留。资格由原生按部位判定，登记件被拒绝后仍可回退。
        var worn = character.Inventory.Items
            .Where(item => item.Position.List == InventoryListType.Equipment &&
                item.Position.Index is >= 0 and <= SkillSwitchInventoryState.MaximumEquipmentPart and not 30 &&
                !item.IsExpired(enteredAt))
            .OrderBy(item => item.Position.Index)
            .ToImmutableArray();
        var registeredEquipment = registered.Locate(character.Inventory)
            .Where(entry => !entry.Item.IsExpired(enteredAt) &&
                (entry.CanRestoreFromCharacterInfo || entry.Item.Position.List == InventoryListType.Equipment &&
                    (entry.Binding.EquipmentPart, entry.Slot) is (12, 24) or (9, 11) or (26, 33)))
            .ToImmutableArray();

        var learning = character.Learning;
        var skills = learning.Initialized
            ? learning.Trees.Single(tree => tree.Context == learning.ActiveContext).Skills
                .Select(skill => new CharacterSkill(skill.Id, skill.Level)).ToImmutableArray()
            : character.Skills.ToImmutableArray();
        // 原生按快捷格顺序查询第一个纹章，保留其位置和当时的耐久。
        var quickSlots = character.Inventory.Items
            .Where(item => item.Core.Kind == ItemKind.Equipment &&
                QuickSlotEquipmentRules.IsQuickSlot(item.Position) && !item.IsExpired(enteredAt))
            .OrderBy(item => item.Position.Index)
            .ToImmutableArray();
        var runes = character.Inventory.Items
            .Where(item => ItemSlotBoundService.IsEquippedRune(item.Position) &&
                !item.IsExpired(enteredAt) &&
                worn.Any(parent => parent.Core.Kind == ItemKind.Talisman &&
                    parent.Position.Index == ItemSlotBoundService.TalismanEquipmentStart +
                        (item.Position.Index - ItemSlotBoundService.EquippedRuneStart) / 3))
            .OrderBy(item => item.Position.Index)
            .ToImmutableArray();
        return new(character.Id, instanceId, registered.SkillId, character.Job, character.GrowType,
            character.Level, learning.ActiveContext, character.EquipmentSlotFlags, learning.ExpertContractExpiresAt,
            enteredAt, skills, worn, registeredEquipment, quickSlots, runes);
    }
}
