using System.Collections.Immutable;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Characters;

// 共享只读目录；按冻结快照计算官方风格战斗力，不持有角色、不访问网络/数据库。
internal sealed class CombatPowerService(ItemCatalog items, CharacterInvestmentMetadataCatalog metadata,
    CharacterStatComputer? stats, CharacterCatalog characters, CollectBoxCatalog? boxes = null,
    EpicCollectionCatalog? epic = null, CollectBoxEntry? nativeEpicBox = null)
{
    public CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot) => Calculate(snapshot, false);

    public CombatPowerResult CalculateReworked(CharacterInvestmentSnapshot snapshot) => Calculate(snapshot, true);

    CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot, bool reworked)
    {
        CharacterStats? level = null;
        try { level = stats?.ComputeLevelBaseStats(snapshot.Job, snapshot.GrowType, snapshot.Level); }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or ArgumentOutOfRangeException or OverflowException)
        { level = null; }
        string profession = "";
        try { profession = characters.Get(snapshot.Job).GrowthOptions.DisplayName(snapshot.GrowType); }
        catch (InvalidDataException) { /* 角色职业暂不可用时仍返回已有战力。 */ }
        var sources = reworked ? new CombatPowerSources(items.Talisman, items.Rune, () => ReadCollectBox(snapshot)) : null;
        return CombatPowerScore.Calculate(snapshot, level, items.Get, metadata.ReadCombatEffects,
            metadata.ReadCombatEnchant, metadata.ReadCombatSetId, metadata.ReadCombatSetTiers, sources)
            with { Profession = profession };
    }

    ImmutableArray<CombatEffectRow> ReadCollectBox(CharacterInvestmentSnapshot snapshot)
    {
        if (boxes is null) return [];
        var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
        if (epic is not null)
        {
            if (nativeEpicBox is null)
            {
                foreach (var slot in boxes.Entries.SelectMany(box => box.Slots))
                    if (snapshot.EpicCollection.Contains(slot.ItemId))
                        rows.AddRange(metadata.ReadCombatCollectBox(slot.Metadata));
            }
            else
            {
                var counts = epic.Entries.Where(entry => snapshot.EpicCollection.Contains(entry.ItemId))
                    .ToLookup(entry => entry.Level);
                foreach (var slot in nativeEpicBox.Slots)
                {
                    int position = slot.Metadata - EpicCollectionCatalog.FirstNativeReward;
                    byte level = (byte)(85 + 5 * (position / EpicCollectionCatalog.BitsPerGrade));
                    int bit = position % EpicCollectionCatalog.BitsPerGrade;
                    if ((counts[level].Count() & (1 << bit)) != 0)
                        rows.AddRange(metadata.ReadCombatCollectBox(slot.Metadata));
                }
            }
            return rows.ToImmutable();
        }
        byte index = snapshot.CollectBox.SelectedBox;
        if (index == 0) index = boxes.Entries[0].Index;
        var box = boxes.Get(index);
        if (box.ResolveExpiration(snapshot.CollectBox.Expiration(index)) <= snapshot.Equipment.ObservedAt)
            return [];
        foreach (var entry in snapshot.CollectBox.Items)
        {
            if (entry.Box != index) continue;
            if (!box.TrySlot(entry.ItemId, out var definition) || definition.PhysicalSlot != entry.PhysicalSlot)
                throw new InvalidDataException("战斗力收集箱格位与数据不符");
            rows.AddRange(metadata.ReadCombatCollectBox(definition.Metadata));
        }
        return rows.ToImmutable();
    }
}
