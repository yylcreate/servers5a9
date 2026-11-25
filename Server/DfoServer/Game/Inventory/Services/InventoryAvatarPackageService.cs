using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Game.Settings;
using DfoServer.Game.Currency;

namespace DfoServer.Game.Inventory.Services;

internal sealed class InventoryAvatarPackageService(ItemCatalog items, AvatarPackageCatalog packages,
    GoldLimitCatalog goldLimits, EpicPieceCatalog pieces, GameDebugSettings? debugSettings = null, TimeProvider? clock = null,
    PremiumContractCatalog? contracts = null)
{
    public AvatarPackageDefinition Definition(int itemId) => packages.Get(itemId);

    public InventoryResult Open(Character character, AvatarPackageOpenRequest request, out BoosterReceipt? receipt,
        DateTimeOffset? utcNow = null)
    {
        receipt = null;
        bool shopExpiration = debugSettings?.IgnoreCashShopAbsoluteExpiration == true;
        bool ignoreUsablePeriod = debugSettings?.IgnoreCashShopUsablePeriod == true;
        var now = utcNow ?? (clock ?? TimeProvider.System).GetUtcNow();
        var source = Source(character, request.Slot, request.Count, now);
        if (source is null) return RejectOpen("avatar_package_source");
        var definition = packages.Get(source.Core.ItemId);
        var category = definition.Categories.FirstOrDefault(row => row.Category == request.Category && row.Subcategory == request.Subcategory);
        if (!definition.Available || !definition.AllowsFirstGrowType(character.GrowType) || category is null ||
            !TrySelect(definition, category, request.ItemIds, out var rows, out var equipmentRows, out var materialRows,
                out var creatureRows, out var stackableRows))
            return RejectOpen("avatar_package_selection");
        var (resolvedRows, resolvedChoices) = ResolveCompatibleSelection(character, source.Core.ItemId, definition, category,
            rows, request.Choices);
        // 本批固定整套分类的原生窗口可不发送属性选择段；只采用PVF逐行声明且实际合法的默认值。
        // 明确发送的属性仍由Grant逐项校验，不覆盖玩家选择，也不猜第一个选项。
        if (source.Core.ItemId is >= 491000001 and <= 491000428 && definition.SelectionCount == 0 &&
            resolvedChoices.Length == 0)
        {
            var defaults = new List<AvatarPackageChoice>(resolvedRows.Length);
            foreach (var row in resolvedRows)
            {
                var avatar = packages.GetAvatar(row.ItemId);
                if (!avatar.RequiresAbilityChoice) continue;
                int ability = row.ForcedAbility ?? row.DefaultAbility;
                if (ability is < 0 or > byte.MaxValue || !avatar.Abilities.Contains((byte)ability))
                    return RejectOpen("avatar_package_default_ability");
                defaults.Add(new(row.ItemId, (byte)ability));
            }
            resolvedChoices = defaults.ToArray();
        }
        return Grant(character, source, request.Count, resolvedRows, resolvedChoices, false, shopExpiration, ignoreUsablePeriod,
            out receipt, now, equipmentRows, materialRows, creatureRows, stackableRows);
    }

    public InventoryResult OpenCeraPackage(Character character, CeraPackageOpenRequest request, out BoosterReceipt? receipt,
        DateTimeOffset? utcNow = null)
    {
        receipt = null;
        bool shopExpiration = debugSettings?.IgnoreCashShopAbsoluteExpiration == true;
        bool ignoreUsablePeriod = debugSettings?.IgnoreCashShopUsablePeriod == true;
        // 518成功回执会消耗一个客户端源格；空选择不能当作打开面板成功，也不能自动选职业。
        if (request.Choices.Length == 0) return InventoryResult.Reject(19);
        var now = utcNow ?? (clock ?? TimeProvider.System).GetUtcNow();
        var source = Source(character, request.Slot, 1, now);
        if (source is null) return InventoryResult.Reject(19);
        var definition = packages.Get(source.Core.ItemId);
        if (!definition.Available || !definition.AllowsFirstGrowType(character.GrowType)) return InventoryResult.Reject(19);
        int[] ids = request.Choices.Select(choice => choice.ItemId).ToArray();
        AvatarPackageRow[]? selected = null;
        foreach (var category in definition.Categories)
        {
            if (!TrySelect(definition, category, ids, out var rows) || rows.Any(row => row.ForcedAbility is byte forced &&
                !request.Choices.Any(choice => choice.ItemId == row.ItemId && choice.Option == forced))) continue;
            // 男鬼剑/黑暗武士等分类可声明同一套装；完全等价的奖励可匹配，参数冲突则拒绝。
            if (selected is not null && !Equivalent(selected, rows)) return InventoryResult.Reject(19);
            selected ??= rows;
        }
        if (selected is null) return InventoryResult.Reject(19);
        return Grant(character, source, 1, selected, request.Choices.Select(choice => new AvatarPackageChoice(choice.ItemId, choice.Option)).ToArray(),
            true, shopExpiration, ignoreUsablePeriod, out receipt, now);
    }

    InventoryItem? Source(Character character, short slot, int count, DateTimeOffset now)
    {
        var source = character.Inventory.Find(new(InventoryListType.Main, slot));
        if (source is null || !source.Core.IsStackable || count <= 0 || count > source.Core.Count ||
            source.Core.EquipmentLockId != 0 || source.IsExpired(now.ToUnixTimeSeconds())) return null;
        return SourceEligible(character, source, items.Get(source.Core.ItemId)) ? source : null;
    }

    internal static bool SourceEligible(Character character, InventoryItem source, ItemTemplate template) =>
        !RetiredResourceItems.ForbidsBoxUse(source.Core.ItemId) &&
        template.Id == source.Core.ItemId && template.Kind == source.Core.Kind && template.AllowsActivation(character.Level, character.Job) &&
        InventoryMoveService.RequiredSkillSatisfied(character, template);

    InventoryResult Grant(Character character, InventoryItem source, int count, AvatarPackageRow[] rows,
        AvatarPackageChoice[] choices, bool allowOverflowMail, bool shopExpiration, bool ignoreUsablePeriod,
        out BoosterReceipt? receipt, DateTimeOffset now, AvatarPackageEquipmentRow[]? equipmentRows = null,
        AvatarPackageMaterialRow[]? materialRows = null, AvatarPackageCreatureRow[]? creatureRows = null,
        AvatarPackageStackableRow[]? stackableRows = null)
    {
        receipt = null;
        equipmentRows ??= [];
        materialRows ??= [];
        creatureRows ??= [];
        stackableRows ??= [];
        var selectedIds = rows.Select(row => row.ItemId).ToHashSet();
        if (choices.Any(choice => choice.ItemId <= 0) || choices.Select(choice => choice.ItemId).Distinct().Count() != choices.Length ||
            choices.Any(choice => !selectedIds.Contains(choice.ItemId)))
            return RejectOpen("avatar_package_choices");
        var options = choices.ToDictionary(choice => choice.ItemId, choice => choice.Ability);
        var definitions = new List<(AvatarPackageRow Row, ItemTemplate Template, AvatarPackageType Type, byte Ability)>();
        var totals = new Dictionary<int, int>();
        var equipmentDefinitions = new List<(AvatarPackageEquipmentRow Row, ItemTemplate Template)>();
        var materialDefinitions = new List<(ItemTemplate Template, int Amount)>();
        var creatureDefinitions = new List<(ItemTemplate Template, int Amount)>();
        var stackableDefinitions = new List<(ItemTemplate Template, int Amount)>();
        var walletRewards = new Dictionary<CurrencyKind, int>();
        var unifiedRewards = new List<InventoryReward>();
        long total = 0, equipmentTotal = 0, materialStacks = 0, creatureTotal = 0, stackableStacks = 0;
        try
        {
            foreach (var row in rows)
            {
                var template = items.Get(row.ItemId);
                var avatar = packages.GetAvatar(row.ItemId);
                // 没有可选属性的光环、武器装扮由客户端带一项哨兵值；它不是玩家选择，统一落到0。
                bool hasChoice = options.TryGetValue(row.ItemId, out byte ability);
                if (ValidateRowDefinition(row, template, avatar) is { } rowError)
                    return RejectOpen(rowError);
                if (!TryResolveGiftType(row, template, avatar, out var type))
                    return RejectOpen("avatar_row_definition");
                if (row.ForcedAbility is byte forced && (!hasChoice || ability != forced || !avatar.Abilities.Contains(forced)))
                    return RejectOpen("avatar_row_ability");
                if (avatar.RequiresAbilityChoice)
                {
                    if (!hasChoice || !avatar.Abilities.Contains(ability)) return RejectOpen("avatar_row_ability");
                }
                else
                {
                    // 无常量属性声明的部位只接受"未选择"哨兵；其他数值说明客户端与资源不一致。
                    if (hasChoice && ability is not (0 or byte.MaxValue)) return RejectOpen("avatar_row_ability");
                    ability = 0;
                }
                int amount = checked(row.Count * count);
                totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + amount);
                total = checked(total + amount);
                definitions.Add((row, template, type, ability));
            }
            foreach (var row in equipmentRows)
            {
                var template = items.Get(row.ItemId);
                if (row.Count == 0 || template.Kind != ItemKind.Equipment || !template.Expiration.SupportsCreation ||
                    template.IsPremiumService || template.HasAcquisitionEffect)
                    return RejectOpen("avatar_equipment_row");
                int amount = checked(row.Count * count);
                totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + amount);
                equipmentTotal = checked(equipmentTotal + amount);
                equipmentDefinitions.Add((row, template));
            }
            foreach (var row in materialRows)
            {
                var template = items.Get(row.ItemId);
                if (CurrencyWallet.RewardKind(row.ItemId) is { } walletKind)
                {
                    if (WalletRowDefinitionError(row, template) is { } walletError) return RejectOpen(walletError);
                    int walletAmount = checked(row.Count * count);
                    walletRewards[walletKind] = checked(walletRewards.GetValueOrDefault(walletKind) + walletAmount);
                    totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + walletAmount);
                    continue;
                }
                if (EtcRowDefinitionError(row, template, pieces) is { } materialError) return RejectOpen(materialError);
                int amount = checked(row.Count * count);
                if (amount > template.StackLimit) return InventoryResult.Reject(4);
                totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + amount);
                materialStacks = checked(materialStacks + 1);
                materialDefinitions.Add((template, amount));
            }
            foreach (var row in creatureRows)
            {
                var template = items.Get(row.ItemId);
                if (CreatureRowDefinitionError(row, template) is not null) return InventoryResult.Reject(19);
                int amount = checked(row.Count * count);
                totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + amount);
                creatureTotal = checked(creatureTotal + amount);
                creatureDefinitions.Add((template, amount));
            }
            foreach (var row in stackableRows)
            {
                var template = items.Get(row.ItemId);
                // 旧商城套装的契约赠品沿统一获取流程激活，不伪造成可堆叠实体。
                if (contracts?.Recognizes(row.ItemId) == true)
                {
                    if (row.Count == 0 || !contracts.TryAcquisitionContract(row.ItemId, out _))
                        return RejectOpen("avatar_contract_row_definition");
                    int contractAmount = checked(row.Count * count);
                    totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + contractAmount);
                    unifiedRewards.Add(new(row.ItemId, contractAmount));
                    continue;
                }
                // 宠物饲料和改名卡属于宠物消耗品，由统一放置器选择真实容器。
                if (template.Kind == ItemKind.CreatureConsumable)
                {
                    if (row.Count == 0 || template.StackLimit <= 0 || !template.Expiration.SupportsCreation ||
                        template.IsPremiumService || template.HasAcquisitionEffect)
                        return RejectOpen("avatar_creature_consumable_row_definition");
                    int creatureConsumableAmount = checked(row.Count * count);
                    totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + creatureConsumableAmount);
                    unifiedRewards.Add(new(row.ItemId, creatureConsumableAmount));
                    continue;
                }
                if (CurrencyWallet.RewardKind(row.ItemId) is { } walletKind)
                {
                    if (WalletRowDefinitionError(new(row.ItemId, row.Count), template) is { } walletError) return RejectOpen(walletError);
                    int walletAmount = checked(row.Count * count);
                    walletRewards[walletKind] = checked(walletRewards.GetValueOrDefault(walletKind) + walletAmount);
                    totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + walletAmount);
                    continue;
                }
                if (StackableRowDefinitionError(row, template, pieces) is not null) return InventoryResult.Reject(19);
                int amount = checked(row.Count * count);
                if (amount > template.StackLimit) return InventoryResult.Reject(4);
                totals[row.ItemId] = checked(totals.GetValueOrDefault(row.ItemId) + amount);
                if (template.Kind == ItemKind.Material)
                {
                    materialStacks = checked(materialStacks + 1);
                    materialDefinitions.Add((template, amount));
                }
                else
                {
                    stackableStacks = checked(stackableStacks + 1);
                    stackableDefinitions.Add((template, amount));
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or OverflowException)
        {
            return RejectOpen("avatar_row_resource:" + error.Message);
        }
        long prototypeTotal = total + equipmentTotal + materialStacks + creatureTotal + stackableStacks;
        if (totals.Count > BoosterReceipt.MaximumItems || prototypeTotal > int.MaxValue) return InventoryResult.Reject(4);
        var before = character.Inventory;
        var paid = InventoryDeleteService.Plan(before, source.Position, source.Core.Value, count).Plan!.After;
        if (!allowOverflowMail)
        {
            var range = ItemSlotBoundService.Range(ItemKind.Avatar, paid);
            int occupied = paid.Items.Count(item => item.Position.List == InventoryListType.Avatar &&
                item.Position.Index >= range.Start && item.Position.Index <= range.End);
            if (total > range.End - range.Start + 1 - occupied) return InventoryResult.Reject(4);
            if (equipmentTotal != 0)
            {
                var equipmentRange = ItemSlotBoundService.Range(ItemKind.Equipment, paid);
                int equipmentOccupied = paid.Items.Count(item => item.Position.List == InventoryListType.Main &&
                    item.Position.Index >= equipmentRange.Start && item.Position.Index <= equipmentRange.End);
                if (equipmentTotal > equipmentRange.End - equipmentRange.Start + 1 - equipmentOccupied)
                    return InventoryResult.Reject(4);
            }
            if (creatureTotal != 0)
            {
                var creatureRange = ItemSlotBoundService.Range(ItemKind.Creature, paid);
                int creatureOccupied = paid.Items.Count(item => item.Position.List == InventoryListType.Pet &&
                    item.Position.Index >= creatureRange.Start && item.Position.Index <= creatureRange.End);
                if (creatureTotal > creatureRange.End - creatureRange.Start + 1 - creatureOccupied)
                    return InventoryResult.Reject(4);
            }
        }
        // [etc]保留原声明，两个真实Kind分别预检容量，实际堆叠仍由统一放置器判定。
        foreach (var group in materialDefinitions.GroupBy(row => row.Template.Kind))
        {
            var range = ItemSlotBoundService.Range(group.Key, paid);
            int capacity = range.End - range.Start + 1 +
                ItemSlotBoundService.QuickSlotEnd - ItemSlotBoundService.QuickSlotStart + 1;
            if (group.Count() > capacity) return InventoryResult.Reject(4);
        }
        short stackableStart = 0;
        if (stackableStacks != 0)
        {
            var stackableRange = ItemSlotBoundService.Range(ItemKind.Consumable, paid);
            stackableStart = stackableRange.Start;
            // 这里只给出宽上界；兼容堆、快捷栏和真实空位仍由同一放置器判定。
            int stackableCapacity = stackableRange.End - stackableRange.Start + 1 +
                ItemSlotBoundService.QuickSlotEnd - ItemSlotBoundService.QuickSlotStart + 1;
            if (stackableStacks > stackableCapacity) return InventoryResult.Reject(4);
        }
        var prototypes = new List<InventoryItem>((int)prototypeTotal);
        foreach (var definition in definitions)
        {
            var (row, template, type, ability) = definition;
            int days = template.Expiration.Days > 0 ? template.Expiration.Days : type.Days;
            var expiration = template.Expiration with { Days = days };
            int expires = expiration.Resolve(now, shopExpiration, ignoreUsablePeriod);
            if (expires != 0 && expires <= now.ToUnixTimeSeconds()) return RejectOpen("avatar_row_expiration");
            var core = InventoryRewardGrantService.Create(template, utcNow: now) with { Durability = ability, ExpireTime = expires };
            var prototype = InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Avatar, 0), core);
            var sockets = type.Sockets.WithDefaults(template.AvatarSockets);
            prototype = prototype with { Avatar = prototype.Avatar! with
            {
                Socket0 = AvatarSocket.Empty(sockets.First), Socket1 = AvatarSocket.Empty(sockets.Second),
                Socket2 = AvatarSocket.Empty(sockets.Third), Socket3 = AvatarSocket.Empty(sockets.Fourth), Socket4 = AvatarSocket.Empty(sockets.Fifth)
            } };
            for (int i = 0; i < checked(row.Count * count); i++) prototypes.Add(prototype);
        }
        foreach (var (row, template) in equipmentDefinitions)
        {
            for (int i = 0; i < checked(row.Count * count); i++)
            {
                var core = InventoryRewardGrantService.Create(template, utcNow: now, shopExpiration: shopExpiration,
                    ignoreUsablePeriod: ignoreUsablePeriod);
                if (core.IsExpired(now.ToUnixTimeSeconds())) return RejectOpen("avatar_equipment_expiration");
                prototypes.Add(InventoryRewardGrantService.CreateItem(template,
                    new(InventoryListType.Main, ItemSlotBoundService.Range(ItemKind.Equipment, paid).Start), core));
            }
        }
        foreach (var (template, amount) in materialDefinitions)
        {
            var core = InventoryRewardGrantService.Create(template, amount, now, shopExpiration: shopExpiration,
                ignoreUsablePeriod: ignoreUsablePeriod);
            if (core.IsExpired(now.ToUnixTimeSeconds())) return RejectOpen("avatar_material_expiration");
            prototypes.Add(InventoryRewardGrantService.CreateItem(template,
                new(InventoryListType.Main, ItemSlotBoundService.Range(template.Kind, paid).Start), core));
        }
        foreach (var (template, amount) in creatureDefinitions)
        {
            for (int i = 0; i < amount; i++)
            {
                var core = InventoryRewardGrantService.Create(template, utcNow: now, shopExpiration: shopExpiration,
                    ignoreUsablePeriod: ignoreUsablePeriod);
                if (core.IsExpired(now.ToUnixTimeSeconds())) return InventoryResult.Reject(19);
                prototypes.Add(InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Pet, 0), core));
            }
        }
        foreach (var (template, amount) in stackableDefinitions)
        {
            var core = InventoryRewardGrantService.Create(template, amount, now, shopExpiration: shopExpiration,
                ignoreUsablePeriod: ignoreUsablePeriod);
            if (core.IsExpired(now.ToUnixTimeSeconds())) return InventoryResult.Reject(19);
            prototypes.Add(InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Main, stackableStart), core));
        }
        var grant = InventoryRewardGrantService.TryGrantItems(character with { Inventory = paid }, prototypes, items,
            goldLimits, pieces, now, allowOverflowMail: allowOverflowMail);
        if (grant.Accepted && walletRewards.Count != 0)
        {
            var wallet = grant.Plan!.After;
            var currency = new CurrencyService(goldLimits);
            foreach (var (kind, amount) in walletRewards)
            {
                var walletGrant = currency.Grant(character with { Inventory = wallet }, kind, amount);
                if (!walletGrant.Accepted) return walletGrant;
                wallet = walletGrant.Plan!.After;
            }
            grant = new(true, 0, grant.Plan!.WithAfter(wallet));
        }
        if (!grant.Accepted)
            return InventoryResult.Reject(grant.Error == 19 ? (ushort)19 : (ushort)4) with
            {
                RejectReason = "avatar_package_grant:" + grant.Error
            };
        var after = grant.Plan!.After;
        var overflow = grant.Plan.OverflowItems;
        long? deadline = EarliestDeadline(source, prototypes);
        if (unifiedRewards.Count != 0)
        {
            var unifiedGrant = InventoryRewardGrantService.TryGrantBatch(character with { Inventory = after },
                unifiedRewards, items, goldLimits, pieces, now, shopExpiration: shopExpiration, contracts: contracts,
                allowOverflowMail: allowOverflowMail, ignoreUsablePeriod: ignoreUsablePeriod);
            if (!unifiedGrant.Accepted) return unifiedGrant;
            after = unifiedGrant.Plan!.After;
            overflow = [.. overflow, .. unifiedGrant.Plan.OverflowItems];
            if (unifiedGrant.Plan.CharacterPrecondition?.QualificationExpiresAt is { } acquiredUntil &&
                (deadline is null || acquiredUntil < deadline)) deadline = acquiredUntil;
        }
        receipt = new(source.Core.ItemId, source.Position.Index, totals.Select(pair => new BoosterGrantedItem(pair.Key, pair.Value)).ToArray());
        return new(true, 0, new(before, after, "avatar_package_open",
            new(character, deadline, clock, requirePosition: true), overflow));
    }

    internal static long? EarliestDeadline(InventoryItem source, IReadOnlyList<InventoryItem> rewards)
    {
        long? deadline = source.ExpireTime > 0 ? source.ExpireTime : null;
        // 全部原型先于放置生成；背包与邮件奖励用同一最早期限，不能在等待提交期间带入已到期产物。
        foreach (var reward in rewards)
            if (reward.ExpireTime > 0 && (deadline is null || reward.ExpireTime < deadline.Value)) deadline = reward.ExpireTime;
        return deadline;
    }

    static InventoryResult RejectOpen(string reason) => InventoryResult.Reject(19) with { RejectReason = reason };

    internal static bool TrySelect(AvatarPackageDefinition definition, AvatarPackageCategory category, int[] ids,
        out AvatarPackageRow[] rows)
    {
        rows = [];
        // 518仅确认过纯装扮选择；混合分类不能按装扮子集成功并漏掉装备。
        return category.EquipmentRows.IsEmpty && category.MaterialRows.IsEmpty && category.CreatureRows.IsEmpty &&
            category.StackableRows.IsEmpty && TrySelect(definition, category, ids, out rows, out _);
    }

    internal static bool TrySelect(AvatarPackageDefinition definition, AvatarPackageCategory category, int[] ids,
        out AvatarPackageRow[] rows, out AvatarPackageEquipmentRow[] equipmentRows)
    {
        rows = [];
        equipmentRows = [];
        // 旧调用方没有材料输出，不能接受装扮和装备子集后漏发材料。
        return category.MaterialRows.IsEmpty && category.CreatureRows.IsEmpty && category.StackableRows.IsEmpty &&
            TrySelect(definition, category, ids, out rows, out equipmentRows, out _);
    }

    internal static bool TrySelect(AvatarPackageDefinition definition, AvatarPackageCategory category, int[] ids,
        out AvatarPackageRow[] rows, out AvatarPackageEquipmentRow[] equipmentRows, out AvatarPackageMaterialRow[] materialRows)
    {
        rows = [];
        equipmentRows = [];
        materialRows = [];
        // 旧输出没有宠物和消耗品，不能按旧奖励子集成功后漏发。
        return category.CreatureRows.IsEmpty && category.StackableRows.IsEmpty &&
            TrySelect(definition, category, ids, out rows, out equipmentRows, out materialRows, out _, out _);
    }

    internal static bool TrySelect(AvatarPackageDefinition definition, AvatarPackageCategory category, int[] ids,
        out AvatarPackageRow[] rows, out AvatarPackageEquipmentRow[] equipmentRows, out AvatarPackageMaterialRow[] materialRows,
        out AvatarPackageCreatureRow[] creatureRows, out AvatarPackageStackableRow[] stackableRows)
    {
        rows = [];
        equipmentRows = [];
        materialRows = [];
        creatureRows = [];
        stackableRows = [];
        if (category.PendingRule is not null || category.Rows.IsEmpty) return false;
        if (!category.EquipmentRows.IsEmpty || !category.MaterialRows.IsEmpty ||
            !category.CreatureRows.IsEmpty || !category.StackableRows.IsEmpty)
        {
            if (definition.SelectionCount != 0 || !ids.Order().SequenceEqual(category.Rows.Select(row => row.ItemId)
                .Concat(category.EquipmentRows.Select(row => row.ItemId)).Concat(category.MaterialRows.Select(row => row.ItemId))
                .Concat(category.CreatureRows.Select(row => row.ItemId)).Concat(category.StackableRows.Select(row => row.ItemId)).Order()))
                return false;
            rows = category.Rows.ToArray();
            equipmentRows = category.EquipmentRows.ToArray();
            materialRows = category.MaterialRows.ToArray();
            creatureRows = category.CreatureRows.ToArray();
            stackableRows = category.StackableRows.ToArray();
            return true;
        }
        if (definition.SelectionCount == 0)
        {
            if (!ids.Order().SequenceEqual(category.Rows.Select(row => row.ItemId).Order())) return false;
            rows = category.Rows.ToArray();
            return true;
        }
        if (ids.Length == 0 || ids.Length > definition.SelectionCount || ids.Distinct().Count() != ids.Length) return false;
        var selected = new List<AvatarPackageRow>();
        foreach (int id in ids)
        {
            var matches = category.Rows.Where(row => row.ItemId == id).ToArray();
            if (matches.Length == 0 || matches.Any(row => row != matches[0])) return false;
            selected.Add(matches[0]);
        }
        rows = selected.ToArray();
        return true;
    }

    static bool Equivalent(AvatarPackageRow[] left, AvatarPackageRow[] right) => left.OrderBy(row => row.ItemId)
        .ThenBy(row => row.Count).ThenBy(row => row.Type).ThenBy(row => row.DefaultAbility).ThenBy(row => row.ForcedAbility)
        .SequenceEqual(right.OrderBy(row => row.ItemId).ThenBy(row => row.Count).ThenBy(row => row.Type)
            .ThenBy(row => row.DefaultAbility).ThenBy(row => row.ForcedAbility));
    // [etc]是历史声明桶；普通材料守卫保持原契约，消耗品只接受普通实体owner。
    internal static string? EtcRowDefinitionError(AvatarPackageMaterialRow row, ItemTemplate template, EpicPieceCatalog pieces)
    {
        if (template.Kind == ItemKind.Material) return MaterialRowDefinitionError(row, template, pieces);
        if (row.ItemId <= 0 || row.Count == 0 || template.Id != row.ItemId || template.Kind != ItemKind.Consumable ||
            template.StackLimit <= 0 || !template.Expiration.SupportsCreation || template.IsPremiumService || template.HasAcquisitionEffect ||
            CurrencyWallet.RewardKind(row.ItemId) is not null || pieces.ByPiece.ContainsKey(row.ItemId))
            return "avatar_etc_consumable_row_definition";
        return null;
    }

    internal static string? WalletRowDefinitionError(AvatarPackageMaterialRow row, ItemTemplate template)
    {
        if (row.ItemId <= 0 || row.Count == 0 || template.Id != row.ItemId ||
            template.Kind is not (ItemKind.Material or ItemKind.Consumable) ||
            template.StackLimit <= 0 || template.IsPremiumService || template.HasAcquisitionEffect)
            return "avatar_wallet_row_definition";
        return null;
    }

    internal static string? MaterialRowDefinitionError(AvatarPackageMaterialRow row, ItemTemplate template, EpicPieceCatalog pieces)
    {
        if (row.ItemId <= 0 || row.Count == 0 || template.Id != row.ItemId || template.Kind != ItemKind.Material ||
            template.StackLimit <= 0 || !template.Expiration.SupportsCreation || template.IsPremiumService || template.HasAcquisitionEffect ||
            CurrencyWallet.RewardKind(row.ItemId) is not null || pieces.ByPiece.ContainsKey(row.ItemId))
            return "avatar_material_row_definition";
        return null;
    }

    internal static string? CreatureRowDefinitionError(AvatarPackageCreatureRow row, ItemTemplate template)
    {
        if (row.ItemId <= 0 || row.Count == 0 || template.Id != row.ItemId || template.Kind != ItemKind.Creature ||
            template.EquipmentSlot != 26 || template.StackLimit <= 0 || template.CreatureName is null || template.CreatureInitialMode > 1 ||
            !template.Expiration.SupportsCreation || template.IsPremiumService || template.HasAcquisitionEffect)
            return "avatar_creature_row_definition";
        return null;
    }

    internal static string? StackableRowDefinitionError(AvatarPackageStackableRow row, ItemTemplate template, EpicPieceCatalog pieces)
    {
        if (template.Kind == ItemKind.Material)
            return MaterialRowDefinitionError(new(row.ItemId, row.Count), template, pieces);
        if (row.ItemId <= 0 || row.Count == 0 || template.Id != row.ItemId || template.Kind != ItemKind.Consumable ||
            template.StackLimit <= 0 || !template.Expiration.SupportsCreation || template.IsPremiumService || template.HasAcquisitionEffect ||
            CurrencyWallet.RewardKind(row.ItemId) is not null || pieces.ByPiece.ContainsKey(row.ItemId))
            return "avatar_stackable_row_definition";
        return null;
    }

    internal static string? ValidateRowDefinition(AvatarPackageRow row, ItemTemplate template, AvatarPackageItemDefinition avatar)
    {
        if (row.Count == 0 || template.Id != row.ItemId || template.Kind != ItemKind.Avatar ||
            !template.Expiration.SupportsCreation || avatar.PendingRule is not null ||
            !TryResolveGiftType(row, template, avatar, out _))
            return "avatar_row_definition";
        if (avatar.RequiresAbilityChoice && avatar.Abilities.IsEmpty ||
            row.ForcedAbility is byte forced && (!avatar.Abilities.Contains(forced) ||
                !avatar.RequiresAbilityChoice && forced is not (0 or byte.MaxValue)))
            return "avatar_row_ability";
        return null;
    }

    // 礼盒 [avatar].type 直接索引 Types。空表走模板；在范围内取该行。
    // type=4 是商城永久档：武器装扮常只声明 7/30/永久，服务端 Types 含合成 7 天后 Length=4，type4 越界且末行永久时落到末行。
    // type==Length 是越过末档一格（标准时装 Length=5 的 type=5），同样落到末行永久孔。商城散件 TypeIndex 越界仍拒绝。
    internal static bool TryResolveGiftType(AvatarPackageRow row, ItemTemplate template, AvatarPackageItemDefinition avatar,
        out AvatarPackageType type)
    {
        if (avatar.Types.IsEmpty)
        {
            type = new AvatarPackageType(template.Expiration.Days, template.AvatarSockets);
            return true;
        }
        if (row.Type < avatar.Types.Length)
        {
            type = avatar.Types[row.Type];
            return true;
        }
        if (avatar.Types[^1].Days == 0 && (row.Type == 4 || row.Type == avatar.Types.Length))
        {
            type = avatar.Types[^1];
            return true;
        }
        // 只声明永久一项的皮肤装扮（Fate/Zero 三职业，2683028 礼盒）：客户端为每条非空类型表补入 7 天后
        // 只有 0/1 两项，礼包仍沿用标准表的永久下标 3；按唯一永久类型授予，不把整盒拒绝。
        if (avatar.Types.Length == 2 && avatar.Types[^1].Days == 0 && row.Type == 3)
        {
            type = avatar.Types[^1];
            return true;
        }
        type = null!;
        return false;
    }

    // #1262：490700958在PVF中只登记了男圣职者武器装扮分类，女圣职者(Job=14)选择该分类时在服务端1:1转为对应女圣职者武器装扮，保留15天期限。
    // 分类坐标随PVF变化（旧版8/0，当前7/0），按分类实际登记的男圣职者108600040-108600044识别，不写死坐标。
    // 若未来PVF已原生补全女圣职者武器装扮415600009-415600013分类，自动退出此兼容分支。
    static (AvatarPackageRow[] Rows, AvatarPackageChoice[] Choices) ResolveCompatibleSelection(
        Character character, int sourceItemId, AvatarPackageDefinition definition, AvatarPackageCategory category,
        AvatarPackageRow[] rows, AvatarPackageChoice[] choices)
    {
        if (sourceItemId != 490700958 || character.Job != 14 || category.Subcategory != 0 ||
            !category.Rows.Any(row => row.ItemId is >= 108600040 and <= 108600044))
            return (rows, choices);
        if (definition.Categories.Any(existing => existing.Rows.Any(row => row.ItemId is >= 415600009 and <= 415600013)))
            return (rows, choices);
        if (choices.Any(choice => rows.All(row => row.ItemId != choice.ItemId)))
            return (rows, choices);
        var mappedRows = rows.Select(row => row with { ItemId = MapHolyRelicWeaponAvatarForAtPriest(row.ItemId) }).ToArray();
        var mappedChoices = choices.Length == 0
            ? choices
            : choices.Select(choice => choice with { ItemId = MapHolyRelicWeaponAvatarForAtPriest(choice.ItemId) }).ToArray();
        return (mappedRows, mappedChoices);
    }

    static int MapHolyRelicWeaponAvatarForAtPriest(int itemId) => itemId switch
    {
        108600040 => 415600009,
        108600041 => 415600010,
        108600042 => 415600011,
        108600043 => 415600012,
        108600044 => 415600013,
        _ => itemId
    };
}
