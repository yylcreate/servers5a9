using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.Network.Builders.Inventory;

namespace DfoServer.Network.Builders;

// 复用本人Player的各原生组件编码；组件分段只用于按目标演员装载，不能替换为AIC档位。
internal static class AccountSupportPackets
{
    public const uint Magic = 0x31534341; // ACS1
    public const int MaximumLength = 48 * 1024;
    public const int ComponentCount = 13;

    public static byte[] Source(FormalDungeonReceipt receipt, uint serial, DungeonSupportMember member,
        AccountSupportCharacter source, CharacterStats attributes, int adventureLevel, DateTimeOffset now,
        MarriageAppearance? marriage = null)
    {
        var character = source.Character;
        if (!receipt.SupportMembers.Contains(member) || member.Source != source || source.AiKind !=
            AccountSupportCharacter.AiFor(character.Job, character.GrowType) ||
            member.BaseId != DungeonCompanion.BaseId(source.AiKind) || character.Id == receipt.Character.Id ||
            character.Revision < 0 || adventureLevel < 0 || !character.Learning.Initialized || source.ReturningAdventurerType > 2)
            throw new InvalidDataException("小号装载必须绑定本局对应职业的实际支援演员及完整存档");
        character.Inventory.Validate();
        character.Learning.Validate();
        character.SkillSwitchInventory.Validate();
        var active = character.Learning.Trees.Single(tree => tree.Context == character.Learning.ActiveContext);
        if (source.QuickSlots.IsDefault || !source.QuickSlots.SequenceEqual(active.Skills.Where(skill => skill.Slot < 12).OrderBy(skill => skill.Slot)))
            throw new InvalidDataException("小号输出准入必须来自当前可见技能栏");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        byte[] scene = DungeonSupportPackets.Roster(receipt, serial);
        writer.Write(scene, 0, DungeonSupportPackets.HeaderLength);
        stream.Position = 0;
        writer.Write(Magic);
        stream.Position = DungeonSupportPackets.HeaderLength;
        writer.Write(member.ObjectKey);
        writer.Write(character.Id);
        writer.Write(character.Revision);
        writer.Write(character.Job);
        writer.Write(character.GrowType);
        writer.Write(character.Level);
        writer.Write(character.EquipmentSlotFlags);
        writer.Write(character.Inventory.Skins.Selected);
        writer.Write(character.CloneTitleItemId);
        writer.Write(adventureLevel);
        PacketEncoding.WriteString(writer, character.Name);
        writer.Write(checked((byte)source.QuickSlots.Length));
        foreach (var skill in source.QuickSlots)
        {
            writer.Write(skill.Slot); writer.Write(skill.Id); writer.Write(skill.Level);
        }
        if(source.AutomaticSkills.IsDefault || source.AutomaticSkills.Length>128 || source.AutomaticSkills.Distinct().Count()!=source.AutomaticSkills.Length ||
            source.AutomaticSkills.Any(id=>!active.Skills.Any(skill=>skill.Id==id && skill.Level>0)))throw new InvalidDataException("自动技能必须属于小号当前已学技能树");
        writer.Write(checked((byte)source.AutomaticSkills.Length));
        foreach(ushort id in source.AutomaticSkills)writer.Write(id);
        writer.Write((byte)ComponentCount);
        WriteComponent(block =>
        {
            byte[] stats = CharacterStatsPackets.Build(attributes, StaminaRecoveryService.Percent(character.Inventory, now));
            block.Write(stats.Length); block.Write(stats);
        });
        WriteComponent(block => EquipmentProtocolWriter.Appearance(block, character.Inventory));
        WriteComponent(block =>
        {
            EquipmentProtocolWriter.Player(block, character.Inventory, now.ToUnixTimeSeconds());
            block.Write(character.CloneTitleItemId);
            EquipmentProtocolWriter.Runes(block, character.Inventory);
        });
        WriteComponent(block => SkillSwitchInventoryPackets.WriteUserInfo(block, character.SkillSwitchInventory,
            character.Inventory, now.ToUnixTimeSeconds()));
        WriteComponent(block => EquipmentProtocolWriter.NameTag(block, character.Inventory, now.ToUnixTimeSeconds()));
        WriteComponent(block =>
        {
            block.Write(character.Learning.TreeWireValue);
            for (int tree = 0; tree < 2; tree++)
            {
                var skills = character.Learning.Trees.Single(row => row.Context == tree).Skills.OrderBy(row => row.Id).ToArray();
                block.Write(checked((byte)skills.Length));
                foreach (var skill in skills) { block.Write(skill.Id); block.Write(skill.Level); }
            }
        });
        WriteComponent(block => SkinStoragePackets.WriteUserInfo(block,
            InventorySkinStorageService.Merged(character.Inventory), now.ToUnixTimeSeconds()));
        WriteComponent(block =>
        {
            character.CollectBox.Validate();
            if (source.CollectBoxes.IsDefault) throw new InvalidDataException("小号收集箱来源未冻结");
            byte selected = source.CollectBoxes.Any(box => box.Index == character.CollectBox.SelectedBox)
                ? character.CollectBox.SelectedBox : source.CollectBoxes.FirstOrDefault()?.Index ?? 0;
            block.Write(checked((byte)source.CollectBoxes.Length));
            foreach (var box in source.CollectBoxes)
                block.Write(CollectBoxPackets.State(box, character.CollectBox, selected, now.ToUnixTimeSeconds()));
        });
        WriteComponent(block =>
        {
            block.Write(TownPackets.ActorIdentityState(character, now.ToUnixTimeSeconds(), marriage, source.AdventureName));
            block.Write(source.PremiumPcRoom ? (byte)1 : (byte)0);
            block.Write(character.BlackDiamondExpiresAt > now.ToUnixTimeSeconds() ? (byte)1 : (byte)0);
            block.Write(source.ReturningAdventurerType);
        });
        WriteComponent(block =>
        {
            if (source.GrowthEquipment.IsDefault || source.GrowthEquipment.Length > 64 ||
                source.GrowthEquipment.Any(id => id <= 0) || source.GrowthEquipment.Distinct().Count() != source.GrowthEquipment.Length ||
                character.Inventory.AccountWallet.ContractExpiry(84) <= now.ToUnixTimeSeconds() && !source.GrowthEquipment.IsEmpty)
                throw new InvalidDataException("小号成长契约附加装备必须来自本局有效来源");
            block.Write(checked((byte)source.GrowthEquipment.Length));
            foreach (int id in source.GrowthEquipment) block.Write(id);
        });
        WriteComponent(block =>
        {
            var pets = character.Inventory.Items.Where(item =>
                item.Position.List == DfoServer.Game.Inventory.Models.InventoryListType.Equipment &&
                item.Position.Index is 26 or 33).OrderBy(item => item.Position.Index).ToArray();
            block.Write(checked((byte)pets.Length));
            foreach (var pet in pets)
            {
                var detail = pet.Creature ?? throw new InvalidDataException("小号已装备宠物缺少详情");
                detail.Validate();
                block.Write(checked((byte)pet.Position.Index));
                block.Write(pet.Core.ItemId);
                InventoryPackets.WriteCreature(block, pet);
                block.Write(detail.SatietyFraction);
                block.Write(detail.FeedEffectExpiresAt);
                block.Write(detail.FeedSkillRecoveryRate);
            }
        });
        WriteComponent(block =>
        {
            var sets = InventoryEchonEquipmentService.Records(character.Inventory);
            if (sets.Length > byte.MaxValue || sets.Select(set => set.Index).Distinct().Count() != sets.Length)
                throw new InvalidDataException("小号艾肯套装索引冲突");
            block.Write(checked((byte)sets.Length));
            foreach (var set in sets)
                block.Write(EchonEquipmentPackets.Set(character.Id, set), sizeof(uint), 8);
        });
        WriteComponent(block =>
        {
            if (source.GuildBenefits.IsDefault || source.GuildBenefits.Length > byte.MaxValue ||
                source.GuildBenefits.Any(benefit => benefit.Type is not (0 or 3 or 5) ||
                    benefit.Value is 0 or > int.MaxValue || benefit.ExpiresUnix < 0 ||
                    benefit.Type == 0 && benefit.ExpiresUnix != 0))
                throw new InvalidDataException("小号公会战斗福利来源无效");
            block.Write(checked((byte)source.GuildBenefits.Length));
            foreach (var benefit in source.GuildBenefits)
            {
                block.Write(benefit.Type);
                block.Write(benefit.Value);
                // 保留入场时冻结的绝对期限；过房重发不能续期，也不能改变原来源包体。
                block.Write(benefit.ExpiresUnix);
            }
        });
        if (stream.Length > MaximumLength) throw new InvalidDataException("小号原生组件超出单包上限");
        return stream.ToArray();

        void WriteComponent(Action<BinaryWriter> write)
        {
            long lengthPosition = stream.Position;
            writer.Write(0);
            write(writer);
            long end = stream.Position;
            stream.Position = lengthPosition;
            writer.Write(checked((int)(end - lengthPosition - sizeof(int))));
            stream.Position = end;
            if (end > MaximumLength) throw new InvalidDataException("小号原生组件超出单包上限");
        }
    }
}
