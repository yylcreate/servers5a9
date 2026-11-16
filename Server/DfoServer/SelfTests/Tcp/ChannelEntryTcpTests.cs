using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;
using System.Net;
using System.Net.Sockets;
using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Channels;
using DfoServer.GameWorld.BattlePass;
using DfoServer.Network;
using DfoServer.Game.Events;
using DfoServer.Network.Management;
using DfoServer.Persistence;

namespace DfoServer.Testing;

internal static class ChannelEntryTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        VerifyListenerRollback();
        await VerifyConnectionAddressesAsync(source, root, resources);
        await VerifyBattlePassEventBoundariesAsync(source, root, resources);
        await VerifyBattlePassEventLifecycleAsync(source, root, resources);
        await VerifyBattlePassWithoutPromotionAsync(source, root, resources);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "channel-entry"), resources: resources);
        Directory.CreateDirectory(fixture.Options.DataDirectory);
        string allDay = string.Join(",", Enumerable.Range(1, 7).Select(day => $"{{\"weekday\":{day},\"start\":\"00:00\",\"end\":\"24:00\"}}"));
        File.WriteAllText(Path.Combine(fixture.Options.DataDirectory, "gm-raid-windows.json"),
            "{" + string.Join(",", new[] { "luke", "hyperspace", "prey", "anton" }.Select(raid => $"\"{raid}\":[{allDay}]")) + "}");
        await fixture.StartAsync();
        ChannelTcpTests.Run(fixture);
        var serverEvents = new ServerEventService(new ServerEventRepository(fixture.Database));
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        byte pvp = ChannelTcpTests.PvpChannelNumber(fixture);
        foreach (var (number, port) in endpoints)
        {
            using var probe = new TcpPeer(port, channelNumber: number);
            var hello = probe.Expect(0, 1).Body;
            for (int i = 0; i < hello.Length; i++)
                hello[i] = (byte)((((hello[i] << 6) | (hello[i] >> 2)) ^ 0xb5) & 0xff);
            That(U32(hello, 0) == hello.Length - 4 && hello.AsSpan(343, 4).SequenceEqual(new byte[] { 0x38, 2, 0x40, number }),
                "所有分类入口首包均安装实际连接的频道身份，不固定回写10");
        }

        using var alpha = Open(fixture, "entrya", gamePort: endpoints[11], channelNumber: 11);
        using var isolated = Open(fixture, "entryb", gamePort: endpoints[12], channelNumber: 12);
        alpha.Send(195); alpha.Expect(1, 195, [0, 0x15, 0]);
        int nativePort = NativePort(fixture);
        var channelCatalog = DfoServer.Infrastructure.ServerRuntime.LoadChannels(Path.Combine(AppContext.BaseDirectory, "Resources", "channel.txt"));
        That(alpha.LoginEndpoint[3] == channelCatalog.Entry(11).Type &&
            isolated.LoginEndpoint[3] == channelCatalog.Entry(12).Type,
            "LOGIN第3偏移安装实际入口频道类型，使客户端冒险团准入与频道目录一致");
        That(U32(alpha.LoginEndpoint, 13 + checked((int)U32(alpha.LoginEndpoint, 9))) == nativePort &&
            U32(isolated.LoginEndpoint, 13 + checked((int)U32(isolated.LoginEndpoint, 9))) == nativePort &&
            !endpoints.Values.Contains(nativePort) && U32(alpha.LoginEndpoint, 5) != 0 && U32(isolated.LoginEndpoint, 5) != 0,
            "LOGIN返回独立Native端口及关联值，NOTI1和后续Actor仍使用所选频道身份");
        alpha.Create("EntryA"); isolated.Create("EntryB");
        alpha.ExpectedOpenEvents = isolated.ExpectedOpenEvents = [282, 2449, 414, 181, ServerEventService.NolanVisibilityId, ServerEventService.MileageShopId];
        var alphaEntry = alpha.Select();
        var isolatedEntry = isolated.Select();
        alpha.Send(195);
        alpha.Expect(1, 195, Build(w =>
        {
            w.Write((byte)1); w.Write(0u); w.Write((byte)5);
            foreach (uint number in new uint[] { 11, pvp, 47, 51, 55 })
            { w.Write(number); w.Write(0u); w.Write(1u); }
        }));
        foreach (var frames in new[] { alphaEntry, isolatedEntry })
        {
            var ownActor = frames.Single(frame => frame is { Kind: 0, Opcode: 2 } && frame.Body[0] == 0).Body;
            That(ownActor[^15] == 2 && ownActor[^15] == ownActor[3] && ownActor[^9] == 0xFF,
                "实际TCP本人Actor携带非空本区身份供TAG候选使用，不把频道11/12或FF当大区");
        }
        alpha.Barrier(); isolated.Barrier();
        alpha.Send(1426); alpha.SendBarrier(); alpha.Batch((0, 23), (0, 24), (1, 1347));
        isolated.Send(1426); isolated.SendBarrier(); isolated.Batch((0, 23), (0, 24), (1, 1347));
        alpha.Barrier();
        alpha.Send(35, Move(633, 196)); alpha.Barrier(); isolated.Barrier();
        That(fixture.Query("SELECT id,name FROM characters ORDER BY id") is [[_, "EntryA"], [_, "EntryB"]],
            "不同频道城镇不互发入场和移动，但仍共用角色库及账号归属");
        alpha.Send(10, Build(w => { w.Write(isolated.Id); w.Write((byte)15); w.Write(new byte[10]); }));
        alpha.Barrier();
        alpha.Send(8, Build(w => { w.Write(isolated.Id); w.Write((byte)3); }));
        var remoteActor = alpha.ExpectOtherPlayerActor(isolated.Id, 12).Body;
        var remoteInfo = alpha.Expect(0, 2).Body;
        That(remoteActor[0] == 0 && remoteActor[4] == 12 && remoteActor[^15] == 2 && U16(remoteActor, 121) == isolated.Id &&
            remoteInfo[0] == 3 && remoteInfo[4] == 12 && U16(remoteInfo, 14) == isolated.Id,
            "跨频道资料使用目标频道缓存，右键peer请求不假装同频道目标");
        alpha.Barrier();
        isolated.Barrier();
        isolated.Send(3, [1]); isolated.Expect(1, 3, [1]); isolated.Closed();
        var nolanOn = serverEvents.Override(ServerEventService.NolanVisibilityId, true);
        using var beta = Open(fixture, "entryb", gamePort: endpoints[11], channelNumber: 11);
        beta.ExpectedOpenEvents = [282, 2449, 414, 181, ServerEventService.NolanVisibilityId, ServerEventService.MileageShopId];
        beta.Select(resumeTown: true, room: false);
        beta.SendBarrier(); var toBeta = beta.Batch((0, 2), (0, 3), (0, 23), (0, 22), (1, 1347));
        alpha.SendBarrier(); var toAlpha = alpha.Batch((0, 2), (0, 3), (0, 23), (0, 22), (1, 1347));
        That(U16(toAlpha[0].Body, 121) == beta.Id && U16(toBeta[0].Body, 121) == alpha.Id &&
            toAlpha[0].Body[4] == 11 && toBeta[0].Body[4] == 11 && toAlpha[0].Body[^15] == 2 && toBeta[0].Body[^15] == 2,
            "换入相同频道后双方收到完整同屏入场，Actor归当前频道上下文");
        alpha.Send(35, Move(634, 196)); alpha.Barrier();
        beta.SendBarrier(); beta.Batch((0, 22), (1, 1347));
        That(fixture.Query("SELECT id,name FROM characters ORDER BY id") is [[_, "EntryA"], [_, "EntryB"]],
            "各入口共用角色库，移动与账号归属不分片");

        ushort id = alpha.Id;
        alpha.Send(36, Area(38, 2, 1085, 249, 38, 0)); alpha.SendBarrier();
        alpha.Batch((0, 23), (0, 24), (1, 1347));
        beta.SendBarrier();
        beta.Expect(0, 23, Build(w => { w.Write(alpha.Id); w.Write(new byte[] { 38, 2, 61, 4, 249, 0, 5, 3 }); }));
        beta.Expect(1, 1347, [1]);
        byte[] keys = new byte[512];
        keys[0] = 7;
        byte[] keyRequest = Build(writer =>
        {
            writer.Write(keys.Length);
            writer.Write(keys);
        });
        byte[] keyRestore = Build(writer =>
        {
            writer.Write(keys.Length);
            writer.Write(keys);
        });
        byte[] hotkeys = "I01\t77\nC00\t134\n"u8.ToArray();
        byte[] hotkeyRequest = Build(writer => { writer.Write(hotkeys.Length); writer.Write(hotkeys); });
        (ushort Opcode, byte[] Body)[] settings = [(390, keyRestore), (454, [0, .. hotkeyRequest])];
        alpha.Send(198, hotkeyRequest);
        alpha.Send(447, keyRequest);
        alpha.Barrier();
        string location = fixture.Snapshot("SELECT town,area,x,y,direction,revision,return_town,return_area FROM characters WHERE id=$p0", id);
        alpha.Send(3, [1]);
        alpha.Expect(1, 3, [1]); alpha.Closed();
        using var switched = Open(fixture, "entrya", gamePort: endpoints[21], channelNumber: 21);
        switched.ExpectedOpenEvents = [282, 2449, 414, 181, ServerEventService.NolanVisibilityId, ServerEventService.MileageShopId];
        var reentry = switched.Select(resumeTown: true, room: false, settings: settings);
        That(switched.ClientSettings is [{ Kind: 0, Opcode: 390 }, { Kind: 0, Opcode: 454 }], "换频道的设置回放在最终24绑定后逐包核对，保留角色选项与角色键位");
        That(switched.Id == id && fixture.Query("SELECT count(*) FROM characters WHERE account='entrya'") is [[1L]] &&
            fixture.Snapshot("SELECT town,area,x,y,direction,revision,return_town,return_area FROM characters WHERE id=$p0", id) == location,
            "非gate原生换频道保留完整位置与revision，不建第二份角色或重新发放资产");
        Bytes(reentry.Single(p => p is { Kind: 0, Opcode: 23 }).Body,
            Build(writer =>
            {
                writer.Write(id);
                writer.Write(new byte[] { 38, 2 });
                writer.Write((ushort)1085);
                writer.Write((ushort)249);
                writer.Write(new byte[] { 5, 3 });
            }),
            "区域通知保留非gate地图、坐标及原转职显示标志，不能强制回旅馆");
        That(reentry[^2] is { Kind: 0, Opcode: 124 } && reentry[^1] is { Kind: 0, Opcode: 24 } &&
            U16(reentry[^1].Body, 4) == id && reentry[^1].Body[0] == 38 && reentry[^1].Body[1] == 2,
            "入城完成的原生场景恢复后才绑定最终AREA_USERS本人记录");
        switched.Send(36, Area(38, 2, 1085, 249, 38, 2)); switched.Barrier();
        That(fixture.Snapshot("SELECT town,area,x,y,direction,revision,return_town,return_area FROM characters WHERE id=$p0", id) == location,
            "客户端重连位置请求回放属于same-area零变化，不按旅馆出口误拒绝或重复写入");
        switched.Send(35, Move(949, 267)); switched.Barrier();
        That(fixture.Snapshot("SELECT town,area,x,y FROM characters WHERE id=$p0", id) == "[[38,2,949,267]]",
            "非gate换频道后可以继续在原图移动");
        switched.Send(36, Area(38, 0, 629, 196, 38, 2)); switched.SendBarrier();
        switched.Batch((0, 23), (0, 24), (1, 1347));
        beta.Barrier();
        That(switched.Id == id, "换频道回到相同城镇仍保留角色，但不向旧频道重新发送同屏入场");

        using var takeover = Open(fixture, "entrya");
        switched.Closed(); beta.Barrier();
        takeover.ExpectedOpenEvents = [282, 2449, 414, 181, ServerEventService.NolanVisibilityId, ServerEventService.MileageShopId];
        takeover.Select(settings: settings); takeover.Barrier();
        That(serverEvents.Read(ServerEventService.NolanVisibilityId) == nolanOn,
            "换频道、重连和接管合并完整团本事件与同一2532提交，不改写活动revision");
        That(takeover.Id == id, "跨入口接管沿用唯一账号generation，旧连接清理不删除新owner");
        That(fixture.Snapshot("SELECT town,area,x,y FROM characters WHERE id=$p0", id) == "[[38,1,450,234]]",
            "主入口格兰之森普通名册选角与换频道分开，冷登录仍回共享房间");
        takeover.Send(35, Move(451, 235)); takeover.Barrier();
        string gateLocation = fixture.Snapshot("SELECT town,area,x,y,revision FROM characters WHERE id=$p0", id);
        takeover.Send(3, [1]); takeover.Expect(1, 3, [1]); takeover.Closed();
        var nolanOff = serverEvents.Override(ServerEventService.NolanVisibilityId, false);
        using var gateReentry = Open(fixture, "entrya", gamePort: endpoints[11], channelNumber: 11);
        gateReentry.ExpectedOpenEvents = [282, 2449, 414, 181, ServerEventService.MileageShopId];
        var gatePackets = gateReentry.Select(resumeTown: true, settings: settings);
        gateReentry.Barrier();
        That(serverEvents.Read(ServerEventService.NolanVisibilityId) == nolanOff,
            "gate换频道按最新提交移除2532，保留原四项团本事件和已提交revision");
        That(gatePackets[^2] is { Kind: 0, Opcode: 124 } && gatePackets[^1] is { Kind: 0, Opcode: 24 } &&
            fixture.Snapshot("SELECT town,area,x,y,revision FROM characters WHERE id=$p0", id) == gateLocation,
            "gate换频道沿用合法1379与124/24边界，不回归为强制坐标重置");
    }

    static async Task VerifyConnectionAddressesAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "channel-address"), resources: resources, connectionAddress: true);
        await fixture.StartAsync();
        foreach (string address in new[] { "127.0.0.2", "127.0.0.1" })
            ChannelTcpTests.Run(fixture, address);
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        using var alpha = Open(fixture, "addressa", gamePort: endpoints[11], channelNumber: 11, serverAddress: "127.0.0.2");
        using var beta = Open(fixture, "addressb", gamePort: endpoints[12], channelNumber: 12);
        foreach (var (peer, address) in new[] { (alpha, "127.0.0.2"), (beta, "127.0.0.1") })
        {
            int length = checked((int)U32(peer.LoginEndpoint, 9));
            That(System.Text.Encoding.ASCII.GetString(peer.LoginEndpoint, 13, length) == address &&
                U32(peer.LoginEndpoint, 13 + length) == NativePort(fixture),
                "并发原生登录返回各自连接抵达的服务端IP和同实例Native端口，不污染其他连接");
        }
        That(fixture.Options.AdvertisedAddress == "connection", "目录与登录端点不改写共享地址策略");
    }

    static async Task VerifyBattlePassEventBoundariesAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var start = new DateTimeOffset(2026, 10, 29, 6, 0, 0, TimeSpan.FromHours(8));
        var catalog = BattlePassCatalog.Load(resources.Archive);
        var policy = new BattlePassMissionPolicy("event2520-boundary", start, catalog);
        var cases = new (string Name, bool Configured, DateTimeOffset Now, bool Active)[]
        {
            ("unconfigured", false, start, false),
            ("before-start", true, start.AddTicks(-1), false),
            ("at-start", true, start, true),
            ("before-end", true, policy.End.AddTicks(-1), true),
            ("at-end", true, policy.End, false),
            ("after-end", true, policy.End.AddSeconds(1), false)
        };
        foreach (var item in cases)
        {
            var options = source with
            {
                BattlePassSeasonKey = item.Configured ? policy.SeasonKey : null,
                BattlePassSeasonStart = item.Configured ? policy.Start : null
            };
            var clock = new Inventory.DailyBoosterTestClock(item.Now.ToUniversalTime());
            await using var fixture = new TcpTestFixture(options, Path.Combine(root, "event2520-" + item.Name),
                gm: true, resources: resources, clock: clock, sharedResourcePath: true);
            Directory.CreateDirectory(fixture.Options.DataDirectory);
            string allDay = string.Join(",", Enumerable.Range(1, 7).Select(day => $"{{\"weekday\":{day},\"start\":\"00:00\",\"end\":\"24:00\"}}"));
            File.WriteAllText(Path.Combine(fixture.Options.DataDirectory, "gm-raid-windows.json"),
                "{" + string.Join(",", new[] { "luke", "hyperspace", "prey", "anton" }.Select(raid => $"\"{raid}\":[{allDay}]")) + "}");
            await fixture.StartAsync();
            using var peer = Open(fixture);
            peer.Create("Event2520");
            peer.ExpectedOpenEvents = item.Active ? [282, 2449, 414, 181, 2532, 266, 2520] : [282, 2449, 414, 181, 2532, 266];
            peer.ExpectedBattlePassEnd = item.Active ? checked((uint)policy.End.ToUnixTimeSeconds()) : null;
            SelectAndCheck();
            peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2);
            SelectAndCheck();
            var initialLimits = peer.MileageLimits.ToArray();
            That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "event off 266", out string off) && off.StartsWith("OK "),
                "真实积分活动关闭触发后续108");
            CheckReplacement(peer.Expect(0, 108), item.Active ? [282, 2449, 414, 181, 2532, 2520] : [282, 2449, 414, 181, 2532]);
            peer.Barrier();
            That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort, "event on 266", out string on) && on.StartsWith("OK "),
                "真实积分活动开启触发后续108");
            CheckReplacement(peer.Expect(0, 108), item.Active ? [282, 2449, 414, 181, 2532, 266, 2520] : [282, 2449, 414, 181, 2532, 266]);
            Bytes(peer.Expect(0, 706).Body, initialLimits, "事件表替换后积分限购完整恢复");
            peer.Barrier();
            await fixture.StopAsync();

            void SelectAndCheck()
            {
                peer.Select();
                CashShopTcpTests.AssertPromotionNativeEvents(peer.EventInfoPayload, 0L, null, peer.ExpectedOpenEvents, battlePassEnd: peer.ExpectedBattlePassEnd);
                if (item.Active)
                {
                    peer.Expect(0, 1800);
                    peer.Expect(0, 1801);
                    peer.Expect(0, 1802);
                }
                // 未开始、已结束及未配置时不发布战令页；严格屏障拒绝任何额外1800/1801/1802。
                peer.Barrier();
            }
        }

        void CheckReplacement(WirePacket packet, ushort[] extraEvents) =>
            CashShopTcpTests.AssertPromotionNativeRefresh(packet, 0, false, extraEvents,
                extraEvents.Contains((ushort)2520) ? checked((uint)policy.End.ToUnixTimeSeconds()) : null);
    }

    static async Task VerifyBattlePassWithoutPromotionAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var start = new DateTimeOffset(2026, 10, 29, 6, 0, 0, TimeSpan.FromHours(8));
        var policy = new BattlePassMissionPolicy("event2520-no-promotion", start, BattlePassCatalog.Load(resources.Archive));
        var options = source with { BattlePassSeasonKey = policy.SeasonKey, BattlePassSeasonStart = start };
        var clock = new Inventory.DailyBoosterTestClock(start);
        var items = resources.ItemResources;
        var promotions = DfoServer.GameWorld.Items.CashShopPromotionCatalog.Parse("[]", items.CashShop, items.Items.Get);
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "event2520-no-promotion"),
            resources: resources, clock: clock, promotions: () => promotions, sharedResourcePath: true);
        await fixture.StartAsync();
        using var peer = Open(fixture);
        peer.Create("NoPromo2520");
        peer.ExpectedOpenEvents = [282, 2449, 414, 181, 2532, 266, 2520];
        peer.ExpectedBattlePassEnd = checked((uint)policy.End.ToUnixTimeSeconds());
        for (int attempt = 0; attempt < 2; attempt++)
        {
            peer.Select();
            That(U16(ActivityCalendarWireChecks.LegacyDirectory(peer.EventInfoPayload), 0) == 4 + peer.ExpectedOpenEvents.Length,
                "无10999时完整活动目录仍包含2520");
            peer.Expect(0, 1800);
            peer.Expect(0, 1801);
            peer.Expect(0, 1802);
            peer.Barrier();
            if (attempt == 0) { peer.Send(7); peer.Expect(1, 7, [1]); peer.Expect(0, 2); }
        }
        await fixture.StopAsync();
    }

    static async Task VerifyBattlePassEventLifecycleAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var start = new DateTimeOffset(2026, 10, 29, 6, 0, 0, TimeSpan.FromHours(8));
        var end = start.AddDays(100);
        var catalog = BattlePassCatalog.Load(resources.Archive);
        That(catalog.DailyMissionIds.Length == 400 && catalog.WeeklyMissionIds.Length == 60 && catalog.SeasonMissionIds.Length == 18,
            "真实任务目录保持独立的100天赛季边界");
        var policy = new BattlePassMissionPolicy("event2520-lifecycle", start, catalog);
        var options = source with { BattlePassSeasonKey = "event2520-lifecycle", BattlePassSeasonStart = start };
        var clock = new Inventory.DailyBoosterTestClock(start.AddSeconds(-1));
        await using var fixture = new TcpTestFixture(options, Path.Combine(root, "event2520-lifecycle"),
            resources: resources, clock: clock, sharedResourcePath: true);
        var repository = new CharacterRepository(fixture.Database);
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
            repository.Create(owner, new NewCharacter("EventLife", resources.Towns.Room, resources.Towns.InitialReturn)
            { Job = 0, GrowType = 33, Level = 95, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills });
        await fixture.StartAsync();
        repository.ConfigureBattlePassMissions(policy);
        using var observerOwner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { });
        byte[] ReadMissions() => repository.ReadBattlePassMissions(observerOwner, clock.GetUtcNow())!.ToPayload();
        using var peer = Open(fixture);
        peer.ExpectedOpenEvents = [282, 2449, 414, 181, 2532, 266];
        peer.Select();
        CashShopTcpTests.AssertPromotionNativeEvents(peer.EventInfoPayload, 0L, null, peer.ExpectedOpenEvents);
        // 尚未开始的赛季不发布战令页，屏障不跳过任何战令通知。
        peer.Barrier();
        ushort id = peer.Id;

        await clock.WaitForOneShotTimerAsync(start);
        clock.Advance(TimeSpan.FromSeconds(1));
        ReadBoundary(active: true, expectedRefreshes: 1, expectedMissions: ReadMissions(), expectedPages: true);
        That(peer.Id == id, "同一连接自然跨越赛季起点");
        await clock.WaitForOneShotTimerAsync(start.AddDays(1));
        clock.Advance(end.AddSeconds(-1) - start);
        await clock.WaitForOneShotTimerAsync(end);
        ReadBoundary(active: true, expectedRefreshes: 0, expectedMissions: ReadMissions());
        That(clock.GetUtcNow() == end.AddSeconds(-1), "赛季结束前一秒不刷新108");
        clock.Advance(TimeSpan.FromSeconds(1));
        ReadBoundary(active: false, expectedRefreshes: 1);
        That(peer.Id == id, "同一连接自然跨越赛季终点");
        await fixture.StopAsync();

        void ReadBoundary(bool active, int expectedRefreshes, byte[]? expectedMissions = null, bool expectedPages = false)
        {
            byte[][] daily = peer.InitialDailyBoosterPackets;
            That(daily.Length > 0, "在线日切已有完整礼盒名册");
            int refreshes = 0, limits = 0, dailyChunks = 0, missionCount = 0;
            int passCount = 0, claimCount = 0;
            bool acknowledged = false;
            peer.SendBarrier();
            for (int budget = 0; budget < 256; budget++)
            {
                var packet = peer.Read();
                if (packet is { Kind: 1, Opcode: 1347 })
                {
                    That(!acknowledged, "边界屏障应答不重复");
                    Bytes(packet.Body, [1], "边界屏障应答完整");
                    acknowledged = true;
                }
                else if (packet is { Kind: 0, Opcode: 108 })
                {
                    That(++refreshes <= expectedRefreshes, "赛季边界只发布一次完整108");
                    CashShopTcpTests.AssertPromotionNativeRefresh(packet, 0, false,
                        active ? [282, 2449, 414, 181, 2532, 266, 2520] : [282, 2449, 414, 181, 2532, 266],
                        active ? checked((uint)end.ToUnixTimeSeconds()) : null);
                }
                else if (packet is { Kind: 0, Opcode: 706 })
                {
                    That(++limits <= expectedRefreshes, "赛季108对应一次积分限购刷新");
                    Bytes(packet.Body, peer.MileageLimits, "积分限购完整保留");
                }
                else if (packet is { Kind: 0, Opcode: 541 })
                {
                    That(dailyChunks < daily.Length, "在线日切礼盒分片不重复");
                    Bytes(packet.Body, daily[dailyChunks++], "在线日切礼盒名册及顺序完整保留");
                }
                else if (packet is { Kind: 0, Opcode: 1800 } && expectedPages)
                {
                    That(++passCount == 1 && missionCount == 0 && claimCount == 0 &&
                        refreshes == expectedRefreshes && limits == expectedRefreshes, "在线开启只发布一组顺序完整的战令三页");
                    Bytes(packet.Body, Build(writer => { writer.Write(0u); writer.Write(1u); writer.Write(0u); }), "在线开启的初始战令进度完整");
                }
                else if (packet is { Kind: 0, Opcode: 1801 } && expectedMissions is not null)
                {
                    That(++missionCount == 1 && claimCount == 0 && (!expectedPages || passCount == 1),
                        "赛季起点及跨日只发布一份当前任务快照，开启时严格位于进度页之后");
                    Bytes(packet.Body, expectedMissions, "1801完整对应当前权威任务状态");
                }
                else if (packet is { Kind: 0, Opcode: 1802 } && expectedPages)
                {
                    That(passCount == 1 && missionCount == 1 && ++claimCount == 1, "在线开启领奖页严格位于进度页和任务页之后");
                    Bytes(packet.Body, new byte[20], "在线开启的空领取位完整");
                }
                else peer.ValidateServiceDayNotice(packet);
                if (acknowledged && refreshes == expectedRefreshes && limits == expectedRefreshes && dailyChunks == daily.Length &&
                    missionCount == (expectedMissions is null ? 0 : 1) &&
                    passCount == (expectedPages ? 1 : 0) && claimCount == (expectedPages ? 1 : 0))
                {
                    foreach (var extra in PartyDungeonTcpTests.Drain(peer)) peer.ValidateServiceDayNotice(extra);
                    return;
                }
            }
            throw new InvalidOperationException("赛季边界通知超过预算");
        }
    }

    static int NativePort(TcpTestFixture fixture)
    {
        using var ready = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Options.LogDirectory, "ready.json")));
        return ready.RootElement.GetProperty("NativePort").GetInt32();
    }

    static void VerifyListenerRollback()
    {
        const string row = "`<chn_channel_info_028>` 1 `[granfloris]` 5 0 0 0 0 0 0 0 0 0 0 ``";
        var catalog = ChannelCatalog.Parse("[server]\n2\n10 " + row + "\n11 " + row + "\n[/server]\n");
        var primary = new TcpListener(IPAddress.Loopback, 0);
        var occupied = new TcpListener(IPAddress.Loopback, 0);
        primary.Start(); occupied.Start();
        int primaryPort = ((IPEndPoint)primary.LocalEndpoint).Port;
        int aliasPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var listeners = new GameChannelListeners(new() { GamePort = primaryPort, ChannelEntryPortBase = aliasPort }, catalog);
        try
        {
            primary.Stop();
            Reject<SocketException>(listeners.Start, "附加入口被占用时拒绝整组启动");
            That(listeners.Bound.Count == 0 && listeners.Endpoints.Count == 0, "入口绑定失败关闭已经启动的主入口，不发布半份目录");
            occupied.Stop();
            listeners.Start();
            That(listeners.Endpoints.Select(row => row.Port).SequenceEqual(new[] { primaryPort, aliasPort }),
                "失败后可恢复同一固定端口计划，主入口与附加入口没有残留占用");
        }
        finally
        {
            listeners.Stop(); primary.Stop(); occupied.Stop();
        }
    }
}
