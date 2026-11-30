using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Dungeons;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class DazzlementTowerAdmissionTests
{
    static DazzlementTowerCatalog CreateSampleCatalog()
    {
        var strings = new List<string>
        {
            "[max layer]",
            "[basic reward item index]",
            "[basic reward drop count]",
            "[/basic reward drop count]",
            "[base layer dungeon index]",
            "[open slot key item index]",
            "[open reward slot]",
            "[/open reward slot]",
            "[dungeon list]",
            "[/dungeon list]",
            "[drop list]",
            "[/drop list]",
        };
        int Idx(string s) => strings.IndexOf(s);
        var tokens = new List<PvfToken>
        {
            new(3, Idx("[max layer]")), new(0, 7),
            new(3, Idx("[basic reward item index]")), new(0, 10307465),
            new(3, Idx("[basic reward drop count]")), new(0, 4), new(0, 100), new(0, 5), new(0, 100), new(0, 6), new(0, 100), new(3, Idx("[/basic reward drop count]")),
            new(3, Idx("[base layer dungeon index]")), new(0, 7601),
            new(3, Idx("[open slot key item index]")), new(0, 10307466),
            new(3, Idx("[open reward slot]")), new(0, 3), new(0, 1), new(0, 5), new(0, 2), new(0, 7), new(0, 3), new(3, Idx("[/open reward slot]")),
            new(3, Idx("[dungeon list]")), new(0, 7601), new(0, 0), new(0, 8000), new(0, 7651), new(0, 1), new(0, 1500), new(0, 7701), new(0, 2), new(0, 500), new(3, Idx("[/dungeon list]")),
            new(3, Idx("[drop list]")), new(0, 0), new(0, 1), new(0, 10307460), new(0, 8800), new(0, 1), new(0, 10307440), new(0, 1200), new(0, 1), new(3, Idx("[/drop list]")),
            new(3, Idx("[drop list]")), new(0, 1), new(0, 2), new(0, 10307460), new(0, 8000), new(0, 1), new(0, 10307439), new(0, 2000), new(0, 1), new(3, Idx("[/drop list]")),
            new(3, Idx("[drop list]")), new(0, 2), new(0, 3), new(0, 10307439), new(0, 7000), new(0, 1), new(0, 10307441), new(0, 3000), new(0, 1), new(3, Idx("[/drop list]")),
        };
        return new DazzlementTowerCatalog(tokens, i => strings[i]);
    }

    internal static void RunCore()
    {
        int before = Count;
        var catalog = CreateSampleCatalog();
        That(catalog.SelectDungeon(_ => 0).DungeonId == 7601 &&
            catalog.SelectDungeon(_ => 8000).DungeonId == 7651 &&
            catalog.SelectDungeon(_ => 9500).DungeonId == 7701,
            "眩惑地下城列表按区间权重精确抽样");
        That(catalog.RollBasicRewardCount(_ => 0) == 4 &&
            catalog.RollBasicRewardCount(_ => 100) == 5 &&
            catalog.RollBasicRewardCount(_ => 200) == 6,
            "眩惑基础邪念体数量按权重抽取 4/5/6");

        var boundary = DateTimeOffset.Parse("2026-10-29T06:00:00+08:00");
        var previous = DazzlementTowerAdmission.At(boundary.AddTicks(-1));
        var next = DazzlementTowerAdmission.At(boundary);
        That(previous.Week == 20261022 && next.Week == 20261029 && next.Day == previous.Day + 1,
            "眩惑周四06:00同时切换日资格和周绑定，不用UTC零点");
        var ordinaryDay = DazzlementTowerAdmission.At(boundary.AddDays(-1));
        That(ordinaryDay.Week == previous.Week && ordinaryDay.Day == previous.Day,
            "周三06:00切日不换周");
        previous = DazzlementTowerAdmission.At(boundary.AddDays(-3));

        Bytes(DazzlementTowerPackets.State(0), new byte[11], "1605 type0未入场完整11B正文");
        Bytes(DazzlementTowerPackets.State(1), [0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0],
            "1605已用资格只写offset6，不把日用量写到层进度或领奖标志");
        Bytes(DazzlementTowerPackets.State(1, 7, 1, 1), [0, 7, 0, 0, 0, 1, 1, 0, 0, 0, 1],
            "1605 type0完整编码7层进度、通关与未领周结算标志");
        Reject<InvalidDataException>(() => DazzlementTowerPackets.State(2), "每日上限1不截断非法计数");

        var progress = DazzlementTowerProgress.Initial(previous.Week);
        for (int floor = 1; floor <= 7; floor++)
        {
            progress = progress.AdvanceFloor(catalog, 5, [(10307460 + floor, 1)], out int? unlockedSlot);
            int? expectedSlot = floor switch { 3 => 1, 5 => 2, 7 => 3, _ => null };
            That(unlockedSlot == expectedSlot, $"第{floor}层精确开槽校验");
        }
        That(progress.ClearedFloors == 7 && progress.BasicRewardCount == 35 &&
            progress.Slots.All(slot => slot is { Unlocked: true, Claimed: false }) &&
            progress.Stash.Length == 7,
            "眩惑7层递进累积基础邪念体、3个开锁选择槽与7格储物箱");
        That(progress.EntryRejection(previous, catalog) == "dazzlement-weekly-floors-cleared",
            "同周第7层通关后阻止继续入场");
        That(progress.EntryRejection(next, catalog) == "dazzlement-unclaimed-weekly-reward",
            "跨周仍有未领取奖励时阻断新周入场并置位 hasUnclaimedWeeklySettlement");

        var rolloverView = progress.ToView(next, catalog, usedToday: 0);
        That(rolloverView.ClearedFloors == 7 && rolloverView.AllCleared && rolloverView.HasUnclaimedWeeklySettlement &&
            rolloverView.Slots[0] == new DazzlementSelectSlotView(false, true, 10307465, 35),
            "跨周未领奖视图正确填充+0x78=1与0号位基础邪念体");
        byte[] stateFullBytes = DazzlementTowerPackets.StateFull(rolloverView);
        That(stateFullBytes[0] == 3 && stateFullBytes[1] == 7 && stateFullBytes[5] == 1 &&
            stateFullBytes[6] == 0 && stateFullBytes[10] == 1 && stateFullBytes[11] == 4,
            "1605 subType3 头部、4个选择槽与储物箱计数编码符合 ARAD.exe 006F8F20");

        byte[] claimPayload = new byte[33];
        claimPayload[0] = 4;
        BitConverter.GetBytes(-1).CopyTo(claimPayload, 1);
        BitConverter.GetBytes(10307465u).CopyTo(claimPayload, 5);
        BitConverter.GetBytes(0).CopyTo(claimPayload, 9);
        BitConverter.GetBytes(10307461u).CopyTo(claimPayload, 13);
        BitConverter.GetBytes(2).CopyTo(claimPayload, 17);
        BitConverter.GetBytes(10307463u).CopyTo(claimPayload, 21);
        BitConverter.GetBytes(5).CopyTo(claimPayload, 25);
        BitConverter.GetBytes(10307466u).CopyTo(claimPayload, 29);
        That(DazzlementTowerPackets.TryParseClaimRequest(claimPayload, out var parsedClaim) &&
            parsedClaim.Length == 4 && parsedClaim[0].StashSlotIndex == -1 && parsedClaim[1].StashSlotIndex == 0 &&
            parsedClaim[2].StashSlotIndex == 2 && parsedClaim[3].StashSlotIndex == 5,
            "1592 C2S 33B 请求解析符合 ARAD.exe 006F6980");
        That(!DazzlementTowerPackets.TryParseClaimRequest(new byte[5], out _), "1592 非33B畸形载荷拒绝");

        byte[] basicOnlyPayload = new byte[33];
        basicOnlyPayload[0] = 4;
        BitConverter.GetBytes(-1).CopyTo(basicOnlyPayload, 1);
        BitConverter.GetBytes(10307465u).CopyTo(basicOnlyPayload, 5);
        for (int slot = 1; slot <= 3; slot++)
            BitConverter.GetBytes(-1).CopyTo(basicOnlyPayload, 1 + slot * 8);
        That(DazzlementTowerPackets.TryParseClaimRequest(basicOnlyPayload, out var parsedBasicOnly) &&
            !progress.TryPlanClaim(next, catalog, parsedBasicOnly, out _, out _, out _, out ushort basicOnlyErr) &&
            basicOnlyErr == 19,
            "有已解锁可选槽未领时，仅选0号位基础奖励须拒绝(错误19)并保留后续领取资格");

        var legacyBasicClaimed = progress with { BasicRewardClaimed = true };
        That(legacyBasicClaimed.TryPlanClaim(next, catalog, parsedClaim, out var legacyRecovered, out var legacyGrants, out var legacySlots, out _) &&
            legacySlots.SequenceEqual([1, 2, 3]) && legacyGrants.Length == 3 &&
            legacyGrants.All(row => row.ItemId != catalog.BasicRewardItemId) &&
            legacyRecovered.Week == next.Week && legacyRecovered.ClearedFloors == 0 && !legacyRecovered.HasUnclaimedUnlockedReward,
            "旧档BasicRewardClaimed已置位但可选槽未领时，选中全部可选槽可幂等跳过0号位完成回收并恢复本周入场");

        That(progress.TryPlanClaim(next, catalog, parsedClaim, out var claimedProgress, out var grants, out var claimedSlots, out _) &&
            claimedSlots.SequenceEqual([0, 1, 2, 3]) &&
            grants.Length == 4 && grants[0] == (10307465, 35) &&
            claimedProgress.Week == next.Week && claimedProgress.ClearedFloors == 0 && !claimedProgress.HasUnclaimedUnlockedReward,
            "跨周全部解锁奖励领完后重置为新周 B1 初始进度");
        Bytes(DazzlementTowerPackets.ClaimReplySuccess(), [1], "1592领奖成功ACK为[1]");
        Bytes(DazzlementTowerPackets.ClaimReplyError(0x7B), [0, 0x7B, 0], "1592二级密码失败码0x7B按u16小端编码");
        Bytes(DazzlementTowerPackets.UpdateInventorySlot(0, -1, 0), [0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0],
            "1606空储物箱槽按0xFFFFFFFF哨兵编码");
        Bytes(DazzlementTowerPackets.Bindings(new(previous,
                [new(1, 1, previous.Day, "眩惑", 0)])),
            [1, 4, 0, 0, 0, 0xD1, 0xA3, 0xBB, 0xF3, 0],
            "1608按CP936名称字节长度和职业构包，不把角色ID当名称写入");

        string root = Path.Combine(Path.GetTempPath(), "S5A9-dazzlement-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "game.db");
        try
        {
            var repo = new CharacterRepository(path);
            new AuthenticationService(new AuthenticationRepository(path)).Create("dazzlement-a", "fixture-password");
            var owners = new AccountOwners();
            using var owner = owners.Acquire("dazzlement-a", () => { });
            var characters = Enumerable.Range(0, 6).Select(i => repo.Create(owner,
                new NewCharacter("Dazzle" + i, new(38, 5, 90, 355), null)
                { DungeonState = CharacterDungeonState.NewOrdinary })).ToArray();
            var character = characters[0];
            DungeonEntryCharge Charge(Character c, DazzlementTowerAdmission period) =>
                new(null, 0, new(c.Id, 0, c.DungeonState!.LastAttempt + 1, Guid.NewGuid(), 1), 450001)
                { DungeonId = 7601, Dazzlement = period, DazzlementCatalog = catalog };
            void Sql(string sql)
            {
                using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
                db.Open(); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
            }
            Sql("CREATE TRIGGER fail_dazzlement_entry BEFORE UPDATE ON character_dungeon_state BEGIN SELECT RAISE(ABORT,'dazzlement-entry-failure'); END");
            Reject<SqliteException>(() => repo.CommitDungeonEntry(owner, character, 500, Charge(character, previous)),
                "后续尝试号预留失败使眩惑准入事务回滚");
            That(repo.LoadDazzlementTower(owner).Bindings.IsEmpty && repo.LoadCharacter(owner, character.Slot).Revision == character.Revision,
                "入场失败不留绑定、不消耗当日资格且不推进角色revision");
            Sql("DROP TRIGGER fail_dazzlement_entry");
            character = repo.CommitDungeonEntry(owner, character, 500, Charge(character, previous)).Character;
            var saved = repo.LoadDazzlementTower(owner);
            That(saved.UsedToday(character.Id, previous) == 1 && saved.UsedToday(characters[1].Id, previous) == 0 &&
                saved.UsedToday(character.Id, previous with { Day = previous.Day + 1 }) == 0 && saved.UsedToday(character.Id, next) == 0,
                "1605日状态按角色及日周账本恢复，日切周切不造新计数");
            That(saved.Week == previous.Week && saved.Bindings is [{ Slot: 1, CharacterId: { } id }] && id == character.Id &&
                character.DungeonState!.LastAttempt == 1 && saved.Rejection(character.Id, previous) == "dazzlement-daily-entry-exhausted",
                "首次绑定、日资格与新尝试号同事务提交，退出或通关均不返还当日入场");
            Reject<InvalidOperationException>(() => repo.CommitDungeonEntry(owner, character, 501, Charge(character, previous)),
                "重复入场即使绕过Session仍由事务内准入拒绝");
            That(repo.LoadCharacter(owner, character.Slot).DungeonState!.LastAttempt == 1,
                "拒绝重入不预留第二个尝试号");
            for (int i = 1; i < 5; i++)
                characters[i] = repo.CommitDungeonEntry(owner, characters[i], 500, Charge(characters[i], previous)).Character;
            var full = repo.LoadDazzlementTower(owner);
            That(full.Bindings.Length == 5 && full.Rejection(characters[5].Id, previous) == "dazzlement-weekly-bindings-exhausted",
                "账号本周可绑定五个角色，第六个未绑定角色不能顶替名单");
            Reject<InvalidOperationException>(() => repo.CommitDungeonEntry(owner, characters[5], 500, Charge(characters[5], previous)),
                "第六个角色在实际写事务内仍拒绝");
            var later = previous with { Day = previous.Day + 1 };
            character = repo.CommitDungeonEntry(owner, character, 501, Charge(character, later)).Character;
            That(repo.LoadDazzlementTower(owner).Bindings.Length == 5 && character.DungeonState!.LastAttempt == 2,
                "跨日已绑定角色复用原名额，只消耗新一天资格");
            // 重建仓储验证真实持久化；不以旧会话内存冒充重登恢复。
            repo = new CharacterRepository(path);
            That(repo.LoadDazzlementTower(owner).Rejection(character.Id, later) == "dazzlement-daily-entry-exhausted",
                "仓储重建仍恢复绑定和当日已用状态");
            Reject<InvalidOperationException>(() => repo.CommitDungeonEntry(owner, character, 502, Charge(character, previous)),
                "旧日计划不能覆盖新日资格");
            repo.Delete(owner, repo.LoadDeletionTarget(owner, characters[4].Slot));
            That(repo.LoadDazzlementTower(owner).Rejection(characters[5].Id, later) == "dazzlement-weekly-bindings-exhausted",
                "删角遗留空槽本周继续占名额，不能删建角色绕过周绑定");
            characters[5] = repo.CommitDungeonEntry(owner, characters[5], 500, Charge(characters[5], next)).Character;
            That(repo.LoadDazzlementTower(owner).Bindings is [{ Slot: 1, CharacterId: { } newId }] && newId == characters[5].Id,
                "周四边界回收旧名单后允许第六个角色新周绑定");
            var stale = Charge(character, later);
            Reject<InvalidOperationException>(() => repo.CommitDungeonEntry(owner, character, 502, stale),
                "旧周准备结果不能复活旧绑定或清理新周名单");
            DatabaseSchemaTests.RewindRaidLifecycle(path);
            // 眩惑账本在本线为 v107（公会及其余新增迁移已接在 120-143），回退点相应改为 v106。
            DatabaseSchemaTests.RemoveEmptyAuctionGoldFixtureSchema(path);
            Sql("DROP TABLE IF EXISTS character_dazzlement_tower_clears; DROP TABLE IF EXISTS character_dazzlement_tower_progress; DROP TABLE account_dazzlement_tower_bindings; PRAGMA user_version=106");
            repo = new CharacterRepository(path);
            That(repo.LoadDazzlementTower(owner).Bindings.IsEmpty &&
                repo.LoadDazzlementTowerProgress(owner, character.Id).ClearedFloors == 0 &&
                repo.LoadCharacter(owner, character.Slot).Revision == character.Revision,
                "v106升级建立空眩惑账本与进度表，保留旧角色资产与尝试号，不伪造历史绑定");
        }
        finally { if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine($"PASS {Count - before} 眩惑日周边界、账号绑定、7层进度、1592协议、事务回滚和持久化断言");
    }
}
