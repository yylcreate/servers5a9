using static DfoServer.Testing.CashMileageTcpChecks;
using System.Diagnostics;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FormalDungeonTcpTests
{
    public static async Task RunReviveAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        // 服务端定时器按 1/10 缩短，墙钟读数保持真实；原先实际等待死亡期限约 17.5 秒。
        var timers = new ScaledTimers(ReviveTimeScale);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "dungeon-revive"), gm: true, resources: resources, clock: timers);
        Directory.CreateDirectory(fixture.Options.DataDirectory);
        File.WriteAllText(Path.Combine(fixture.Options.DataDirectory, "pc-room.json"), "{\"enabled\":false}");
        await fixture.StartAsync();
        That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "pc-room", out string pcRoomReply) &&
            pcRoomReply == "OK {\"premiumPcRoom\":false}", "显式关闭 pc-room.json 后全局网吧身份为关闭");
        using var peer = Open(fixture);
        peer.Create("DeathShopTcp");
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var repository = new CharacterRepository(fixture.Database);
            var character = repository.LoadCharacter(owner, 0);
            InventoryService.Commit(repository, owner, character,
                new CurrencyService(resources.ItemResources.GoldLimits).Grant(character, CurrencyKind.Cera, 100));
        }
        byte[] purchase = Convert.FromHexString("0000010000FF00A48601000000000000000000");
        byte[] key = [(byte)peer.Id, (byte)(peer.Id >> 8)];
        string Assets() => JsonSerializer.Serialize(fixture.Query("SELECT revision,revive_coins FROM characters WHERE id=$p0", peer.Id)) +
            fixture.Snapshot("SELECT * FROM account_currency_balances ORDER BY currency_kind");
        peer.Select(); EntryTown(peer); Enter(peer);
        string before = Assets();
        peer.Send(64, purchase); peer.Expect(1, 64, [0, 0, 0]); peer.Barrier();
        That(Assets() == before, "现场商城仍拒绝加载中购买，不扣点券");
        Load(peer);
        var watch = Stopwatch.StartNew();
        peer.Send(40, [0x74, 0, 4, 1, 0, 0]);
        peer.Expect(0, 32, [key[0], key[1], 0, 0]);
        That(fixture.Query("SELECT revive_coins FROM characters WHERE id=$p0", peer.Id) is [[0L]], "死亡窗口购买前角色确实零复活币");
        var mileage = MileageBefore(fixture, ExpectedCashMileage(resources.ItemResources.CashShop.Product(100004)!));
        peer.Send(64, purchase);
        byte[] ack = new byte[24]; ack[0] = 1; ack.AsSpan(2, 4).Fill(0xFF);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(6), 100004);
        peer.Expect(1, 64, ack);
        peer.Expect(0, 14, CoinBalance(1));
        peer.Expect(0, 53, [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        MileageAfter(peer, fixture, mileage);
        That(fixture.Query("SELECT revive_coins FROM characters WHERE id=$p0", peer.Id) is [[1L]] &&
            fixture.Query("SELECT COALESCE((SELECT balance FROM account_currency_balances WHERE currency_kind=15),0)") is [[0L]],
            "实收CMD64购买提交扣100点券发一币，ACK64→余额14→点券53完整匹配");
        peer.Send(41, key); peer.Expect(1, 41, [1, key[0], key[1], 0]);
        peer.Expect(0, 32, [key[0], key[1], 1, 0]); peer.Expect(0, 14, CoinBalance(0));
        peer.Barrier();
        await Task.Delay(Scaled(TimeSpan.FromSeconds(11)) - watch.Elapsed);
        peer.Barrier();
        That(fixture.Query("SELECT revive_coins FROM characters WHERE id=$p0", peer.Id) is [[0L]],
            "购买后正常消费一币复活，超过死亡期限仍在原副本且没有旧24回城通知");
        watch.Restart();
        peer.Send(40, [0x74, 0, 4, 1, 0, 0]); peer.Expect(0, 32, [key[0], key[1], 0, 0]);
        before = Assets();
        peer.Send(64, purchase); peer.Expect(1, 64, [0, 0, 0]);
        peer.Send(41, key); peer.Expect(1, 41, [0, 1, 0]); peer.Barrier();
        That(Assets() == before, "无点券购买和零币复活失败均不改资产、revision或死亡计时");
        // 等待回城事件本身（读超时 5 秒），不再固定休眠到期限之后。
        peer.Expect(0,3,[1,(byte)peer.Id,(byte)(peer.Id >> 8),0]); peer.Expect(0, 24); RefreshedQuests(peer); peer.Barrier();
        That(DfoServer.Network.Projection.DungeonDeathProjection.ReturnDelay == TimeSpan.FromSeconds(10) &&
            watch.Elapsed >= Scaled(TimeSpan.FromSeconds(9.5)) && watch.Elapsed < TimeSpan.FromSeconds(9.5) && Assets() == before,
            "死亡期限常量为10秒并按缩放计时恢复本人城镇state0，再发布24及任务刷新，无ACK40/42或虚构扣币");
        peer.Send(41, key); peer.Barrier();
        That(Assets() == before, "自动回城后旧复活请求静默且不能再扣币");
        That(fixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", peer.Id) is [[0L]], "未满20级死亡自动回城不触发虚弱惩罚");
        await VerifyDeathAndRetreatWeaknessAsync(source, root, resources);
        Console.WriteLine("PASS 零币死亡现场购买、实际复活取消计时、10秒（缩放计时）自动回城及20级主动/死亡退图虚弱TCP（非Windows实机）");
    }

    static Character CreateLevel20Character(TcpTestFixture fixture, TcpTestResources resources, string account, string name, int[] completedQuests)
    {
        var position = new Location(38, 2, 1085, 249);
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        using var owner = new AccountOwners().Acquire(account, () => { });
        var candidate = CharacterCreation.Prepare(name, resources.Characters.Get(0), position, position, resources.Learning.Get);
        var learning = SkillPointLedger.Synchronize(0, 0, 20,
            candidate.InitialLearning with { Experience = growth.GetLevelStartExperience(20) }, resources.Learning);
        return new CharacterRepository(fixture.Database).Create(owner, candidate with
            { Level = 20, AcceptedStoryLevel = 20, InitialLearning = learning, CompletedQuests = completedQuests });
    }

    static async Task VerifyDeathAndRetreatWeaknessAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using (var fixture = new TcpTestFixture(source, Path.Combine(root, "dungeon-revive-weakness"),
            gm: true, resources: resources, clock: new ScaledTimers(ReviveTimeScale)))
        {
            Directory.CreateDirectory(fixture.Options.DataDirectory);
            File.WriteAllText(Path.Combine(fixture.Options.DataDirectory, "pc-room.json"), "{\"enabled\":false}");
            await fixture.StartAsync();
            That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "pc-room", out string defaultMode) &&
                defaultMode == "OK {\"premiumPcRoom\":false}", "显式关闭 pc-room.json 后全局网吧身份为关闭");

            var activeRole = CreateLevel20Character(fixture, resources, fixture.Options.DevelopmentAccount, "WeakActive20", []);
            using (var peer = Open(fixture))
            {
                peer.Select(activeRole.Slot, prepared: true, resumeTown: true, room: false);
                Enter(peer); Load(peer);
                long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                peer.Send(42); peer.Expect(1, 42, [1]);
                peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 0]);
                peer.Expect(0, 24); RefreshedQuests(peer);
                peer.Expect(0, 4, [10]);
                peer.Barrier();
                long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                long saved = Convert.ToInt64(fixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", peer.Id).Single()[0]);
                That(saved >= before + 600 && saved <= after + 600, "20级普通角色默认环境下主动退图写入600秒虚弱并广播NOTI4[10]");
            }
            using (var peer = Open(fixture))
            {
                peer.Select(activeRole.Slot, prepared: true, resumeTown: true, room: false);
                That(peer.PlayerBody.Length >= 125 && peer.PlayerBody[36 + 84] == 10,
                    "主动退图虚弱持久化并在重新选角Player89B+84投递10%恢复状态");
            }

            var deathRole = CreateLevel20Character(fixture, resources, fixture.Options.DevelopmentAccount, "WeakDeath20", []);
            using (var peer = Open(fixture))
            {
                peer.Select(deathRole.Slot, prepared: true, resumeTown: true, room: false);
                Enter(peer); Load(peer);
                byte[] key = [(byte)peer.Id, (byte)(peer.Id >> 8)];
                peer.Send(40, [0x74, 0, 4, 1, 0, 0]);
                peer.Expect(0, 32, [key[0], key[1], 0, 0]);
                long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                peer.Expect(0, 3, [1, key[0], key[1], 0]);
                peer.Expect(0, 24); RefreshedQuests(peer);
                peer.Expect(0, 4, [10]);
                peer.Barrier();
                long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                long saved = Convert.ToInt64(fixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", peer.Id).Single()[0]);
                That(saved >= before + 600 && saved <= after + 600, "20级普通角色死亡不复活10秒超时自动回城写入600秒虚弱并广播NOTI4[10]");
            }
            using (var peer = Open(fixture))
            {
                peer.Select(deathRole.Slot, prepared: true, resumeTown: true, room: false);
                That(peer.PlayerBody.Length >= 125 && peer.PlayerBody[36 + 84] == 10,
                    "死亡超时自动回城虚弱持久化并在重新选角Player89B+84投递10%恢复状态");
            }

            var party0 = CreateLevel20Character(fixture, resources, "weakparty0", "WeakParty0", [3145]);
            var party1 = CreateLevel20Character(fixture, resources, "weakparty1", "WeakParty1", [3145]);
            using (var peer0 = Open(fixture, "weakparty0"))
            using (var peer1 = Open(fixture, "weakparty1"))
            {
                peer0.Select(party0.Slot, prepared: true, resumeTown: true, room: false);
                peer1.Select(party1.Slot, prepared: true, resumeTown: true, room: false);
                Drain(peer0); Drain(peer1);
                peer0.Send(2, Build(w => { w.Write((byte)5); w.Write(0x0100007fu); w.Write(0x0100007fu); w.Write((ushort)31100); w.Write(512u); })); Drain(peer0);
                peer1.Send(2, Build(w => { w.Write((byte)5); w.Write(0x0100007fu); w.Write(0x0100007fu); w.Write((ushort)31101); w.Write(512u); })); Drain(peer1);
                peer0.Send(10, Build(w => { w.Write(peer1.Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); })); Drain(peer0); Drain(peer1);
                peer1.Send(11, Build(w => { w.Write(peer0.Id); w.Write((byte)0); w.Write(0u); })); Drain(peer0); Drain(peer1);
                peer0.Send(15, new byte[4]);
                That(Drain(peer0).Any(p => p is { Kind: 0, Opcode: 27 }), "队长发送CMD15打开组队选图");
                Drain(peer1);
                byte[] partySelection = Selection();
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(partySelection, 3);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(partySelection.AsSpan(16), 0);
                peer0.Send(16, partySelection);
                That(Drain(peer0).Any(p => p is { Kind: 0, Opcode: 28 }) && Drain(peer1).Any(p => p is { Kind: 0, Opcode: 28 }),
                    "双人组队进入正式副本3并收到NOTI28");
                peer0.Send(37, new byte[8]); Drain(peer0); Drain(peer1);
                peer1.Send(37, new byte[8]);
                var loaded1 = Drain(peer1);
                var loaded0 = Drain(peer0);
                That(loaded0.Any(p => p is { Kind: 0, Opcode: 30 }) && loaded1.Any(p => p is { Kind: 0, Opcode: 30 }),
                    "双人组队完成加载确认并收到NOTI30");
                long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                peer0.Send(40, [0x74, 0, 4, 1, 0, 0]);
                peer1.Send(40, [0x74, 0, 4, 1, 0, 0]);
                That(Drain(peer0).Any(p => p is { Kind: 0, Opcode: 32 }) && Drain(peer1).Any(p => p is { Kind: 0, Opcode: 32 }),
                    "双人组队均上报死亡并收到NOTI32复活窗口");
                await Task.Delay(Scaled(TimeSpan.FromSeconds(11.5)));
                long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var peer in new[] { peer0, peer1 })
                {
                    var returned = Drain(peer);
                    That(returned.Any(p => p is { Kind: 0, Opcode: 24 }), "双人组队死亡超时全员返回城镇并收到NOTI24");
                    That(returned.Any(p => p is { Kind: 0, Opcode: 4 } && p.Body.SequenceEqual(new byte[] { 10 })),
                        "双人组队死亡超时全员收到NOTI4[10]虚弱通知");
                    long saved = Convert.ToInt64(fixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", peer.Id).Single()[0]);
                    That(saved >= before + 600 && saved <= after + 600, "双人组队死亡超时各自持久化600秒虚弱");
                }
            }
        }

        // 夹具默认写 pc-room.json {"enabled":false}；这里删除该文件，验证缺省即开启的默认网吧身份与免虚弱，GM关闭后落盘并跨重启保留。
        await using (var pcRoomFixture = new TcpTestFixture(source, Path.Combine(root, "dungeon-revive-pcroom-true"),
            gm: true, resources: resources, clock: new ScaledTimers(ReviveTimeScale)))
        {
            File.Delete(Path.Combine(pcRoomFixture.Options.DataDirectory, "pc-room.json"));
            await pcRoomFixture.StartAsync();
            That(DevelopmentGmClient.TryExecute(pcRoomFixture.Options.GmPort, "pc-room", out string enabledMode) &&
                enabledMode == "OK {\"premiumPcRoom\":true}", "缺省 pc-room.json 时启动即默认开启全局网吧身份");
            var role = CreateLevel20Character(pcRoomFixture, resources, pcRoomFixture.Options.DevelopmentAccount, "PcRoomLv20", []);
            byte[] key;
            using (var peer = Open(pcRoomFixture))
            {
                peer.Select(role.Slot, prepared: true, resumeTown: true, room: false, premiumPcRoom: true);
                Enter(peer); Load(peer, pcRoom: true);
                key = [(byte)peer.Id, (byte)(peer.Id >> 8)];
                peer.Send(40, [0x74, 0, 4, 1, 0, 0]);
                peer.Expect(0, 32, [key[0], key[1], 0, 0]);
                peer.Expect(0, 3, [1, key[0], key[1], 0]);
                peer.Expect(0, 487);
                peer.Expect(0, 24); RefreshedQuests(peer);
                peer.Barrier(p => That(p.Opcode != 4, "显式开启pc-room.json时20级死亡超时自动回城不触发虚弱"));
                That(pcRoomFixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", peer.Id) is [[0L]],
                    "显式开启pc-room.json时死亡自动回城不写入stamina_until");

                That(DevelopmentGmClient.TryExecute(pcRoomFixture.Options.GmPort, "pc-room off", out string offMode) &&
                    offMode == "OK {\"premiumPcRoom\":false}", "在线GM关闭全局网吧身份成功");
                peer.CheckPcRoomRefresh(enabled: false, blackDiamond: false);
            }
            await pcRoomFixture.StopAsync();
            await pcRoomFixture.StartAsync("restart");
            That(DevelopmentGmClient.TryExecute(pcRoomFixture.Options.GmPort, "pc-room", out string restartedMode) &&
                restartedMode == "OK {\"premiumPcRoom\":false}", "GM关闭已落盘 pc-room.json，重启沿上次关闭选择不回到默认开启");
            using (var peer = Open(pcRoomFixture))
            {
                peer.Select(role.Slot, prepared: true, resumeTown: true, room: false, premiumPcRoom: false);
                Enter(peer); Load(peer, pcRoom: false);
                long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                peer.Send(40, [0x74, 0, 4, 1, 0, 0]);
                peer.Expect(0, 32, [key[0], key[1], 0, 0]);
                peer.Expect(0, 3, [1, key[0], key[1], 0]);
                peer.Expect(0, 24); RefreshedQuests(peer);
                peer.Expect(0, 4, [10]);
                peer.Barrier();
                long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                long saved = Convert.ToInt64(pcRoomFixture.Query("SELECT stamina_until FROM characters WHERE id=$p0", peer.Id).Single()[0]);
                That(saved >= before + 600 && saved <= after + 600, "GM关闭网吧身份后20级死亡超时恢复600秒虚弱惩罚");
            }
        }
    }

    static WirePacket[] Drain(TcpPeer peer) => PartyDungeonTcpTests.Drain(peer);

    const int ReviveTimeScale = 10;
    static TimeSpan Scaled(TimeSpan value) => value / ReviveTimeScale;

    // 只缩短服务端定时器（Task.Delay/CreateTimer），GetUtcNow 仍为真实时间，不影响期限与日期判断。
    sealed class ScaledTimers(int factor) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Scale(dueTime), Scale(period));

        TimeSpan Scale(TimeSpan value) => value == Timeout.InfiniteTimeSpan || value <= TimeSpan.Zero ? value : value / factor;
    }

    static byte[] CoinBalance(int remaining)
    {
        byte[] balance = new byte[126];
        balance[1] = 1; balance[3] = 1; balance[5] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(balance.AsSpan(9), remaining);
        return balance;
    }
}
