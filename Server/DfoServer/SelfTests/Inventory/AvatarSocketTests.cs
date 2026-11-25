using DfoServer.Game.Characters;
using DfoServer.Game.Accounts;
using DfoServer.Persistence;
using System.Text.Json;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers.Inventory;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing.Inventory;

internal static class AvatarSocketTests
{
    public static void RunCore()
    {
        int checks = Count;
        using (var stream = new MemoryStream())
        {
            using var writer = new BinaryWriter(stream);
            var saved = new AvatarDetail { Socket0 = AvatarSocket.Empty(239), Socket1 = new(239, 3001),
                Socket2 = new(16, 3002), Socket3 = new(0xFFEF, 3003) };
            ItemListProtocolWriter.WriteAvatarSockets(writer, saved);
            That(stream.ToArray().SequenceEqual(Convert.FromHexString(
                "1E000000EFFF00000000EFFFB90B00001000BA0B0000EFFFBB0B0000000000000000")),
                "原生02973D10只接收FFEF多色孔且0384C660仅在emblemId==0时绘制未镶嵌灰字；旧存档239->FFEF且未镶嵌-1投影为0");
            That(saved.Socket0 == AvatarSocket.Empty(239) && saved.Socket1 == new AvatarSocket(239, 3001),
                "协议映射不改写已保存的孔型与徽章");
        }
        using (var openedStream = new MemoryStream())
        {
            using var openedWriter = new BinaryWriter(openedStream);
            var emptyTyped = new AvatarDetail
            {
                Socket0 = AvatarSocket.Empty(1), Socket1 = AvatarSocket.Empty(2),
                Socket2 = AvatarSocket.Empty(16), Socket3 = new(8, 0)
            };
            ItemListProtocolWriter.WriteAvatarSockets(openedWriter, emptyTyped);
            That(openedStream.ToArray().SequenceEqual(Convert.FromHexString(
                "1E000000010000000000020000000000100000000000080000000000000000000000")),
                "A/B/S/D开孔空槽无论是模型哨兵-1还是历史0，线上徽章均写0");
        }
        const string skin = "[equipment type]\n`[skin avatar]` 0\n[grade]\n2\n";
        const string types = "[avatar type select]\n7 0 0 1000 0 0 0 0 0 0 4000 0 0 0 0 0 0 4400 0 0 2 `[M socket]` `[M socket]`\n[/avatar type select]";
        That(ItemCatalog.ReadAvatarSockets(new PvfDocument(skin + types)) == new AvatarSocketTypes(239, 239, 0, 0, 0),
            "特殊皮肤直接创建沿声明的永久带孔类型生成双彩孔，不依赖礼包类型索引");
        That(ItemCatalog.ReadAvatarSockets(new PvfDocument(skin.Replace("\n2\n", "\n1\n") + types)) == default &&
            ItemCatalog.ReadAvatarSockets(new PvfDocument(skin + "[avatar emblem socket num]\n0\n" + types)) == default &&
            ItemCatalog.ReadAvatarSockets(new PvfDocument(skin + types.Replace("2 `[M socket]` `[M socket]`", "0"))) == default,
            "普通高级皮肤、显式零孔及未声明孔型的特殊皮肤不自动开孔");
        byte[] body = [0, 0, 100, 0, 0, 0, 74, 0];
        var request = AvatarSocketRequests.Read(body);
        That(request == new AvatarSocketRequest(0, 100, 74), "C206按8字节读取时装槽、模板、材料槽");
        foreach (byte[] bad in new byte[][] { [], body[..^1], [.. body, 0], [255, 255, 100, 0, 0, 0, 74, 0],
            [0, 0, 0, 0, 0, 0, 74, 0], [0, 0, 100, 0, 0, 0, 255, 255] })
            Reject<InvalidDataException>(() => AvatarSocketRequests.Read(bad), "C206拒绝截断、附加及非法实例字段");
        That(AvatarSocketPackets.Success(260, 300).SequenceEqual(new byte[] { 1, 4, 1, 44, 1 }) &&
            AvatarSocketPackets.Failure().SequenceEqual(new byte[] { 0, 4, 0 }), "ACK206成功仅两个u16，失败含公共u16错误码");

        var sourceTemplate = Template(7421, ItemKind.Consumable, 3);
        var template = Template(100, ItemKind.Avatar, 3) with { Rarity = 0, EquipmentSlot = 3 };
        var raw = new RecoveryConsumableFile(7421, "opener.stk",
            new(7421, "opener.stk", new("[waste]", [0]), 10, null, null, 1, null, [])
            { HasActionType = true, ActionDeclaration = new("[add avatar socket]", [2]) },
            null, null, null, null, ["grade", "action type"], []);
        var opener = AvatarSocketOpenerDefinition.Parse(raw, sourceTemplate)!;
        That(opener is { Mode: 2 } && opener.Allows(template) && !opener.Allows(template with { Grade = 2 }) &&
            !opener.Allows(template with { EquipmentSlot = 8 }) && (opener with { Mode = 3 }).Allows(template with { EquipmentSlot = 8 }),
            "grade相同而非rarity相同；参数2排除皮肤，参数3允许皮肤及其他同grade装扮");
        That((opener with { Mode = 0 }).Allows(template) && !(opener with { Mode = 1 }).Allows(template) &&
            !(opener with { Mode = 0 }).Allows(template with { CloneAvatar = true }) &&
            (opener with { Mode = 1 }).Allows(template with { CloneAvatar = true }), "参数0/1分别限制普通及克隆装扮");
        var artifact = template with { Grade = 4, Rarity = 3 };
        That(opener.Allows(artifact) && opener.Allows(artifact with { CloneAvatar = true }) &&
            !opener.Allows(artifact with { Grade = 5 }) && !opener.Allows(artifact with { EquipmentSlot = 8 }),
            "7421保留稀有用途并扩展神器普通及克隆装扮，仍排除皮肤和未知等级");
        That(!(opener with { Item = sourceTemplate with { Id = 7422 } }).Allows(artifact) &&
            !(opener with { Item = sourceTemplate with { Grade = 1 } }).Allows(artifact) &&
            !(opener with { AllowedTargets = [101] }).Allows(artifact) &&
            (opener with { AllowedTargets = [100] }).Allows(artifact),
            "神器扩展仅限原等级的7421，其他开孔器及资源白名单保持原资格");
        var limited = AvatarSocketOpenerDefinition.Parse(raw with { DeclaredFields = ["add socket limited avatar"] }, sourceTemplate, [100])!;
        That(limited.Allows(template) && !limited.Allows(template with { Id = 101 }), "白名单按模板限制，不能只检查grade");
        foreach (var bad in new[]
        {
            raw with { Diagnostics = ["duplicate"] }, raw with { DeclaredFields = ["total usable count"] },
            raw with { DeclaredFields = ["add socket limited avatar"] },
            raw with { Stackable = raw.Stackable with { ActionDeclaration = new("[add avatar socket]", [4]) } },
            raw with { Stackable = raw.Stackable with { ActionDeclaration = new("[add avatar socket]", [2, 3]) } },
            raw with { Stackable = raw.Stackable with { ActionDeclaration = new("[upgrade inventory]", []) } },
            raw with { Stackable = raw.Stackable with { HasUseActionPacket = true, DeclaredUseActionPacket = 1 } }
        })
            That(AvatarSocketOpenerDefinition.Parse(bad, sourceTemplate) is null, "畸形、未知参数、无效白名单及其他动作拒绝");

        var avatar = AvatarPackageCatalog.ParseAvatar("[avatar type select]\n0 0 0 0 0 0 0\n0 0 0 0 0 0 3 `[S socket]` `[C socket]` `[C socket]`\n[/avatar type select]");
        var normalizedRareCoat = AvatarPackageCatalog.ParseAvatar(
            "[equipment type]\n`[coat avatar]` 0\n[grade]\n3\n[avatar type select]\n0 0 0 0 0 0 2 `[C socket]` `[C socket]`\n0 0 0 0 0 0 0\n[/avatar type select]");
        That(normalizedRareCoat.Types.Any(type => type.Sockets == new AvatarSocketTypes(16, 4, 4, 0, 0)),
            "稀有上衣/下装PVF仅声明双绿孔时补齐白金槽位");
        var source = new InventoryItem(11, request.Material, new(7421, ItemKind.Consumable, 2) { SortLockFlag = 1, ExpireTime = 1200 });
        var target = new InventoryItem(12, request.Target, new(100, ItemKind.Avatar, 12) { Attr = 7, Durability = 3, SortLockFlag = 1 })
        { Avatar = new() { ExpireTime = 1100, ClearAvatarId = 1234, Color1 = 3, Color2 = 4 } };
        var character = new Character(1, 0, "Socket", 0, new(1, 0, 10, 10), null)
            { Level = 95, Inventory = new([source, target], Gold: 1234) };
        var result = Plan(character);
        That(result.Accepted && result.Plan!.After.Find(request.Material) == source with { Core = source.Core with { Value = 1 } } &&
            result.Plan.After.Find(request.Target) == target with { Avatar = target.Avatar with
            { Socket0 = AvatarSocket.Empty(16), Socket1 = AvatarSocket.Empty(4), Socket2 = AvatarSocket.Empty(4) } } &&
            result.Plan.After.Gold == 1234 && character.Inventory.Find(request.Target) == target,
            "按完整资源开三孔且只扣一个源，保留完整UID、核心、染色、克隆外观、期限和金币，不修改原快照");
        var legacyTarget = target with { Avatar = target.Avatar with { Socket0 = new(4, 3001), Socket1 = AvatarSocket.Empty(4) } };
        var artifactResult = InventoryAvatarSocketService.Plan(character, request, opener, artifact, avatar, out _, 1000);
        That(artifactResult.Accepted && JsonSerializer.Serialize(artifactResult.Plan!.After) == JsonSerializer.Serialize(result.Plan!.After),
            "神器沿同一开孔规划保留完整UID、染色、克隆来源和期限，仅消费一个7421并写入声明孔型");
        That(!InventoryAvatarSocketService.Plan(Role(source, target with { Avatar = target.Avatar with { Socket0 = new(4, 3001) } }),
            request, opener, artifact, avatar, out _, 1000).Accepted,
            "神器扩展仍拒绝覆盖任何已开孔或已镶嵌徽章，不消费7421");
        var legacyUpgrade = Plan(Role(source, legacyTarget));
        That(legacyUpgrade.Accepted && legacyUpgrade.Plan!.After.Find(request.Target) == legacyTarget with
            { Avatar = legacyTarget.Avatar with { Socket0 = AvatarSocket.Empty(16), Socket1 = new(4, 3001), Socket2 = AvatarSocket.Empty(4) } },
            "历史已开双绿孔的稀有上衣/下装可再用7421补齐首槽白金孔并保留已镶嵌绿孔徽章");
        That(result.Plan!.CharacterPrecondition!.Matches(character, 1099) &&
            !result.Plan.CharacterPrecondition.Matches(character, 1100) &&
            !result.Plan.CharacterPrecondition.Matches(character with { Revision = 1 }, 1000), "提交复验最早期限及revision");
        foreach (var invalid in new[]
        {
            Role(source with { Uid = 0 }, target), Role(source, target with { Uid = 0 }),
            Role(source with { Core = source.Core with { EquipmentLockId = 1 } }, target),
            Role(source, target with { Core = target.Core with { EquipmentLockId = 1 } }),
            Role(source with { Core = source.Core with { ExpireTime = 1000 } }, target),
            Role(source, target with { Avatar = target.Avatar with { ExpireTime = 1000 } }),
            Role(source, target with { Avatar = null }), Role(source, target with { Position = new(InventoryListType.Equipment, 3) }),
            Role(source, target with { Avatar = target.Avatar with { Socket4 = AvatarSocket.Empty(1) } }),
            Role(source, target with { Avatar = target.Avatar with { Socket0 = new(0, 200) } }),
            character with { Inventory = result.Plan.After }, character with { Level = 0 }
        })
            That(Plan(invalid) is { Accepted: false, Plan: null }, "锁定、期限、无详情、穿戴、已有孔或徽章及重复请求不消费源");
        That(!InventoryAvatarSocketService.Plan(character, request with { TargetItemId = 101 }, opener, template, avatar, out _, 1000).Accepted &&
            !InventoryAvatarSocketService.Plan(character, request, null, template, avatar, out _, 1000).Accepted &&
            !InventoryAvatarSocketService.Plan(character, request, opener, template, avatar with { Types = [] }, out _, 1000).Accepted &&
            !InventoryAvatarSocketService.Plan(character, request, opener, template, avatar with
            { Types = [new(0, default), new(0, new(1, 1, 0, 0, 0)), new(0, new(2, 2, 0, 0, 0))] }, out _, 1000).Accepted,
            "错误模板、非开孔源、无孔声明及冲突孔型均拒绝");
        string root = Path.Combine(Path.GetTempPath(), "S5A9-avatar-socket-clock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            using var owner = new AccountOwners().Acquire("socket-clock", () => { });
            var persisted = repository.Create(owner, new("ClockSocket", character.Position, character.Return)
                { Level = character.Level, Inventory = character.Inventory with { Items = [source with { Uid = 0 }, target with { Uid = 0, Core = target.Core with { Value = 0 } }] } });
            var clock = new ConsumableUseSessionTests.FakeClock();
            clock.Advance(DateTimeOffset.FromUnixTimeSeconds(1000) - clock.GetUtcNow());
            var pending = InventoryAvatarSocketService.Plan(persisted, request, opener, template, avatar, out _, clock: clock);
            That(pending.Accepted && pending.Plan!.CharacterPrecondition!.Matches(persisted),
                "历史有效时钟同时用于开孔规划和提交前置，不混用实际系统日期");
            string unchanged = JsonSerializer.Serialize(repository.LoadCharacter(owner, persisted.Slot));
            clock.Advance(TimeSpan.FromSeconds(100));
            Reject<InventoryQualificationExpiredException>(() => InventoryService.Commit(repository, owner, persisted, pending),
                "到期前规划在恰到期提交时拒绝，不沿用旧时间快照");
            That(JsonSerializer.Serialize(repository.LoadCharacter(owner, persisted.Slot)) == unchanged,
                "恰到期提交拒绝保持真实仓储源数量、全部孔位、核心、金币及revision不变");
            That(!InventoryAvatarSocketService.Plan(persisted, request, opener, template, avatar, out _, clock: clock).Accepted,
                "相同时钟到期后重新规划也拒绝");
        }
        finally { if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, recursive: true); }
        Console.WriteLine($"PASS {Count - checks} 时装开孔解析、资格及完整实例断言");

        Character Role(InventoryItem from, InventoryItem to) => character with { Inventory = character.Inventory with { Items = [from, to] } };
        InventoryResult Plan(Character role) => InventoryAvatarSocketService.Plan(role, request, opener, template, avatar, out _, 1000);
    }

    public static void RunResources(ItemCatalog items, AvatarPackageCatalog avatars)
    {
        foreach (int id in new[] { 101580164, 101580166, 414580076, 401590018, 401590019 })
        {
            var template = items.Get(id);
            var item = InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Avatar, 0),
                InventoryRewardGrantService.Create(template));
            That(item.Avatar is { Socket0: { Type: 239, EmblemId: -1 }, Socket1: { Type: 239, EmblemId: -1 },
                Socket2.Type: 0, Socket3.Type: 0, Socket4.Type: 0 }, "真实特殊皮肤与金秋光环直接创建双彩孔 " + id);
        }
        That(items.Get(415580044).AvatarSockets == default && items.Get(401590017).AvatarSockets == default,
            "需开孔器的普通高级皮肤和无孔光环不因同部位被自动补孔");
        That(items.AvatarSocketOpener(7421) is { Item.Grade: 3, Mode: 2 } rare && rare.Allows(items.Get(101550535)) &&
            rare.Allows(items.Get(401550235)) && items.Get(401550235) is { Grade: 4, EquipmentSlot: 0 } &&
            items.AvatarSocketOpener(10301316) is { Item.Grade: 1, Mode: 3 } skin && skin.Allows(items.Get(415580044)) &&
            avatars.GetAvatar(101550535).Types.Any(type => type.Sockets == new AvatarSocketTypes(1, 1, 0, 0, 0)) &&
            avatars.GetAvatar(401550235).Types.Any(type => type.Sockets == new AvatarSocketTypes(1, 1, 0, 0, 0)) &&
            avatars.GetAvatar(415580044).Types.Any(type => type.Sockets == new AvatarSocketTypes(239, 239, 0, 0, 0)) &&
            avatars.GetAvatar(415500018).Types.Any(type => type.Sockets == new AvatarSocketTypes(16, 4, 4, 0, 0)) &&
            avatars.GetAvatar(415510018).Types.Any(type => type.Sockets == new AvatarSocketTypes(16, 4, 4, 0, 0)),
            "真实7421、10301316分别匹配稀有帽子双红孔、高级皮肤双多色孔及女圣职者天空上下装白金+双绿孔");
        foreach (int id in new[] { 10014841, 10093555 })
        {
            var limited = items.AvatarSocketOpener(id);
            That(limited is { AllowedTargets.Count: > 0 } && !limited.Allows(items.Get(101550535)), "真实限定开孔器保留模板白名单 " + id);
        }
    }

    static ItemTemplate Template(int id, ItemKind kind, int grade) => new(id, kind, 0, 1, 0,
        kind == ItemKind.Avatar ? 1 : 10, 0, 2, grade, "[free]", ushort.MaxValue, 0, "socket");
}
