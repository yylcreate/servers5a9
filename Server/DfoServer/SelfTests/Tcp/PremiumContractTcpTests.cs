using System.Buffers.Binary;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class PremiumContractTcpTests
{
    public static async Task RunAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        foreach (var (id, type) in new[] { (33, 22), (45, 27) })
            foreach (bool shortRequest in new[] { true, false })
                await VerifyExactLegacyAsync(options, root, resources, id, type, shortRequest);
        foreach (var (id, type) in new[] { (33, 22), (45, 27) })
            foreach (bool shortRequest in new[] { true, false })
                await VerifyExactLegacyAsync(options, root, resources, id, type, shortRequest, lateRetained: true);
        foreach (var (id, type) in new[] { (33, 22), (45, 27) })
            foreach (bool shortRequest in new[] { true, false })
                await VerifyExactLegacyAsync(options, root, resources, id, type, shortRequest, expiredExhausted: true);
        foreach (var (id, type) in new[] { (33, 22), (45, 27) })
            foreach (bool shortRequest in new[] { true, false })
                await VerifyExactLegacyAsync(options, root, resources, id, type, shortRequest, overflow: true);
        foreach (var (id, type) in new[] { (33, 22), (45, 27) })
            foreach (bool shortRequest in new[] { true, false })
                await VerifyExactLegacyAsync(options, root, resources, id, type, shortRequest, lateExhausted: true);

        const int itemId = 35;
        const int unsupportedItemId = 10000387;
        const short slot = 65;
        That(resources.ItemResources.Contracts.TryConsumableContract(itemId, out var definition) && definition.Type == 22,
            "成功回归使用匹配资源中具有完整霸王规则的父物品35");
        long duration = definition.DurationSeconds;
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "premium-contract"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        ushort sourceCharacter;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var candidate = CharacterCreation.Prepare("OldContract", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            // 明确建立遗留实体，不走获取时即时激活的 grant，才能复验本次消费入口。
            var created = repository.Create(owner, candidate with { Inventory = candidate.Inventory with
            { Items = candidate.Inventory.Items.Add(new(0, new(InventoryListType.Main, slot),
                InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(itemId), 3)))
                .Add(new(0, new(InventoryListType.Main, 66), InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(unsupportedItemId)))) } });
            sourceCharacter = created.Id;
            repository.Create(owner, candidate with { Name = "AccountPerk" });
        }
        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            string before = Assets();
            Use(peer, 0); Refused(peer, 0);
            string rejected = Assets();
            // 1347只在Ready回复；未选角以完整ACK44收尾，随后真实选角验证连接继续。
            peer.Select();
            That(rejected == before && CountSource() == 3 && Contracts().Count == 0,
                "未选角契约拒绝完整收尾且可继续选角，不消费、不激活账号权益");
            before = Assets();
            foreach (bool shortRequest in new[] { false, true })
            {
                peer.Send(44, Build(writer =>
                {
                    writer.Write((ushort)66);
                    if (!shortRequest) writer.Write((byte)0);
                    writer.Write(uint.MaxValue); writer.Write(unsupportedItemId);
                    if (!shortRequest) writer.Write(0);
                }));
                peer.Expect(1, 44, Build(writer => { writer.Write((byte)0); writer.Write((ushort)123); writer.Write((byte)0); writer.Write(uint.MaxValue); writer.Write(unsupportedItemId); }));
                peer.Barrier();
                That(Assets() == before, "已识别但晶效果未实现的10/15B使用完整拒绝，不扣源、不续期或写任何资产");
            }
            fixture.Sql("CREATE TRIGGER fail_contract_use_late AFTER UPDATE OF premium_contracts ON account_wallets " +
                "WHEN NEW.premium_contracts<>OLD.premium_contracts BEGIN SELECT RAISE(ABORT,'contract late failure'); END");
            Use(peer, 1); peer.Closed();
            That(Assets() == before, "库存写入后账号期限更新末段失败，实体、钱包、revision及审计整笔回滚，不先发成功");
            fixture.Sql("DROP TRIGGER fail_contract_use_late");
        }
        long firstExpiry;
        long renewedExpiry;
        long finalExpiry;
        using (var peer = Open(fixture))
        {
            peer.Select();
            long started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Use(peer, uint.MaxValue); Accepted(peer, uint.MaxValue);
            firstExpiry = Contracts().GetValueOrDefault(22);
            AssertPremium(peer.Expect(0, 1760).Body, firstExpiry);
            AssertContractNotice(peer.Expect(0, 66).Body, firstExpiry, 22);
            peer.Barrier();
            That(CountSource() == 2 && Contracts().Count == 1 && firstExpiry >= started + duration && firstExpiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + duration,
                "普通44只扣遗留源一件并激活真实霸王契约资源期限；完整u32令牌原样回显，无源14重复扣减或其他假效果");
            Use(peer, uint.MaxValue); Accepted(peer, uint.MaxValue);
            renewedExpiry = Contracts().GetValueOrDefault(22);
            AssertPremium(peer.Expect(0, 1760).Body, renewedExpiry);
            AssertContractNotice(peer.Expect(0, 66).Body, renewedExpiry, 22);
            peer.Barrier();
            That(CountSource() == 1 && renewedExpiry == firstExpiry + duration,
                "同正文有剩余源时是下一次合法消费，无伪造冷却或永久token去重，每次精确续期");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(premiumContracts: true);
            AssertPremium(peer.PremiumInfo, renewedExpiry);
            peer.Send(44, Build(writer => { writer.Write((ushort)slot); writer.Write(0u); writer.Write(itemId); }));
            Accepted(peer, 0);
            finalExpiry = Contracts().GetValueOrDefault(22);
            AssertPremium(peer.Expect(0, 1760).Body, finalExpiry);
            AssertContractNotice(peer.Expect(0, 66).Body, finalExpiry, 22);
            peer.Barrier();
            That(CountSource() == 0 && finalExpiry == renewedExpiry + duration,
                "契约10B入口与15B共享单件消费和账号事务，重连后最后一件清槽且精确续期");
            string before = Assets();
            Use(peer, 0); Refused(peer, 0); peer.Barrier();
            That(Assets() == before, "重连按真实耗尽源拒绝，不借重连或不同token激活，失败后连接继续");
            peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2);
            peer.Select(1, premiumContracts: true);
            AssertPremium(peer.PremiumInfo, finalExpiry);
            That(Contracts().Count == 1 && CountSource() == 0,
                "同账号换角色使用同一持久期限，不把契约复制为另一个角色实体或再次赠送");
        }
        await fixture.StopAsync();
        await fixture.StartAsync("restart");
        using (var peer = Open(fixture))
        {
            peer.Select(premiumContracts: true);
            AssertPremium(peer.PremiumInfo, finalExpiry);
            That(Contracts().GetValueOrDefault(22) == finalExpiry && CountSource() == 0 && fixture.Query("PRAGMA foreign_key_check").Length == 0,
                "重启恢复原已提交账号期限和耗尽源，不补发、续期或损坏外键");
        }
        await fixture.StopAsync();
        var expert = PremiumContractTests.VerifyExpertAccounts(fixture.Database, fixture.Options.DevelopmentAccount,
            resources.Towns, resources.Characters, resources.Learning, resources.ItemResources);
        await fixture.StartAsync("expert-resume");
        long expertExpiry;
        using (var peer = Open(fixture))
        {
            peer.Select(expert.Slot, premiumContracts: true, expertContract: true);
            That(BinaryPrimitives.ReadInt64LittleEndian(peer.ExpertContract.AsSpan(3)) == 0,
                "已到期账号来源登录清除达人状态，不按持有契约实体误放技能资格");
            peer.Send(29, [0, 1, 5, 0, 0, 3, 0]); peer.Expect(1, 29, [0, 0xD9, 0]); peer.Barrier();
            peer.Send(44, Build(writer => { writer.Write((ushort)65); writer.Write((byte)0); writer.Write(uint.MaxValue); writer.Write(43); writer.Write(0); }));
            peer.Expect(1, 44, Build(writer => { writer.Write((byte)1); writer.Write((ushort)65); writer.Write((byte)0); writer.Write(uint.MaxValue); writer.Write(43); }));
            expertExpiry = Contracts().GetValueOrDefault(27);
            var premiumInfo = peer.Expect(0, 1760).Body;
            That(premiumInfo.Length == 19 && premiumInfo[0] == 2 && premiumInfo[1] == 22 && premiumInfo[10] == 27,
                "达人真实使用ACK后列表包含本账号已提交的27和既有22，不重复发送源14");
            AssertContractNotice(peer.Expect(0, 66).Body, expertExpiry);
            string beforeAutomatic = fixture.Snapshot("SELECT context,skill_id,level FROM character_skill_bindings WHERE character_id=$p0 AND skill_id<>5 ORDER BY context,skill_id", peer.Id);
            peer.Send(29, [0, 1, 5, 0, 0, 3, 0]);
            That(SkillPacketsTests.DecodeSuccess(peer.Expect(1, 29).Body).Skills.Single() is { Id: 5, Level: 4 },
                "真实TCP同连接消费达人后立即允许超过Lv3普通资格的四级技能，按正常SP费用提交");
            if (beforeAutomatic != fixture.Snapshot("SELECT context,skill_id,level FROM character_skill_bindings WHERE character_id=$p0 AND skill_id<>5 ORDER BY context,skill_id", peer.Id))
                peer.Expect(0, 19);
            peer.Barrier();
            peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2);
            peer.Select(expert.PeerSlot, premiumContracts: true, expertContract: true);
            AssertContractNotice(peer.ExpertContract, expertExpiry);
            That(SkillPacketsTests.DecodeInitialized(peer.SkillInfo)[0].Skills.Single(skill => skill.Id == 5).Level == 1,
                "换角色复用同一账号达人期限，角色已学等级保持独立，不复制付费技能");
        }
        await fixture.StopAsync();
        fixture.Sql("UPDATE account_wallets SET premium_contracts=json_set(premium_contracts,'$.\"27\"',$p0),revision=revision+1",
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1);
        await fixture.StartAsync("expert-expired");
        using (var peer = Open(fixture))
        {
            peer.Select(expert.Slot, premiumContracts: true, expertContract: true);
            var tree = SkillPacketsTests.DecodeInitialized(peer.SkillInfo)[0];
            That(tree.Skills.Single(skill => skill.Id == 5).Level == 2 && tree.Sp == expert.NormalSp &&
                BinaryPrimitives.ReadInt64LittleEndian(peer.ExpertContract.AsSpan(3)) == 0,
                "付费达人到期重登两树同步回落并退回超额SP，NOTI66零秒清除资格且额外来源保留");
            peer.Barrier();
        }

        Dictionary<int, long> Contracts() => fixture.Query("SELECT premium_contracts FROM account_wallets") is [var row]
            ? JsonSerializer.Deserialize<Dictionary<int, long>>((string)row[0])! : [];
        int CountSource() => fixture.Query("SELECT item_core FROM character_inventory_items i JOIN character_inventory_slots s USING(item_uid) " +
            "WHERE s.character_id=$p0 AND s.list_type=0 AND s.slot_index=$p1", sourceCharacter, slot) is [var row]
            ? JsonSerializer.Deserialize<ItemCore>((string)row[0])!.Count : 0;
        string Assets() => fixture.Snapshot("SELECT id,revision,gold,revive_coins,win_points FROM characters ORDER BY id") +
            fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM character_inventory_slots ORDER BY item_uid") +
            fixture.Snapshot("SELECT * FROM account_wallets ORDER BY account") +
            fixture.Snapshot("SELECT * FROM account_currency_balances ORDER BY account,currency_kind") +
            fixture.Snapshot("SELECT * FROM inventory_audit_log ORDER BY audit_id") +
            fixture.Snapshot("SELECT * FROM currency_audit_log ORDER BY audit_id") +
            fixture.Snapshot("SELECT * FROM sqlite_sequence ORDER BY name");
        static void Use(TcpPeer peer, uint token) => peer.Send(44, Build(writer =>
        { writer.Write((ushort)slot); writer.Write((byte)0); writer.Write(token); writer.Write(itemId); writer.Write(0); }));
        static void Accepted(TcpPeer peer, uint token) => peer.Expect(1, 44, Build(writer =>
        { writer.Write((byte)1); writer.Write((ushort)slot); writer.Write((byte)0); writer.Write(token); writer.Write(itemId); }));
        static void Refused(TcpPeer peer, uint token) => peer.Expect(1, 44, Build(writer =>
        { writer.Write((byte)0); writer.Write((ushort)123); writer.Write((byte)0); writer.Write(token); writer.Write(itemId); }));
        static void AssertPremium(byte[] body, long expiry)
        {
            That(body.Length == 1 + body[0] * 9, "1760按已确认数量/类型/8B期限布局独立检查");
            var entries = new Dictionary<byte,long>();
            for (int index = 0; index < body[0]; index++)
                That(entries.TryAdd(body[1 + index * 9], BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(2 + index * 9))),
                    "统一1760目录没有重复服务类型");
            That(entries.Count == 1 && entries.ContainsKey(22),
                "已提交霸王资格保持完整，未持有56/58不进入登录目录");
            long duration = entries[22];
            long remaining = expiry - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            That(duration >= remaining && duration <= remaining + 5, "1760投影同一账号已提交到期时间的剩余期限");
        }
    }


    // 保留原四例及late-retained/expired-exhausted/overflow；只追加精确33/45×10/15B的late-exhausted socket。
    static async Task VerifyExactLegacyAsync(ServerOptions options, string root, TcpTestResources resources,
        int itemId, int type, bool shortRequest, bool lateRetained = false, bool expiredExhausted = false, bool overflow = false, bool lateExhausted = false)
    {
        const short sourceSlot = 65;
        const uint token = uint.MaxValue;
        const long duration = 604800;
        That(resources.ItemResources.Contracts.TryConsumableContract(itemId, out var definition) &&
            definition.Type == type && definition.DurationSeconds == duration &&
            resources.ItemResources.Items.Get(itemId).AllowsUse(1, 0), "C09精确33/45及七日资源声明");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.FromUnixTimeSeconds(now));
        await using var fixture = new TcpTestFixture(options,
            Path.Combine(root, $"premium-contract-c09-{itemId}-{(shortRequest ? 10 : 15)}{(lateRetained ? "-late-retained" : "")}{(expiredExhausted ? "-expired-exhausted" : "")}{(overflow ? "-overflow" : "")}{(lateExhausted ? "-late-exhausted" : "")}"), resources: resources, clock: clock);
        var repository = new CharacterRepository(fixture.Database);
        ushort sourceCharacter, sourceRosterSlot, siblingRosterSlot;
        long sourceUid;
        var originalCore = new ItemCore(itemId, DfoServer.GameWorld.Items.ItemKind.Consumable, expiredExhausted || lateExhausted ? 1 : 2)
            { SortLockFlag = 1, Marker16 = 77 };
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var creation = CharacterCreation.Prepare("ExactC09A", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            var created = repository.Create(owner, creation with { Inventory = creation.Inventory with
                { Items = creation.Inventory.Items.Add(new(0, new(InventoryListType.Main, sourceSlot), originalCore)) } });
            sourceCharacter = created.Id; sourceRosterSlot = created.Slot;
            sourceUid = created.Inventory.Find(new(InventoryListType.Main, sourceSlot))!.Uid;
            siblingRosterSlot = repository.Create(owner, creation with { Name = "ExactC09B" }).Slot;
        }
        fixture.Sql("INSERT INTO account_wallets(account) VALUES($p0) ON CONFLICT(account) DO NOTHING", fixture.Options.DevelopmentAccount);
        fixture.Sql("UPDATE account_wallets SET rental_points=9,mileage=11,seria_luck=3 WHERE account=$p0", fixture.Options.DevelopmentAccount);
        fixture.Sql("INSERT INTO account_currency_balances(account,currency_kind,balance) VALUES($p0,15,123) " +
            "ON CONFLICT(account,currency_kind) DO UPDATE SET balance=123", fixture.Options.DevelopmentAccount);
        long expectedExpiry = overflow ? long.MaxValue : lateRetained ? checked(now + 3600) : expiredExhausted ? checked(now - 1) : 0;
        if (lateRetained || expiredExhausted || overflow)
            fixture.Sql("UPDATE account_wallets SET premium_contracts=$p0 WHERE account=$p1",
                JsonSerializer.Serialize(new Dictionary<int, long> { [type] = expectedExpiry }), fixture.Options.DevelopmentAccount);
        string latePartition = lateExhausted ? "late-exhausted" : "late-retained";
        await fixture.StartAsync();
        if (lateRetained || lateExhausted)
        {
            using var failed = Open(fixture);
            failed.Select(sourceRosterSlot, inventoryNotices: [(1, 713)], premiumContracts: lateRetained, expertContract: lateRetained && type == 27);
            if (lateRetained)
            {
                AssertExactPremium(failed.PremiumInfo);
                if (type == 27) AssertContractNotice(failed.ExpertContract, expectedExpiry);
            }
            long characterRevision = Scalar("SELECT revision FROM characters WHERE id=$p0", sourceCharacter);
            long walletRevision = Scalar("SELECT revision FROM account_wallets WHERE account=$p0", fixture.Options.DevelopmentAccount);
            long auditCount = Scalar("SELECT count(*) FROM inventory_audit_log");
            long attemptedExpiry = lateExhausted ? checked(now + duration) : checked(expectedExpiry + duration);
            // retained保持原同UID一件/Main65；exhausted必须在同一末段见证源item与slot均已删除。
            string sourceWitness = lateExhausted
                ? $"NOT EXISTS(SELECT 1 FROM character_inventory_items WHERE item_uid={sourceUid}) AND NOT EXISTS(SELECT 1 FROM character_inventory_slots WHERE item_uid={sourceUid})"
                : $"(SELECT json_extract(item_core,'$.Value') FROM character_inventory_items WHERE item_uid={sourceUid})=1 AND (SELECT item_uid FROM character_inventory_slots WHERE character_id={sourceCharacter} AND list_type=0 AND slot_index=65)={sourceUid}";
            string beforeLate = AllAssets();
            fixture.Sql($$"""
                CREATE TRIGGER fail_c09_late_retained AFTER UPDATE OF premium_contracts ON account_wallets
                WHEN NEW.account='{{fixture.Options.DevelopmentAccount.Replace("'", "''")}}' AND NEW.revision={{walletRevision + 1}}
                BEGIN
                    SELECT CASE WHEN (SELECT revision FROM characters WHERE id={{sourceCharacter}})={{characterRevision + 1}}
                        AND ({{sourceWitness}})
                        AND (SELECT count(*) FROM inventory_audit_log)={{auditCount + 1}}
                        AND json_extract(NEW.premium_contracts,'$."{{type}}"')={{attemptedExpiry}}
                    THEN RAISE(ABORT,'C09 exact {{latePartition}} rollback')
                    ELSE RAISE(ABORT,'C09 {{latePartition}} witness mismatch') END;
                END;
                """);
            try
            {
                Send(failed); failed.Closed();
                That(AllAssets() == beforeLate && Contracts().GetValueOrDefault(type) == expectedExpiry &&
                    fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", sourceUid) is [[string core]] &&
                    core == JsonSerializer.Serialize(originalCore),
                    $"C09精确{latePartition}晚SQL失败无先发成功，完整表/序列/原UID及{originalCore.Value}件完整Core/旧期限回滚");
            }
            finally { fixture.Sql("DROP TRIGGER fail_c09_late_retained"); }
        }
        if (overflow)
        {
            using (var peer = Open(fixture))
            {
                peer.Select(sourceRosterSlot, inventoryNotices: [(1, 713)], premiumContracts: true, expertContract: type == 27);
                AssertExactPremium(peer.PremiumInfo);
                if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
                That(Contracts().GetValueOrDefault(type) == long.MaxValue &&
                    fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", sourceUid) is [[string overflowCore]] &&
                    overflowCore == JsonSerializer.Serialize(originalCore), "C09溢出前真实旧期限为long.MaxValue，保有原UID两件完整Core");
                string before = AllAssets();
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Send(peer); Reply(peer, false); peer.Barrier();
                    That(AllAssets() == before, "C09合法源续期溢出及同正文重复均完整123收尾，全部SQL表及序列保持零变");
                }
            }
            using (var peer = Open(fixture))
            {
                peer.Select(sourceRosterSlot, inventoryNotices: [(1, 713)], premiumContracts: true, expertContract: type == 27);
                AssertExactPremium(peer.PremiumInfo);
                if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
                string before = AllAssets();
                Send(peer); Reply(peer, false); peer.Barrier();
                That(AllAssets() == before, "C09溢出拒绝后真实重连同正文仍拒绝，不借重连消耗源或截断期限");
                peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2);
                peer.Select(siblingRosterSlot, premiumContracts: true, expertContract: type == 27);
                AssertExactPremium(peer.PremiumInfo);
                if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
                That(Contracts() is var contracts && contracts.Count == 1 && contracts.GetValueOrDefault(type) == long.MaxValue &&
                    fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", sourceUid) is [[string switchedCore]] &&
                    switchedCore == JsonSerializer.Serialize(originalCore), "C09溢出拒绝后同账号换角仍为原期限，原UID两件完整Core未消耗或复制");
            }
            await fixture.StopAsync();
            await fixture.StartAsync("c09-overflow-restart");
            using (var peer = Open(fixture))
            {
                peer.Select(sourceRosterSlot, inventoryNotices: [(1, 713)], premiumContracts: true, expertContract: type == 27);
                AssertExactPremium(peer.PremiumInfo);
                if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
                string before = AllAssets();
                Send(peer); Reply(peer, false); peer.Barrier();
                That(AllAssets() == before && Contracts().GetValueOrDefault(type) == long.MaxValue &&
                    fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", sourceUid) is [[string restartedCore]] &&
                    restartedCore == JsonSerializer.Serialize(originalCore) && fixture.Query("PRAGMA foreign_key_check").Length == 0,
                    "C09溢出拒绝后重启恢复原期限及原UID两件完整Core，再拒绝且全部表/序列零变");
            }
            return;
        }
        using (var peer = Open(fixture))
        {
            peer.Select(sourceRosterSlot, inventoryNotices: [(1, 713)],
                premiumContracts: lateRetained || expiredExhausted, expertContract: (lateRetained || expiredExhausted) && type == 27);
            if (lateRetained || lateExhausted)
            {
                if (lateRetained)
                {
                    AssertExactPremium(peer.PremiumInfo);
                    if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
                }
                That(fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", sourceUid) is [[string restored]] &&
                    restored == JsonSerializer.Serialize(originalCore), $"C09晚SQL后新连接恢复原UID及{originalCore.Value}件完整Core再重试同正文");
                if (lateExhausted) That(Contracts().Count == 0,
                    "C09最后一件晚SQL回滚后无账号契约期限，原实体仍可用同正文合法重试");
            }
            if (expiredExhausted)
            {
                That(Contracts() is var expired && expired.Count == 1 && expired.GetValueOrDefault(type) == now - 1 &&
                    peer.PremiumServices.Count == 0 &&
                    fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", sourceUid) is [[string expiredCore]] &&
                    expiredCore == JsonSerializer.Serialize(originalCore),
                    "C09旧账号期限已过仍保留原值和原UID一件完整Core，选角1760为空，不伪造任何契约");
                if (type == 27) That(peer.ExpertContract is [2, 0, 27, 0, 0, 0, 0, 0, 0, 0, 0],
                    "C09已过期达人66完整清零，不将持有源实体冒成有效资格");
            }
            for (int remaining = expiredExhausted || lateExhausted ? 0 : 1; remaining >= 0; remaining--)
            {
                // 在发送前用独立常量/上一笔持久期限冻结期待，不从Plan、Receipt或当前响应导出。
                expectedExpiry = expiredExhausted ? checked(now + duration) : checked(Math.Max(now, expectedExpiry) + duration);
                long characterRevision = Scalar("SELECT revision FROM characters WHERE id=$p0", sourceCharacter);
                long walletRevision = Scalar("SELECT revision FROM account_wallets WHERE account=$p0", fixture.Options.DevelopmentAccount);
                long auditCount = Scalar("SELECT count(*) FROM inventory_audit_log");
                string stable = StableAssets();
                Send(peer); Reply(peer, true);
                AssertExactPremium(peer.Expect(0, 1760).Body);
                var notice = peer.Expect(0, 66).Body;
                That(notice.Length == 11 && U16(notice, 0) == 2 && notice[2] == type &&
                    BinaryPrimitives.ReadInt64LittleEndian(notice.AsSpan(3)) == expectedExpiry - now,
                    "C09同连接66按注入时钟投影同一已提交真实契约期限");
                peer.Barrier(); // 默认屏障不吞未知包，额外源14会使本例失败。
                That(Scalar("SELECT revision FROM characters WHERE id=$p0", sourceCharacter) == characterRevision + 1 &&
                    Scalar("SELECT revision FROM account_wallets WHERE account=$p0", fixture.Options.DevelopmentAccount) == walletRevision + 1 &&
                    Contracts() is var contracts && contracts.Count == 1 && contracts.GetValueOrDefault(type) == expectedExpiry &&
                    Scalar("SELECT count(*) FROM inventory_audit_log") == auditCount + 1 && StableAssets() == stable,
                    "C09实际CMD44每笔只提交一次角色/账号revision、精确续期且保留其它资产");
                var source = fixture.Query("SELECT item_core FROM character_inventory_items WHERE item_uid=$p0", sourceUid);
                That(remaining == 0 ? source.Length == 0 &&
                    Scalar("SELECT count(*) FROM character_inventory_slots WHERE item_uid=$p0", sourceUid) == 0 :
                    source is [var row] && (string)row[0] == JsonSerializer.Serialize(originalCore with { Value = remaining }),
                    "C09同UID精确扣一件、保留全部Core，最后一件移除源及槽");
                var audit = fixture.Query("SELECT action_name,item_uid_before,count_before,count_after,count_delta " +
                    "FROM inventory_audit_log ORDER BY audit_id DESC LIMIT 1").Single();
                That((string)audit[0] == "use_premium_contract" && Convert.ToInt64(audit[1]) == sourceUid &&
                    Convert.ToInt64(audit[2]) == remaining + 1 && Convert.ToInt64(audit[3]) == remaining &&
                    Convert.ToInt64(audit[4]) == -1, "C09真实单件消费审计");
            }
            string exhausted = AllAssets();
            Send(peer); Reply(peer, false); peer.Barrier();
            That(AllAssets() == exhausted, "C09同正文耗尽后123完整收尾，全部SQL行和序列不变");
        }
        using (var peer = Open(fixture))
        {
            peer.Select(sourceRosterSlot, premiumContracts: true, expertContract: type == 27);
            AssertExactPremium(peer.PremiumInfo);
            if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
            string before = AllAssets();
            Send(peer); Reply(peer, false); peer.Barrier();
            That(AllAssets() == before, "C09真实重连不恢复已耗尽实体或重复续期");
            peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2);
            peer.Select(siblingRosterSlot, premiumContracts: true, expertContract: type == 27);
            AssertExactPremium(peer.PremiumInfo);
            if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
            That(Contracts().Count == 1 && Contracts().GetValueOrDefault(type) == expectedExpiry &&
                Scalar("SELECT count(*) FROM character_inventory_items WHERE item_uid=$p0", sourceUid) == 0,
                "C09同账号换角复用同一期限，不复制实体");
        }
        await fixture.StopAsync();
        if (lateRetained || lateExhausted)
            That(fixture.Events().Count(entry => entry.GetProperty("Kind").GetString() == "closed" &&
                entry.GetProperty("Detail").GetProperty("Reason").GetString() == "SqliteException" &&
                entry.GetProperty("Detail").GetProperty("Message").GetString() == $"SQLite Error 19: 'C09 exact {latePartition} rollback'.") == 1,
                "C09精确晚SQL关闭唯一来自事务内源保留或删除/审计/续期见证，不用任意断线冒充回滚");
        await fixture.StartAsync("c09-exact-restart");
        using (var peer = Open(fixture))
        {
            peer.Select(sourceRosterSlot, premiumContracts: true, expertContract: type == 27);
            AssertExactPremium(peer.PremiumInfo);
            if (type == 27) AssertContractNotice(peer.ExpertContract, expectedExpiry);
            That(Contracts().Count == 1 && Contracts().GetValueOrDefault(type) == expectedExpiry &&
                Scalar("SELECT count(*) FROM character_inventory_items WHERE item_uid=$p0", sourceUid) == 0 &&
                fixture.Query("PRAGMA foreign_key_check").Length == 0, "C09重启恢复已提交期限及耗尽状态");
        }

        long Scalar(string sql, params object[] values) => Convert.ToInt64(fixture.Query(sql, values).Single().Single());
        Dictionary<int, long> Contracts() => JsonSerializer.Deserialize<Dictionary<int, long>>(
            (string)fixture.Query("SELECT premium_contracts FROM account_wallets WHERE account=$p0", fixture.Options.DevelopmentAccount).Single()[0])!;
        void Send(TcpPeer peer) => peer.Send(44, Build(writer =>
        {
            writer.Write((ushort)sourceSlot);
            if (!shortRequest) writer.Write((byte)0);
            writer.Write(token); writer.Write(itemId);
            if (!shortRequest) writer.Write(0);
        }));
        void Reply(TcpPeer peer, bool accepted) => peer.Expect(1, 44, Build(writer =>
        { writer.Write((byte)(accepted ? 1 : 0)); writer.Write(accepted ? (ushort)sourceSlot : (ushort)123);
            writer.Write((byte)0); writer.Write(token); writer.Write(itemId); }));
        void AssertExactPremium(byte[] body)
        {
            That(body.Length == 1 + body[0] * 9, "C09完整1760数量与布局");
            var entries = new Dictionary<byte, long>();
            for (int i = 0; i < body[0]; i++)
                That(entries.TryAdd(body[1 + i * 9], BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(2 + i * 9))), "C09目录不重复");
            That(entries.GetValueOrDefault((byte)type) == expectedExpiry - now && entries.ContainsKey((byte)type) &&
                entries.Count == 1,
                "C09目录仅对应同一已提交精确类型，不附加未购买的56/58");
        }
        string StableAssets() => string.Concat(fixture.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT IN " +
            "('characters','character_inventory_items','character_inventory_slots','account_wallets','inventory_audit_log','sqlite_sequence') ORDER BY name")
            .Select(row => Table((string)row[0]))) +
            fixture.Snapshot("SELECT * FROM character_inventory_items WHERE item_uid<>$p0 ORDER BY item_uid", sourceUid) +
            fixture.Snapshot("SELECT * FROM character_inventory_slots WHERE item_uid<>$p0 ORDER BY item_uid", sourceUid) +
            fixture.Snapshot("SELECT account,rental_points,mileage,seria_luck FROM account_wallets ORDER BY account") +
            fixture.Snapshot("SELECT * FROM characters WHERE id<>$p0 ORDER BY id", sourceCharacter);
        string AllAssets() => string.Concat(fixture.Query("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")
            .Select(row => Table((string)row[0])));
        string Table(string name) => name + ":" + JsonSerializer.Serialize(fixture.Query("SELECT * FROM \"" + name.Replace("\"", "\"\"") + "\"")
            .Select(row => JsonSerializer.Serialize(row)).Order(StringComparer.Ordinal).ToArray());
    }

    public static async Task RunLoginBannersAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "premium-login"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        ushort first, second;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var seed = CharacterCreation.Prepare("BannerA", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            var created = repository.Create(owner, seed);
            first = created.Slot;
            second = repository.Create(owner, seed with { Name = "BannerB" }).Slot;
            var now = DateTimeOffset.UtcNow;
            repository.CommitInventory(owner, created, new(created.Inventory, created.Inventory with
            {
                AccountWallet = created.Inventory.AccountWallet.ActivateContract(22, 86400, now)
                    .ActivateContract(56, 86400, now)
            }, "premium_login_qualification_fixture"));
        }
        await fixture.StartAsync();
        string before = fixture.Snapshot("SELECT premium_contracts FROM account_wallets");
        using var peer = Open(fixture);
        AssertBlackDiamondActor(peer.Select(first)[2].Body, active: true);
        CheckRights();
        peer.Send(63); peer.Expect(0, 53); peer.Barrier();
        peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2);
        peer.Select(second); CheckRights();
        peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2);
        peer.Select(first); CheckRights();
        That(fixture.Snapshot("SELECT premium_contracts FROM account_wallets") == before,
            "反复登录和换角只恢复既有霸王/黑钻横幅，不新增魔王、不续期或改写账号资格");

        void CheckRights()
        {
            That(peer.PremiumServices.Keys.Order().SequenceEqual(new byte[] { 22, 56 }) &&
                peer.DevilService0.AsSpan(3).IndexOfAnyExcept((byte)0) == -1,
                "仅霸王和黑钻的真实账号，1760后实际收到22/56各一次66；不依赖84/97或错误58触发横幅");
            peer.Barrier();
        }
    }

    static void AssertContractNotice(byte[] body, long expiry, int type = 27)
    {
        That(body.Length == 11 && U16(body, 0) == 2 && body[2] == type, "有效契约沿NOTI66已确认type2/实际服务类型布局");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long remaining = BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(3));
        That(remaining >= Math.Max(0, expiry - now) && remaining <= Math.Max(0, expiry - now) + 5,
            "NOTI66使用同一已提交账号有效期限的剩余秒数");
    }
}
