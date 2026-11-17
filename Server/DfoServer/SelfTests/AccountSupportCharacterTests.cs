using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Settings;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using static DfoServer.Testing.TestCheck;
using DfoServer.Network.Builders;
using DfoServer.GameWorld.Dungeons;
using System.Buffers.Binary;
using System.Collections.Immutable;
using DfoServer.Game.Chat;
using DfoServer.Game.Guild;

namespace DfoServer;

internal static class AccountSupportCharacterTests
{
    internal static byte[] NativeSourceFixture { get; private set; } = [];
    public static void RunCore()
    {
        int before = Count;
        var now = DateTimeOffset.FromUnixTimeSeconds(1794700000);
        var skills = new List<LearnedSkill>
        {
            new(0, 45, 20), new(11, 238, 3), new(12, 20, 10), new(138, 84, 1), new(198, 107, 1)
        };
        var equipped = new InventoryItem(101, new(InventoryListType.Equipment, 12), new(1001, ItemKind.Equipment, 0)
        {
            Attr = 12, EnchantCardId = 2001, EnchantUpgrade = 2, AmplifyType = 1,
            AmplifyValue = 13, EmancipateLevel = 8, Durability = 77, EmblemSocketCount = 2,
            Emblem1 = 3001, Emblem2 = 3002, Random0 = new(1, 2, 3),
            Extension114 = new(1, 1u | 2u << 8 | 7u << 24), EchonSet = new(7, 3, 1, 2, 0, 0, 2)
        });
        var switchItem = new InventoryItem(102, new(InventoryListType.Main, 9), new(1002, ItemKind.Equipment, 0)
        { Attr = 10, EnchantCardId = 2002, AmplifyValue = 11,
            Extension114 = new(3, 4u | 5u << 8 | 9u << 24), EchonSet = new(9, 6, 4, 5, 6, 7, 3) });
        var source = new Character(99, 2, "存档奶爸", 71, new Location(1, 0, 0, 0), null)
        {
            Job = 4, GrowType = 33, Level = 95,
            Inventory = new([equipped, switchItem]),
            SkillSwitchInventory = new(45, [new(0, switchItem.Uid, switchItem.Core.ItemId)]),
            Learning = new(789, Array.AsReadOnly<CharacterSkillTree>([
                new(0, 21, 7, Array.AsReadOnly<LearnedSkill>([new(0, 51, 1)])),
                new(1, 22, 8, skills)])) { SelectedTree = 1, BonusSp = 4500, BonusTp = 40 },
            CompletedQuests = [123], AccountCompletedQuests = [456]
        };
        SkillLearningDefinition Unused(byte job, ushort id) => throw new InvalidOperationException("已初始化树不得重建或归一");
        var boxes = new[]
        {
            new CollectBoxEntry(2, 1, 2, null, null, [new(0, 104, 6),new(1, 105, 6)], []),
            new CollectBoxEntry(3, 1, 1, 1700000000, 1800000000, [new(0, 106, 6)], [])
        };
        source = source with
        {
            CollectBox = DfoServer.Game.CollectBox.CollectBoxState.Empty.Select(2).Add(2, 0, 104),
            Marriage = new(Guid.NewGuid(), 1, 3, source.Id, 100, 4)
            {
                RingLevel = 3,
                Furniture = System.Collections.Immutable.ImmutableDictionary<ushort, DfoServer.Game.Marriage.MarriageFurnitureStack>.Empty
                    .Add(1, new(9001, 1))
            },
            Inventory = source.Inventory with
            {
                AccountWallet = source.Inventory.AccountWallet.SetContractExpiry(56, now.ToUnixTimeSeconds() + 1000)
                    .SetContractExpiry(84, now.ToUnixTimeSeconds() + 100),
                PrivilegeService = new(now.ToUnixTimeSeconds() - 100, now.ToUnixTimeSeconds() + 100, 1, 1,
                    DateOnly.FromDateTime(now.UtcDateTime).DayNumber, 1, 0, 0)
            }
        };
        var contracts = new PremiumContractCatalog(new Dictionary<int, PremiumContract>(), growthEquipment: [7001, 7002]);
        That(AccountSupportCharacter.GrowthEquipmentFor(source, contracts, now.ToUnixTimeSeconds()).SequenceEqual(new[] { 7001, 7002 }),
            "有效成长契约沿小号自己的期限与已装配目录，不读取主号契约");
        That(AccountSupportCharacter.GrowthEquipmentFor(source, contracts, now.ToUnixTimeSeconds() + 100).IsEmpty &&
            AccountSupportCharacter.GrowthEquipmentFor(source with { Inventory = source.Inventory with {
                AccountWallet = source.Inventory.AccountWallet.SetContractExpiry(84, 0) } }, null, now.ToUnixTimeSeconds()).IsEmpty,
            "契约到期边界及无契约小号不得继承其他角色的原生附加装备");
        try { AccountSupportCharacter.GrowthEquipmentFor(source, null, now.ToUnixTimeSeconds());
            throw new InvalidOperationException("有效契约缺少目录未拒绝"); }
        catch (InvalidDataException) { That(true, "有效成长契约缺失目录时拒绝，不以空效果冒充镜像成功"); }
        var marriage = new MarriageAppearance(new Dictionary<int, uint> { [9001] = 85 });
        var captured = AccountSupportCharacter.Capture(source, Unused)! with
        {
            AutomaticSkills = [20, 45], CollectBoxes = [..boxes], PremiumPcRoom = true,
            ReturningAdventurerType = 2, AdventureName = "镜像冒险团",
            GrowthEquipment = AccountSupportCharacter.GrowthEquipmentFor(source, contracts, now.ToUnixTimeSeconds()),
            GuildBenefits = [new(0, 168, 0), new(3, 169, now.ToUnixTimeSeconds() + 30), new(5, 170, 0)]
        };
        That(captured.Character.Id == source.Id && captured.Character.Revision == 71 &&
            captured.AiKind == SupportCompanionKind.WangFugui, "小号保留真实身份及版本，AI只匹配对应转职");
        That(ReferenceEquals(captured.Character.Inventory, source.Inventory) &&
            captured.Character.Inventory.Items.SequenceEqual([equipped, switchItem]) &&
            captured.Character.SkillSwitchInventory.Locate(captured.Character.Inventory).Single().Item == switchItem,
            "完整装备实例和登记UID来源无损保留，不转成模板属性或仅登记等级");
        That(captured.Character.Learning.SelectedTree == 1 && captured.Character.Learning.Trees[1].Skills.SequenceEqual(skills) &&
            captured.Character.Learning.Trees[1].Tp == 8 && captured.Character.Learning.BonusTp == 40,
            "PVE两树、选中树、技能等级、TP及永久赠点保持真实来源");
        That(captured.QuickSlots.Select(skill => skill.Id).SequenceEqual(new ushort[] { 45, 238 }) &&
            captured.AllowsOutput(238) && !captured.AllowsOutput(20) && !captured.AllowsOutput(84) && !captured.AllowsOutput(107),
            "输出准入只读当前十二格，不读备用树或旧隐藏槽");
        skills[0] = new(0, 45, 1); source.CompletedQuests[0] = 999;
        That(captured.Character.Learning.Trees[1].Skills[0].Level == 20 && captured.Character.CompletedQuests[0] == 123,
            "入场快照不随后续可变技能及任务数组变化");
        var spent = captured.Character with { Inventory = captured.Character.Inventory with { Items =
            captured.Character.Inventory.Items.SetItem(0, equipped with { Core = equipped.Core with { Durability = 70 } }) } };
        That(source.Inventory.Items[0].Core.Durability == 77 && spent.Inventory.Items[0].Core.Durability == 70 &&
            source.SkillSwitchInventory.Items[0].ItemUid == 102, "本局消耗的不可变副本不能改写原小号资产及登记");
        foreach (byte job in new byte[] { 0, 1, 3, 4, 7, 14 })
            for (byte branch = 0; branch <= 5; branch++)
                That(AccountSupportCharacter.AiFor(job, (byte)(32 + branch)) is not null ==
                    (branch == 1 && job is 1 or 4 or 7 or 14 || branch == 5 && job == 3),
                    "只开放现有五条职业AI，不按基础职业全开");
        foreach (int players in Enumerable.Range(1, 4))
        {
            var rows = DungeonCompanion.EnabledRows(19, players);
            That(rows.Length == 4 - players && rows.Distinct().Count() == rows.Length,
                "真人优先预留队位，MAP放行行与剩余队位一致");
        }
        foreach (int invalid in new[] { 0, 5 })
        {
            try { DungeonCompanion.EnabledRows(19, invalid); }
            catch (ArgumentOutOfRangeException) { That(true, "非法真人人数不得放行支援"); continue; }
            throw new InvalidOperationException("非法真人人数未拒绝");
        }
        DungeonPlannedMonster Companion(ushort key, int id) => new(0, key, id + 1, 95, null)
        {
            IsFriendly = true, IsBlocking = false,
            AiCharacter = new(id, [id, 0, 0, 0, 0, 0], "[character]", "[normal]", "aicharacter/test.aic", 95)
        };
        var companions = new[] { Companion(103, 36900), Companion(101, 20900), Companion(102, 9986) };
        var solo = DungeonSupportParty.Arrange([2], companions);
        That(solo.Select(member => member.Slot).SequenceEqual(new byte[] { 0, 1, 3 }) &&
            solo.Select(member => member.ObjectKey).SequenceEqual(new ushort[] { 101, 102, 103 }) &&
            solo[0].Actor.MonsterId == 20901 && solo[0].BaseId == 20900,
            "支援复用实际key、变体和基础来源，真人非零槽仍优先保留");
        var map = new DungeonMap("map", new(1, 2), 3, "map/support-fixture.map");
        var maze = new DungeonMaze(0, 2, 3, "support-fixture", [map.Position], [map.Position], [map], []);
        var entry = new DungeonEntryPlan(source.Id, source.Revision, 103, 0, byte.MaxValue, 0, maze, map, map);
        var secondSource = captured with { Character = captured.Character with { Id = 100, Slot = 3, Name = "另一奶爸" } };
        var sourceRow = new DungeonRoomAiCharacter(20900, [20900, 100, 200, 0, 0, 0],
            "[character]", "[normal]", "aicharacter/fixture-priest.aic", 95);
        var sourceRoom = new DungeonRoomDefinition(map, [], [], []) { AiCharacters = [sourceRow, sourceRow] };
        var mirrored = DungeonMonsterPlan.FromRoom(sourceRoom, 98, 97, companionRows: [], accountSupports: [captured, secondSource]);
        That(mirrored.Monsters.Count == 2 && mirrored.Monsters.Select(actor => actor.ObjectKey).SequenceEqual(new ushort[] { 97, 99 }) &&
            mirrored.Monsters.All(actor => actor.MonsterId == captured.TemplateId && actor.SourceOrdinal == 0 && actor.IsFriendly && !actor.CanReportDeath),
            "两个同职业小号共用获准MAP坐标，保留独立key且跳过真人ID，不重复消费同种资源行");
        var sourceParty = DungeonSupportParty.Arrange([2], mirrored.Monsters);
        That(sourceParty.Length == 2 && sourceParty[0].Source == captured && sourceParty[1].Source == secondSource,
            "同职业小号各自队位绑定本人冻结存档，不串用装备和技能来源");
        That(ReferenceEquals(DungeonSupportParty.FindCharacter(sourceParty, source.Id), captured) &&
            ReferenceEquals(DungeonSupportParty.FindCharacter(sourceParty, secondSource.Character.Id), secondSource),
            "查看资料按真实角色ID读取本局各自冻结来源，不混淆同职业小号");
        foreach (ushort target in new ushort[] { 0, 98, 97, 20900, 65000 })
            That(DungeonSupportParty.FindCharacter(sourceParty, target) is null,
                "对象key、真人、模板及任意离线ID均不取得小号资料权限");
        That(DungeonSupportParty.FindCharacter([], source.Id) is null &&
            DungeonSupportParty.FindCharacter(default, source.Id) is null &&
            DungeonSupportParty.FindCharacter(solo, source.Id) is null,
            "已移除或固定支援不能冒用真实小号资料");
        foreach (var invalidMember in new[] { sourceParty[0] with { Slot = 4 },
            sourceParty[0] with { Actor = sourceParty[0].Actor with { IsFriendly = false } },
            sourceParty[0] with { Source = captured with { AdventureLevel = 99 } } })
            That(DungeonSupportParty.FindCharacter([invalidMember], source.Id) is null,
                "伪造队位、敌对或非同一冻结来源的查看请求拒绝");
        That(DungeonSupportParty.FindCharacter([sourceParty[0], sourceParty[0]], source.Id) is null,
            "重复身份不选择任意一个小号来源");
        var withFixed = DungeonMonsterPlan.FromRoom(sourceRoom, 98, 10, companionRows: [20900], accountSupports: [captured, secondSource]);
        That(withFixed.Monsters.Count == 3 && withFixed.Monsters.Count(actor => actor.AccountSupport is null) == 1,
            "同职业两个小号与原固定支援同时保留，固定模板不替换任一小号");
        That(DungeonMonsterPlan.FromRoom(sourceRoom, 98, 10, companionRows: [], accountSupports: [captured], suppressCompanions: true)
            .Monsters.Count == 0, "明确禁止支援的场景同时排除固定和小号演员");
        var receipt = new FormalDungeonReceipt(source, 1, 1, entry,
            new(new(source.Id, 0, 0, Guid.NewGuid(), 1), SinglePlayerDungeonPhase.Loading, map, []),
            new(new(map, [], [], []), companions), 1234) { PartySlot = 2, SupportPlayerMask = 4, SupportMembers = solo };
        byte[] wire = DungeonSupportPackets.Roster(receipt, 7);
        That(wire.Length == 68 && BinaryPrimitives.ReadUInt32LittleEndian(wire) == 0x31545053 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(4)) == 7 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(8)) == 103 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(12)) == 3 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(16)) == 1234 &&
            wire[20] == 1 && wire[21] == 2 && wire[22] == 3 && wire[23] == 4 &&
            BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(24)) == source.Id && wire[26] == 2,
            "SPT1头绑定实际场景序号、地图、种子、本人身份和真人人数，保留固定字节合同");
        That(wire[32] == 0 && wire[33] == 4 && BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(36)) == 101 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(40)) == companions[1].MonsterId &&
            wire[44] == 1 && wire[45] == 1 && wire[56] == 3 && wire[57] == 7,
            "队位和职业与实际对象key/变体逐项一致，不填真人端点或虚构角色ID");
        foreach (var invalid in new[] { receipt with { SupportPlayerMask = 0 }, receipt with { PartySlot = 4 },
            receipt with { SupportPlayerMask = 5 }, receipt with { SupportMembers = [solo[0], solo[0]] } })
        {
            try { DungeonSupportPackets.Roster(invalid, 7); }
            catch (InvalidDataException) { That(true, "名册拒绝无本人、越界或覆盖真人的队位"); continue; }
            throw new InvalidOperationException("非法名册编码未拒绝");
        }
        That(DungeonSupportPackets.Roster(receipt with { SupportMembers = [] }, 8).Length == 32,
            "空名册仍发送场景合同用于撤销旧支援头像");
        var pet = new InventoryItem(103, new(InventoryListType.Equipment, 26), new(5001, ItemKind.Creature, 103))
        { Creature = new() { Name = "小号宠物", Satiety = 77, Experience = 321, Level = 5, TailFlag = 1,
            SatietyFraction = 12000, FeedEffectExpiresAt = now.ToUnixTimeSeconds() + 30, FeedSkillRecoveryRate = -20 } };
        var petSkin = new InventoryItem(104, new(InventoryListType.Equipment, 33), new(5002, ItemKind.Creature, 104))
        { Creature = new() { Name = "皮肤", Mode = 1, Mode1Field0 = 10, Mode1Field1 = 22, Experience = 16, Level = 2 } };
        var bagPet = new InventoryItem(105, new(InventoryListType.Pet, 3), new(5003, ItemKind.Creature, 105))
        { Creature = new() { Name = "未装备" } };
        captured = captured with { Character = captured.Character with {
            Inventory = captured.Character.Inventory with { Items = captured.Character.Inventory.Items.AddRange(new[] { pet, petSkin, bagPet }) } } };
        var mirrorMember = solo[0] with { Source = captured,Actor=solo[0].Actor with {MonsterId=captured.TemplateId,AccountSupport=captured} };
        var mirrorReceipt = receipt with { Character = source with { Id = 98 }, Entry = entry with { CharacterId = 98 },
            SupportMembers = solo.SetItem(0, mirrorMember) };
        var attributes = new CharacterStats(1001, 2002, 100, 200, 300, 400, -1, -2, 3, 4, 1000, 50, 60, 70, 80, 90, 100, 110);
        byte[] sourceWire = AccountSupportPackets.Source(mirrorReceipt, 7, mirrorMember, captured, attributes, 12, now, marriage);
        using (var input = new BinaryReader(new MemoryStream(sourceWire)))
        {
            That(input.ReadUInt32() == 0x31534341, "ACS1与固定支援名册使用独立明确的载荷类型");
            input.BaseStream.Position = 32;
            That(input.ReadUInt16() == 101 && input.ReadUInt16() == 99 && input.ReadInt64() == 71 &&
                input.ReadByte() == 4 && input.ReadByte() == 33 && input.ReadByte() == 95,
                "原生装载保留小号真实key/ID/revision/职业，不继承主号资料");
            input.BaseStream.Position = 64 + BinaryPrimitives.ReadInt32LittleEndian(sourceWire.AsSpan(60));
            int quickCount = input.ReadByte();
            That(quickCount == 2 && input.ReadByte() == 0 && input.ReadUInt16() == 45 && input.ReadByte() == 20 &&
                input.ReadByte() == 11 && input.ReadUInt16() == 238 && input.ReadByte() == 3,
                "原生准用名单保留实际当前十二格和技能等级");
            That(input.ReadByte()==2 && input.ReadUInt16()==20 && input.ReadUInt16()==45,
                "自动技能保留当前已学BUFF名单，未放当前快捷栏也不丢失");
            That(input.ReadByte() == 13, "原生组件包含BUFF登记、皮肤、收集箱、独立身份、契约装备、宠物、艾肯与公会来源");
            var components = new byte[13][];
            for (int n = 0; n < components.Length; n++) components[n] = input.ReadBytes(input.ReadInt32());
            That(input.BaseStream.Position == input.BaseStream.Length && components.All(block => block.Length > 0),
                "各组件长度闭合，无未声明尾数据");
            byte[] player = TownPackets.Player(captured.Character, attributes, 12, utcNow: now);
            That(components[0].AsSpan().SequenceEqual(player.AsSpan(32, 93)),
                "小号89字节基础属性与同角色本人Player完全一致");
            int offset = 126;
            foreach (int component in new[] { 2, 3, 4, 5 })
            {
                That(components[component].AsSpan().SequenceEqual(player.AsSpan(offset, components[component].Length)),
                    "完整装备实例/登记换装/名称装饰/两技能树与本人Player的相同来源逐字节一致");
                offset += components[component].Length;
            }
            using var expectedBoxes = new MemoryStream();
            expectedBoxes.WriteByte(2);
            foreach (var box in boxes)
                expectedBoxes.Write(CollectBoxPackets.State(box, captured.Character.CollectBox, 2, now.ToUnixTimeSeconds()));
            That(components[7].AsSpan().SequenceEqual(expectedBoxes.ToArray()),
                "全部收集箱及选中、期限和真实已放宝珠与本人原生初始化通知逐字节一致");
            byte[] actor = TownPackets.Actor(captured.Character, default, utcSeconds: now.ToUnixTimeSeconds(),
                adventureName: captured.AdventureName, premiumPcRoom: captured.PremiumPcRoom,
                returningAdventurerType: captured.ReturningAdventurerType, marriage: marriage);
            That(components[8].Length == 120 && components[8].AsSpan(0, 116).SequenceEqual(actor.AsSpan(5, 116)),
                "婚戒婚房、幻化、队伍边框及礼遇身份与同小号本人Actor逐字节一致");
            That(components[8][23] == 4 && components[8][24] == 3 &&
                BinaryPrimitives.ReadUInt32LittleEndian(components[8].AsSpan(25)) == 85 && components[8][88] == 1 &&
                components[8][116] == 1 && components[8][117] == 1 &&
                BinaryPrimitives.ReadUInt16LittleEndian(components[8].AsSpan(118)) == 2,
                "婚房真实家具分、婚戒等级、礼遇/黑钻期限及网吧/回归分别来自小号冻结来源");
            That(components[9].Length == 9 && components[9][0] == 2 &&
                BinaryPrimitives.ReadInt32LittleEndian(components[9].AsSpan(1)) == 7001 &&
                BinaryPrimitives.ReadInt32LittleEndian(components[9].AsSpan(5)) == 7002,
                "契约装备逐条保留目录原始ID，不由客户端借用主角全局选择");
            using var petInput = new BinaryReader(new MemoryStream(components[10]));
            That(petInput.ReadByte() == 2, "小号只装载已装备宠物及皮肤，不借用主号或背包中的其他宠物");
            foreach (var expectedPet in new[] { pet, petSkin })
            {
                That(petInput.ReadByte() == expectedPet.Position.Index && petInput.ReadInt32() == expectedPet.Core.ItemId,
                    "宠物模板与本体、皮肤槽位来自真实装备");
                byte[] nativePet = DfoServer.Network.Builders.Inventory.InventoryPackets.Creatures(new([expectedPet]));
                That(petInput.ReadBytes(nativePet.Length - 1).AsSpan().SequenceEqual(nativePet.AsSpan(1)),
                    "宠物UID、等级、模式、经验、名称及标记与本人原生105记录逐字节一致");
                That(petInput.ReadInt32() == expectedPet.Creature!.SatietyFraction &&
                    petInput.ReadInt64() == expectedPet.Creature.FeedEffectExpiresAt &&
                    petInput.ReadInt32() == expectedPet.Creature.FeedSkillRecoveryRate,
                    "本局宠物完整保留饱食余量及饲料期限、技能恢复来源");
            }
            That(petInput.BaseStream.Position == petInput.BaseStream.Length, "宠物独立组件长度闭合");
            That(components[11].AsSpan().SequenceEqual(new byte[] { 2, 7, 3, 1, 2, 0, 0, 0, 2, 9, 6, 4, 5, 6, 7, 0, 3 }),
                "艾肯定义按原生八字节记录保留索引、件数、全部选项和品级，包含登记装备来源");
            using var guildInput = new BinaryReader(new MemoryStream(components[12]));
            That(guildInput.ReadByte() == 3, "公会战斗来源包含守护神及两种有效属性福利");
            foreach (var benefit in captured.GuildBenefits)
                That(guildInput.ReadByte() == benefit.Type && guildInput.ReadUInt32() == benefit.Value &&
                    guildInput.ReadInt64() == benefit.ExpiresUnix,
                    "公会ID及绝对期限无损保留，不由客户端借用主号会籍");
            That(guildInput.BaseStream.Position == guildInput.BaseStream.Length, "公会组件无未声明尾数据");
            byte[] laterWire = AccountSupportPackets.Source(mirrorReceipt, 8, mirrorMember, captured, attributes, 12,
                now.AddMinutes(1), marriage);
            That(laterWire.AsSpan(laterWire.Length - components[12].Length).SequenceEqual(components[12]),
                "过房或福利到期后重发仍保留冻结绝对期限，不重新续期");
        }
        NativeSourceFixture = sourceWire;
        var conflictingSets = captured with { Character = captured.Character with { Inventory = captured.Character.Inventory with {
            Items = captured.Character.Inventory.Items.Select(item => item.Uid == switchItem.Uid
                ? item with { Core = item.Core with { EchonSet = new(7, 6, 4, 5, 6, 7, 3) } } : item).ToImmutableArray() } } };
        foreach (var invalid in new[] { captured with { QuickSlots = [] }, captured with { AiKind = SupportCompanionKind.Guangbing }, conflictingSets })
        {
            var invalidMember = mirrorMember with { Source = invalid };
            var invalidReceipt = mirrorReceipt with { SupportMembers = solo.SetItem(0, invalidMember) };
            try { AccountSupportPackets.Source(invalidReceipt, 7, invalidMember, invalid, attributes, 12, now, marriage); }
            catch (InvalidDataException) { That(true, "拒绝脱离真实当前技能栏或职业的装载计划"); continue; }
            throw new InvalidOperationException("非法小号原生装载未拒绝");
        }
        foreach (ImmutableArray<GuildBenefit> benefits in new ImmutableArray<GuildBenefit>[] {
            default, [new(7, 169, 0)], [new(3, 0, 0)], [new(5, (uint)int.MaxValue + 1, 0)],
            [new(3, 169, -1)], [new(0, 168, 1)],
            [.. Enumerable.Repeat(new GuildBenefit(3, 169, 0), 256)] })
        {
            var invalid = captured with { GuildBenefits = benefits };
            var invalidMember = mirrorMember with { Source = invalid };
            var invalidReceipt = mirrorReceipt with { SupportMembers = solo.SetItem(0, invalidMember) };
            try { AccountSupportPackets.Source(invalidReceipt, 7, invalidMember, invalid, attributes, 12, now, marriage); }
            catch (InvalidDataException) { That(true, "公会来源拒绝缺失、非法类型/ID/期限及超长记录"); continue; }
            throw new InvalidOperationException("非法公会来源未拒绝");
        }
        var withoutGuild = captured with { GuildBenefits = [] };
        var withoutGuildMember = mirrorMember with { Source = withoutGuild };
        var withoutGuildReceipt = mirrorReceipt with { SupportMembers = solo.SetItem(0, withoutGuildMember) };
        byte[] noGuildWire = AccountSupportPackets.Source(withoutGuildReceipt, 7, withoutGuildMember, withoutGuild, attributes, 12, now, marriage);
        That(noGuildWire[^1] == 0 && noGuildWire.Length == sourceWire.Length - 39,
            "无会籍小号发送明确空公会组件，不借用其他角色来源");
        foreach (ChatRequestType channel in Enum.GetValues<ChatRequestType>())
            foreach (byte awakening in new byte[] { 1, 2 })
                That(SupportAwakening.FromChat(new((byte)channel, 65535, uint.MaxValue, 1, awakening.ToString())
                    { TargetName = "其他玩家" }) == awakening,
                    "全频道完整觉醒指令只选择本人支援，不从请求层号或收件人取得施法者");
        foreach (string text in new[] { "", " 1", "1 ", "11", "１", "2\n", "#1", "1\0" })
            That(SupportAwakening.FromChat(new(3, 0, 0, checked((uint)text.Length), text)) == 0,
                "非完整单字消息不能误触发觉醒");
        That(SupportAwakening.FromChat(new(255, 0, 0, 1, "1")) == 0 &&
            SupportAwakening.FromChat(new(3, 0, 0, 2, "1")) == 0, "非法频道或文本长度不能触发觉醒");
        byte[] command = DungeonSupportPackets.Awakening(receipt, 7, 2, 31);
        That(command.Length == 32 && command[22] == 0 && command[27] == 2 &&
            BinaryPrimitives.ReadUInt32LittleEndian(command.AsSpan(28)) == 31 &&
            command.AsSpan(0, 22).SequenceEqual(wire.AsSpan(0, 22)) &&
            command.AsSpan(23, 4).SequenceEqual(wire.AsSpan(23, 4)),
            "觉醒包继承真实房间与本人身份，不携带能指定队友演员的客户端参数");
        foreach ((byte stage, uint sequence) in new (byte, uint)[] { (0, 1), (3, 1), (1, 0) })
        {
            try { DungeonSupportPackets.Awakening(receipt, 7, stage, sequence); }
            catch (ArgumentOutOfRangeException) { That(true, "拒绝非法觉醒及零序号"); continue; }
            throw new InvalidOperationException("非法觉醒编码未拒绝");
        }
        var joined = DungeonSupportParty.Arrange([0, 2, 3], companions);
        That(joined.Length == 1 && joined[0].Slot == 1 && joined[0].ObjectKey == 101 &&
            DungeonSupportParty.Arrange([0, 1, 2, 3], companions).IsEmpty,
            "真人占位后按实际空槽重排，满员时支援名册清空");
        foreach (byte[] invalid in new byte[][] { [], [0, 0], [4], [0, 1, 2, 3, 4] })
        {
            try { DungeonSupportParty.Arrange(invalid, companions); }
            catch (ArgumentException) { That(true, "拒绝非法真人槽名册"); continue; }
            throw new InvalidOperationException("非法真人槽未拒绝");
        }
        foreach (var invalid in new[] { new[] { companions[0], companions[0] },
            new[] { companions[0] with { IsFriendly = false } },
            new[] { Companion(104, 5409) }, new[] { companions[0] with { ObjectKey = 0 } } })
        {
            try { DungeonSupportParty.Arrange([0], invalid); }
            catch (ArgumentException) { That(true, "拒绝重复、非友方、旧人偶和空key支援"); continue; }
            throw new InvalidOperationException("非法支援身份未拒绝");
        }
        Console.WriteLine($"PASS {Count - before} 小号支援真实来源与四人队位断言");
    }
}
