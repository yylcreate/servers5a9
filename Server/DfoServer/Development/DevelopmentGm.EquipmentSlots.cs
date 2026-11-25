using System.Globalization;
using System.Collections.Immutable;
using DfoServer.Game.Quests;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Session;

namespace DfoServer.Development;

// 扩展装备栏（characters.equipment_slot_flags）：只读查询，或按位或开启辅助装备1/魔法石2/耳环16。
// 写入复用背包提交（revision、owner 与 equipment_slot_flags 原值复核），在游戏中的角色拒绝，须先回到选角；
// 光环外观8与宠物幻化32由各自道具开栏，GM 不开放。
internal static partial class DevelopmentGm
{
    const string EquipmentSlotUsage = "用法：equip-slots <角色> [位掩码]（位掩码只能由 1 辅助装备、2 魔法石、16 耳环按位或组成，例如 19 全开；8 光环与 32 宠物幻化不开放）";

    static string ExecuteEquipmentSlots(ICharacterRepository repository, AccountOwners owners, GameSession? live, DevelopmentRequest request, DevelopmentCatalog? catalog)
    {
        if (request.Args.Length == 0)
        {
            var current = live is not null ? live.InspectCharacter(request.Name) :
                WithLease(owners, request.Account, lease => LoadByName(repository, lease, request.Name));
            return DescribeEquipmentSlots(current, 0, false);
        }
        if (!int.TryParse(request.Args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int mask) || mask is <= 0 or > 255)
            throw new InvalidDataException(EquipmentSlotUsage);
        if ((mask & ~InventoryMoveService.ExpansionSlotFlags) != 0)
            throw new InvalidDataException(EquipmentSlotUsage);
        if (catalog is null) throw new InvalidOperationException("开槽任务资源未装配");
        var quests = catalog.Quests;
        CharacterProgressEdit Plan(Character character)
        {
            var requested = new HashSet<int>();
            int found = 0;
            foreach (var quest in quests.All)
            {
                if (!QuestCharacterReward.TryScalar(quest, out var index) || !MatchesJob(quest, character.Job)) continue;
                int bit = index switch { 0 => 1, 1 => 2, _ => 16 };
                if ((mask & bit) == 0) continue;
                found |= bit;
                requested.Add(quest.Id);
            }
            if (found != mask) throw new InvalidDataException("当前资源缺少对应的开槽任务");
            var ids = QuestChainIds(catalog, requested, character.Job)
                .Where(id => quests.TryGet(id, out var quest) && !CyclicQuestGrade(quest.Grade)).ToImmutableArray();
            return new(CharacterProgressField.QuestAdd, request.Account, character.Name, ids[0], 0) { Quests = ids };
        }
        (Character updated, byte before, bool changed) Apply(Character character, Func<CharacterProgressEdit, Character> submit)
        {
            var edit = Plan(character);
            if ((character.EquipmentSlotFlags & mask) == mask && edit.QuestIds.All(character.CompletedQuests.Contains) &&
                !character.ActiveMainQuests.Any(active => edit.QuestIds.Contains(active.QuestId)))
                return (character, character.EquipmentSlotFlags, false);
            var updated = submit(edit);
            if (!edit.QuestIds.All(updated.CompletedQuests.Contains) || updated.ActiveMainQuests.Any(active => edit.QuestIds.Contains(active.QuestId)))
                throw new InvalidOperationException("开槽任务链已提交，但任务记录回读不一致");
            return (updated, character.EquipmentSlotFlags, true);
        }
        var result = live is not null
            ? Apply(live.InspectCharacter(request.Name), edit => live.UpdateProgress(edit, requireUnselected: true))
            : WithLease(owners, request.Account, lease => Apply(LoadByName(repository, lease, request.Name),
                edit => repository.UpdateProgress(lease, edit)));
        if ((result.updated.EquipmentSlotFlags & mask) != mask) throw new InvalidOperationException("开槽任务已提交，但槽位回读不一致");
        return DescribeEquipmentSlots(result.updated, (byte)(result.updated.EquipmentSlotFlags & ~result.before), true, result.changed);
    }

    static string DescribeEquipmentSlots(Character character, byte added, bool write, bool changed = false) => Ok(new
    {
        name = character.Name, rev = character.Revision, flags = (int)character.EquipmentSlotFlags, added = (int)added,
        changed,
        slots = new
        {
            support = (character.EquipmentSlotFlags & InventoryMoveService.SupportSlotFlag) != 0,
            magicStone = (character.EquipmentSlotFlags & InventoryMoveService.MagicStoneSlotFlag) != 0,
            earring = (character.EquipmentSlotFlags & InventoryMoveService.EarringSlotFlag) != 0,
            aura = (character.EquipmentSlotFlags & InventoryCreatureSkinService.AuraUnlockFlag) != 0,
            creatureSkin = (character.EquipmentSlotFlags & InventoryCreatureSkinService.UnlockFlag) != 0
        },
        note = write ? (changed ? "已提交；客户端重新选择角色后由 Player 包刷新装备栏" : "所选装备栏及任务链都已完成") : null
    });
}
