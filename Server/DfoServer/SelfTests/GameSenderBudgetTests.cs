using DfoServer.Game.Accounts;
using DfoServer.Network;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GameSenderBudgetTests
{
    public static async Task RunAsync()
    {
        int checks = TestCheck.Count;
        await OverflowAsync(byBytes: true);
        await OverflowAsync(byBytes: false);
        await CoalescingAsync(stale: false);
        await CoalescingAsync(stale: true);
        await ActiveMoveAsync();
        await ReplacementOverflowAsync();
        await ConcurrentMovesAsync();
        await DepartureAreaAsync();
        await PhaseDepartureAsync();
        await WriteFailureAsync();
        await WrittenCallbackAsync();
        await ResultWrittenSequenceAsync();
        await PreparedBodyAsync();
        await QueuedPublicationAsync();
        await RevalidatedProtectedAsync();
        await QueuedPartyCommandAsync();
        await AcceptedPostAsync();
        await ConfirmedAreaAsync();
        await RunBatchAsync();
        Console.WriteLine($"PASS {TestCheck.Count - checks} game sender budget assertions");
    }

    static async Task ConfirmedAreaAsync()
    {
        foreach (bool fail in new[] { false, true })
        {
            using var owner = new AccountOwners().Acquire("confirmed-area", () => { });
            using var stop = new CancellationTokenSource();
            using var stream = new HeldStream { FailWrite = fail };
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
            var held = sender.Send(0, 22, [0], "held");
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool current = true;
            var skipped = sender.SendConfirmedAsync(0, 23, [0], "stale-area", () => current);
            bool outer = true;
            Task<bool> staleOuter;
            using (sender.QueuePublication(() => outer))
                staleOuter = sender.SendConfirmedAsync(0, 23, [0], "outer-area", () => true);
            current = false;
            outer = false;
            stream.Release.TrySetResult();
            if (fail)
            {
                await FailuresAsync([held, skipped, staleOuter]);
                continue;
            }
            await held;
            TestCheck.That(!await skipped && stream.Frames.Count == 1,
                "23在队列中守卫失效返回明确未发布，不把Task完成当作成功写帧");
            TestCheck.That(!await staleOuter && stream.Frames.Count == 1,
                "23真实发布复验外层共享发布守卫，不能只检查旅行回执");
            using (sender.QueuePublication(() => false))
                TestCheck.That(!await sender.SendConfirmedAsync(0, 23, [0], "outer-already-stale", () => true),
                    "入队前外层失效也明确拒绝且不伪造已发布");
            TestCheck.That(await sender.SendConfirmedAsync(0, 23, [1], "current-area", () => true) && stream.Frames.Count == 2,
                "23仅在真实写帧完成之后返回成功");
        }
    }

    static async Task ResultWrittenSequenceAsync()
    {
        var owners=new AccountOwners(); using var owner=owners.Acquire("result-owner",()=>{});
        using var peer=owners.Acquire("result-peer",()=>{});
        using var stop=new CancellationTokenSource(); using var stream=new HeldStream();
        await using var sender=new GameConnectionSender(owner,stream,stop,0,(_,_,_,_,_)=>{});
        var held=sender.Send(0,587,[3,0],"phase");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool resultWritten=false,allowAck=false; int confirmed=0;
        void PostPair()
        {
            sender.TryPost(0,600,[7],"result",()=>!resultWritten,()=>resultWritten=true);
            sender.TryPost(1,660,[1],"ack",()=>resultWritten&&allowAck,afterWritten:()=>
                peer.Execute(()=>{confirmed++;return true;}));
        }
        using(sender.QueuePublication(()=>true)) PostPair();
        TestCheck.That(!resultWritten&&confirmed==0,"入队不提前标结果或ACK确认，不等待socket");
        stream.Release.TrySetResult(); await held; await sender.DrainAsync();
        TestCheck.That(resultWritten&&confirmed==0&&stream.Frames.Count==2,"结果写成功但ACK门禁拒绝不确认奖励");
        allowAck=true; PostPair(); await sender.DrainAsync();
        TestCheck.That(confirmed==1&&stream.Frames.Count==3,"合法重试跳过已written结果但仍写ACK，锁外回调可访问另一owner");
        TestCheck.Bytes(stream.Frames[2],GameFrame.Build(1,660,2,[1]),"ACK严格排在成功结果帧之后");
        sender.TryPost(1,660,[1],"callback-failure",afterWritten:()=>throw new IOException("test callback failure"));
        var barrier=sender.DrainAsync();
        await FailuresAsync([barrier]); await sender.DisposeAsync();
        TestCheck.That(sender.PendingBytes==0&&stop.IsCancellationRequested,"回调异常沿原泵关闭路径释放全部预算及等待者");
    }

    static async Task PreparedBodyAsync()
    {
        using var owner = new AccountOwners().Acquire("prepared-countdown", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        var held = sender.Send(0, 2, [1], "held");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        uint seconds = 10; int prepared = 0;
        sender.PostPrepared(0, 597, 5, () => { prepared++; return Network.Builders.RaidCombatPackets.PhaseRemaining(seconds); },
            "phase-clock", () => true);
        sender.PostPrepared(0, 597, 5, () => throw new InvalidOperationException("stale must not prepare"), "stale-clock", () => false);
        sender.PostPrepared(0, 597, 5, () => null, "expired-clock", () => true);
        TestCheck.That(prepared == 0 && sender.PendingBytes == 17 + 3 * 21, "延迟构包仍按固定长度预算，不提前冻结秒数");
        seconds = 2;
        stream.Release.TrySetResult(); await held;
        await sender.DrainAsync();
        TestCheck.That(prepared == 1 && stream.Frames.Count == 2 && sender.PendingBytes == 0, "旧身份及到期代不写帧，预算完整释放");
        TestCheck.Bytes(stream.Frames[1], GameFrame.Build(0, 597, 1, [0, 2, 0, 0, 0]), "慢队列恢复写实际剩余2秒，不重新给10秒");
    }

    static async Task AcceptedPostAsync()
    {
        using var owner = new AccountOwners().Acquire("accepted-post", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        var held = sender.Send(0, 2, [1], "held");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(sender.TryPost(0, 47, [1, 2, 3], "result") && !held.IsCompleted && sender.PendingBytes == 36,
            "完整结果被有界队列接受可立即确认，不等待慢socket");
        TestCheck.That(!sender.TryPost(0, 47, new byte[checked((int)GameConnectionSender.MaxPendingBytes)], "overflow") &&
            stop.IsCancellationRequested, "预算拒绝明确返回false，不能冒充结果已入队");
        await FailuresAsync([held]);
        await sender.DisposeAsync();
        TestCheck.That(sender.PendingBytes == 0 && stream.Frames.Count == 0,
            "拒绝及断线释放原队列，不把入队接受解释为客户端已收到");
    }

    static async Task QueuedPublicationAsync()
    {
        using var owner = new AccountOwners().Acquire("queued-publication", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        Task held = sender.Send(0, 2, [1], "held");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool generation = true, revision = true;
        int verified = 0;
        using (sender.QueuePublication(() => generation))
        {
            TestCheck.That(sender.Send(0, 37, [2], "old-scene").IsCompletedSuccessfully,
                "共享结果入有界队列，不等待慢客户端写入");
            TestCheck.That(sender.ClearScene().IsCompletedSuccessfully, "清场与后续帧在同一队列排队，不占队伍门禁等网络");
            await sender.Send(0, 38, [3], "committed", () => { verified++; return revision; });
            await sender.Send(0, 38, [9], "rejected", () => false);
        }
        revision = false;
        Task barrier = sender.Send(1, 3, [4], "barrier");
        TestCheck.That(!barrier.IsCompleted && verified == 1 && sender.PendingBytes <= GameConnectionSender.MaxPendingBytes,
            "发布作用域退出后恢复可靠等待，守卫只在提交结果入队时检查revision");
        using var healthyOwner = new AccountOwners().Acquire("queued-healthy", () => { });
        using var healthyStop = new CancellationTokenSource();
        using var healthyStream = new MemoryStream();
        await using var healthy = new GameConnectionSender(healthyOwner, healthyStream, healthyStop, 0, (_, _, _, _, _) => { });
        await healthy.Send(1, 3, [1], "healthy").WaitAsync(TimeSpan.FromSeconds(2));
        TestCheck.That(healthyStream.Length > 0 && !barrier.IsCompleted, "另一连接发送不依赖慢连接完成");
        stream.Release.TrySetResult();
        await Task.WhenAll(held, barrier).WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 4 && verified == 1, "拒绝帧不发送，清场前已提交帧与后续结果保持FIFO，不被后续revision吞掉");
        TestCheck.Bytes(stream.Frames[1], GameFrame.Build(0, 37, 1, [2]), "本人清场前的已提交消息必须先发出");
        TestCheck.Bytes(stream.Frames[2], GameFrame.Build(0, 38, 2, [3]), "已提交结果保持包序、CRC及完整内容");
        using (sender.QueuePublication(() => generation))
        {
            generation = false;
            await sender.Send(0, 38, [5], "stale-generation");
        }
        await sender.Send(1, 3, [6], "final-barrier");
        TestCheck.That(stream.Frames.Count == 5 && sender.PendingBytes == 0, "旧generation结果不入队，预算完整归还");
    }

    static async Task RevalidatedProtectedAsync()
    {
        using var owner = new AccountOwners().Acquire("revalidated-protected", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        Task held = sender.Send(0, 2, [1], "held-native-page");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool outer = true, pageCurrent = true, committed = true;
        int committedChecks = 0;
        using (sender.QueuePublication(() => outer))
        {
            Task stale = sender.SendProtectedRevalidated(0, 108, [2], "old-native-page", () => pageCurrent);
            Task fresh = sender.SendProtectedRevalidated(0, 108, [3], "fresh-native-page", () => true);
            Task original = sender.SendProtected(0, 108, [4], "original-committed-page",
                () => { committedChecks++; return committed; });
            long pending = sender.PendingBytes;
            Task rejected = sender.SendProtectedRevalidated(0, 108, [9], "rejected-native-page", () => false);
            TestCheck.That(stale.IsCompletedSuccessfully && fresh.IsCompletedSuccessfully && original.IsCompletedSuccessfully &&
                rejected.IsCompletedSuccessfully && !held.IsCompleted && sender.PendingBytes == pending,
                "共享原生活动页只入原有界队列，初始拒绝不占预算也不等待慢socket");
        }
        bool otherOuter = true;
        using (sender.QueuePublication(() => otherOuter))
            await sender.SendProtectedRevalidated(0, 108, [5], "stale-outer-native-page", () => true);
        pageCurrent = false; committed = false; otherOuter = false;
        Task standalone = sender.SendProtectedRevalidated(0, 108, [6], "standalone-native-page", () => true);
        Task barrier = sender.Send(1, 3, [7], "native-page-barrier");
        TestCheck.That(!standalone.IsCompleted && !barrier.IsCompleted && committedChecks == 1 &&
            sender.PendingBytes <= GameConnectionSender.MaxPendingBytes,
            "非共享入口保留真实发送等待，旧提交guard仍只在入队时检查");
        stream.Release.TrySetResult();
        await Task.WhenAll(held, standalone, barrier).WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 5 && sender.PendingBytes == 0 && committedChecks == 1,
            "写前拒绝旧页面与失效外层会话，新页面和旧已提交结果保留且全部预算归还");
        TestCheck.Bytes(stream.Frames[0], GameFrame.Build(0, 2, 0, [1]), "原受阻帧保持");
        TestCheck.Bytes(stream.Frames[1], GameFrame.BuildProtected(0, 108, [3]), "当前新108完整使用Protected帧");
        TestCheck.Bytes(stream.Frames[2], GameFrame.BuildProtected(0, 108, [4]), "旧提交结果不因后续revision失效被吞");
        TestCheck.Bytes(stream.Frames[3], GameFrame.BuildProtected(0, 108, [6]), "非共享新入口保留原Protected发送");
        TestCheck.Bytes(stream.Frames[4], GameFrame.Build(1, 3, 1, [7]), "Protected帧不改变原普通帧sequence");
    }

    static async Task QueuedPartyCommandAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-party-command-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new Persistence.CharacterRepository(Path.Combine(root, "game.db"));
            var point = new GameWorld.Towns.Location(1, 0, 10, 10);
            var towns = new GameWorld.Towns.TownCatalog([], point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var owners = new AccountOwners();
            using var slowOwner = owners.Acquire("command-slow", () => { });
            using var fastOwner = owners.Acquire("command-fast", () => { });
            using var slowStop = new CancellationTokenSource();
            using var fastStop = new CancellationTokenSource();
            using var slowStream = new HeldStream();
            using var fastStream = new MemoryStream();
            await using var slow = new GameConnectionSender(slowOwner, slowStream, slowStop, 0, (_, _, _, _, _) => { });
            await using var fast = new GameConnectionSender(fastOwner, fastStream, fastStop, 0, (_, _, _, _, _) => { });
            var party = new Game.Party.PartySnapshot(1, [], 0, 1);
            var slowSession = new Game.Session.GameSession(repository, towns, slowOwner) { CurrentParty = () => party };
            var fastSession = new Game.Session.GameSession(repository, towns, fastOwner) { CurrentParty = () => party };
            var slowContext = new Network.Protocol.GameConnectionContext(new(1, System.Net.IPAddress.Loopback, slowStream, slowStop),
                slowOwner, slowSession, slow);
            var fastContext = new Network.Protocol.GameConnectionContext(new(2, System.Net.IPAddress.Loopback, fastStream, fastStop),
                fastOwner, fastSession, fast);
            var commands = new Network.Protocol.GameCommandRegistry();
            commands.Register(CmdPacketType.SET_PARTY_INFO, async (context, _) =>
            {
                await context.Reply(CmdPacketType.SET_PARTY_INFO, [1], "party-local-reply");
                return Network.Protocol.CommandResult.Handled;
            }, nameof(GameSenderBudgetTests));
            commands.Register(CmdPacketType.EXIT, async (context, _) =>
            {
                await context.Reply(CmdPacketType.EXIT, [1], "party-exit-reply");
                return Network.Protocol.CommandResult.CloseConnection;
            }, nameof(GameSenderBudgetTests));
            var waitingArea = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            commands.Register(CmdPacketType.SET_USER_AREA, (context, _) =>
            {
                context.AfterDispatch = async () =>
                {
                    TestCheck.That(context.DispatchGates is null && context.CommandGate.CurrentCount == 1 &&
                        party.Commands.CurrentCount == 1, "等待真实23前已释放本人及共享队伍门禁");
                    waitingArea.TrySetResult();
                    TestCheck.That(await context.Sender.SendConfirmedAsync(0, 23, [1], "confirmed-area-after-dispatch", () => true),
                        "AfterDispatch由原调用等待真实23写出，未使用脱离所有者的后台任务");
                };
                return Task.FromResult(Network.Protocol.CommandResult.Handled);
            }, nameof(GameSenderBudgetTests));
            commands.Seal();
            Task held = slow.Send(0, 2, [1], "held");
            await slowStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var request = new Packet(1, (ushort)CmdPacketType.SET_PARTY_INFO, []);
            await commands.DispatchAsync(slowContext, request).WaitAsync(TimeSpan.FromSeconds(2));
            Task closing = commands.DispatchAsync(slowContext, new(1, (ushort)CmdPacketType.EXIT, []));
            TestCheck.That(!closing.IsCompleted, "退出须在门禁外等待队列中的应答真正写出");
            Task moving = commands.DispatchAsync(slowContext, new(1, (ushort)CmdPacketType.SET_USER_AREA, []));
            await waitingArea.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await commands.DispatchAsync(fastContext, request).WaitAsync(TimeSpan.FromSeconds(2));
            await fast.Send(0, 2, [2], "fast-barrier");
            TestCheck.That(!held.IsCompleted && !moving.IsCompleted && fastStream.Length > 0 && party.Commands.CurrentCount == 1,
                "成员本地应答不等待慢写入，释放队伍门禁后队友命令和响应继续");
            slowStream.Release.TrySetResult();
            await Task.WhenAll(held, closing, moving).WaitAsync(TimeSpan.FromSeconds(5));
            await slow.Send(0, 2, [3], "slow-barrier");
            TestCheck.That(slowStream.Frames.Count == 5 && slow.PendingBytes == 0, "慢连接恢复后按原序写出完整应答及真实23并释放预算");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true);
        }
    }

    static async Task OverflowAsync(bool byBytes)
    {
        var owners = new AccountOwners();
        using var owner = owners.Acquire("budget", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        byte[] body = new byte[byBytes ? 65520 : 1];
        var tasks = new List<Task> { sender.Send(0, 2, body, "held") };
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int queued = byBytes ? 31 : 256;
        for (int i = 0; i < queued; i++) tasks.Add(sender.Send(0, 2, body, "queued"));
        TestCheck.That(!stop.IsCancellationRequested && sender.PendingBytes == (queued + 1L) * (body.Length + 16), "active and queued messages retain their budget");
        var callbackCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = stop.Token.Register(() => callbackCompleted.TrySetResult(Task.Run(() => sender.PendingBytes).Wait(TimeSpan.FromSeconds(3))));
        tasks.Add(sender.Send(0, 2, body, "overflow"));
        TestCheck.That(stop.IsCancellationRequested && await callbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5)), "overflow cancels outside queue lock");
        await FailuresAsync(tasks);
        await sender.DisposeAsync();
        TestCheck.That(sender.PendingBytes == 0 && sender.PendingMoves == 0, "overflow drains all retained messages");
        TestCheck.That(stream.Frames.Count == 0, "blocked receiver cannot publish a successful send");

        // 一个慢接收连接退出，不应取消同一个账号集合中的其他连接。
        using var healthyOwner = owners.Acquire("healthy", () => { });
        using var healthyStop = new CancellationTokenSource();
        using var healthyStream = new MemoryStream();
        await using var healthy = new GameConnectionSender(healthyOwner, healthyStream, healthyStop, 9, (_, _, _, _, _) => { });
        await healthy.Send(1, 3, [1], "healthy").WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.Bytes(healthyStream.ToArray(), GameFrame.Build(1, 3, 9, [1]), "unrelated connection continues with unchanged frame");
        TestCheck.That(healthy.PendingBytes == 0 && !healthyStop.IsCancellationRequested, "completed reliable send releases budget before completion");
    }

    static async Task CoalescingAsync(bool stale)
    {
        using var owner = new AccountOwners().Acquire("coalescing", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 5, (_, _, _, _, _) => { });
        Task first = sender.Send(0, 2, [7], "held");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var actor = Actor(1, 1, 100, 200, 300);
        sender.Move(actor);
        TestCheck.That(sender.PendingMoves == 1 && sender.PendingBytes == 17 + 648, "pending move includes all retained snapshot bodies");
        var latest = Actor(1, 1, 9, 8, 7);
        sender.Move(latest);
        TestCheck.That(sender.PendingMoves == 1 && sender.PendingBytes == 17 + 72, "smaller replacement releases budget without another queue entry");
        sender.Move(actor);
        TestCheck.That(sender.PendingBytes == 17 + 648, "larger replacement reserves only its size difference");
        sender.Move(latest);
        if (stale) sender.InvalidateScene();
        Task barrier = sender.Send(1, 3, [1], "barrier");
        Task skipped = sender.Send(1, 3, [2], "guard-rejected", () => false);
        stream.Release.TrySetResult();
        await Task.WhenAll(first, barrier, skipped).WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(sender.PendingBytes == 0 && sender.PendingMoves == 0, "sent, stale and guard-rejected messages release their budget");
        TestCheck.That(stream.Frames.Count == (stale ? 2 : 4), "coalesced move emits only the current visible actor and position");
        if (!stale)
        {
            TestCheck.Bytes(stream.Frames[1], GameFrame.Build(0, (ushort)NotiPacketType.USERINFO, 6, latest.Actor.Span), "latest actor frame keeps sequence and CRC");
            TestCheck.Bytes(stream.Frames[2], GameFrame.Build(0, (ushort)NotiPacketType.USER_POSITION, 7, latest.Position.Span), "latest position replaces the old position");
        }
        TestCheck.That(!stop.IsCancellationRequested, "ordinary coalescing does not cancel connection");
    }

    static async Task ActiveMoveAsync()
    {
        using var owner = new AccountOwners().Acquire("active-move", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        sender.Move(Actor(1, 1, 100, 200, 300) with { Area = new byte[10] });
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(sender.PendingMoves == 0 && sender.PendingBytes == 674, "active snapshot also charges the area payload and its frame header");
        sender.Move(Actor(1, 1, 9, 8, 7));
        TestCheck.That(sender.PendingMoves == 1 && sender.PendingBytes == 674 + 72, "next move and active move have independent charges");
        Task clear = sender.ClearScene();
        await sender.DisposeAsync();
        await FailuresAsync([clear]);
        TestCheck.That(sender.PendingBytes == 0 && sender.PendingMoves == 0, "shutdown releases active and queued move snapshots");
    }

    static async Task ReplacementOverflowAsync()
    {
        using var owner = new AccountOwners().Acquire("replacement", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        byte[] body = new byte[65520];
        var tasks = new List<Task> { sender.Send(0, 2, body, "held") };
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 30; i++) tasks.Add(sender.Send(0, 2, body, "queued"));
        sender.Move(Actor(1, 1, 10, 10, 10));
        TestCheck.That(!stop.IsCancellationRequested && sender.PendingBytes == 31L * 65536 + 78, "small move fits remaining byte budget");
        sender.Move(Actor(1, 1, 40000, 40000, 1));
        TestCheck.That(stop.IsCancellationRequested, "replacement growth exceeding byte budget closes the receiver");
        await FailuresAsync(tasks);
        await sender.DisposeAsync();
        TestCheck.That(sender.PendingBytes == 0, "replacement overflow releases all original charges");
    }

    static async Task ConcurrentMovesAsync()
    {
        using var owner = new AccountOwners().Acquire("concurrent", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        Task first = sender.Send(0, 2, [1], "held");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 100; i++) sender.Move(Actor((ushort)(worker + 1), 1, i, i + 1, i + 2));
        })));
        TestCheck.That(sender.PendingMoves == 8 && sender.PendingBytes == 17 + 8 * 348, "concurrent replacements keep exact final charges");
        sender.InvalidateScene();
        Task barrier = sender.ClearScene();
        stream.Release.TrySetResult();
        await Task.WhenAll(first, barrier).WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(sender.PendingBytes == 0 && sender.PendingMoves == 0 && stream.Frames.Count == 1, "stale concurrent moves drain without sending old snapshots");
    }

    static async Task WrittenCallbackAsync()
    {
        foreach(int scenario in new[]{0,1,2,3})
        {
            var owners=new AccountOwners();using var owner=owners.Acquire("written",()=>{});
            using var stop=new CancellationTokenSource();using var stream=new HeldStream();
            await using var sender=new GameConnectionSender(owner,stream,stop,0,(_,_,_,_,_)=>{});
            Task held=sender.Send(1,1347,[1],"held-written");
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            int written=0;bool current=true;
            sender.Post(0,587,[2,0],"written-contract",()=>current,()=>written++);
            Task barrier=sender.DrainAsync();
            AccountOwners.Lease? replacement=null;
            if(scenario==1)current=false;
            if(scenario==2)stop.Cancel();
            if(scenario==3)replacement=owners.Acquire("written",()=>{});
            try
            {
                TestCheck.That(written==0,"写入阻塞期间不提前调用展示Written");
                stream.Release.TrySetResult();
                if(scenario<2)await Task.WhenAll(held,barrier).WaitAsync(TimeSpan.FromSeconds(2));
                else if(scenario==2)await FailuresAsync([held,barrier]);
                else
                {
                    bool stale=false;
                    try{await Task.WhenAll(held,barrier).WaitAsync(TimeSpan.FromSeconds(2));}
                    catch(InvalidOperationException error) when(error.Message=="Stale account generation"){stale=true;}
                    TestCheck.That(stale,"旧owner在原发送泵拒绝，不执行Written回调");
                }
                await sender.DisposeAsync();
                TestCheck.That(written==(scenario==0?1:0),"Written仅对成功写出的当前owner帧执行一次；拒绝/取消/旧owner不执行");
            }
            finally{stream.Release.TrySetResult();replacement?.Dispose();}
        }
    }

    static async Task WriteFailureAsync()
    {
        using var owner = new AccountOwners().Acquire("failure", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream { FailWrite = true };
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        int written=0;
        var tasks = new List<Task> { sender.Send(0, 2, [1], "held") };
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        sender.Post(0,587,[2,0],"queued-written",written:()=>written++);
        tasks.Add(sender.Send(0, 2, [2], "queued"));
        tasks.Add(sender.ClearScene());
        stream.Release.TrySetResult();
        await FailuresAsync(tasks);
        await sender.DisposeAsync();
        TestCheck.That(stop.IsCancellationRequested && sender.PendingBytes == 0 && written==0, "write failure cancels connection, drains reliable waiters and does not confirm queued display");
        await FailuresAsync([sender.Send(0, 2, [3], "closed")]);
        TestCheck.That(sender.PendingBytes == 0, "closed queue rejects without reserving bytes");
    }

    static async Task DepartureAreaAsync()
    {
        using var owner = new AccountOwners().Acquire("departure-area", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new HeldStream();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        Task held = sender.Send(1, 1347, [1], "held");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        byte[] area = [1, 0, 38, 2, 61, 4, 249, 0, 0, 1];
        sender.Enter(Actor(1, 1, 1, 1, 1));
        sender.Leave(1, 1, destinationArea: area);
        sender.Leave(1, 2, destinationArea: area);
        TestCheck.That(sender.PendingBytes == 17 + 51 + 2 * 26, "切区离场及过期成员消息均计入区域包体和帧头");
        Task barrier = sender.Send(1, 1347, [1], "barrier");
        stream.Release.TrySetResult();
        await Task.WhenAll(held, barrier).WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 6 && sender.PendingBytes == 0, "精确成员仅离场一次并释放区域消息预算");
        TestCheck.Bytes(stream.Frames[4], GameFrame.Build(0, 23, 4, area), "普通切区发送目标区域而非销毁队伍引用的NOTI6");
        sender.Enter(Actor(1, 3, 1, 1, 1));
        await sender.Send(1, 1347, [1], "reenter");
        int before = stream.Frames.Count;
        await sender.ClearScene(SceneActorClear.Preserve);
        TestCheck.That(stream.Frames.Count == before, "本人普通切区只清服务器可见集合，不发NOTI6");
        sender.Enter(Actor(1, 4, 1, 1, 1));
        await sender.Send(1, 1347, [1], "new-scene");
        await sender.ClearScene();
        TestCheck.Bytes(stream.Frames[^1], GameFrame.Build(0, 6, (ushort)(stream.Frames.Count - 1), [1, 0]),
            "重逢后真正清场仍删除当前Actor，普通切区没有遗留旧membership");
    }

    static async Task PhaseDepartureAsync()
    {
        foreach (bool staleView in new[] { false, true })
        {
            using var owner = new AccountOwners().Acquire("phase-budget", () => { });
            using var stop = new CancellationTokenSource();
            using var stream = new HeldStream();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
            Task held = sender.Send(1, 1347, [1], "held");
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            sender.Enter(Actor(1, 1, 1, 1, 1));
            sender.Leave(1, 2, hideActor: true);
            sender.Leave(1, 1, hideActor: true);
            sender.Leave(2, 1, hideActor: true);
            TestCheck.That(sender.PendingBytes == 17 + 51 + 3 * 23,
                "阶段离场按两行状态包体7B及16B帧头计费，包括未知和旧membership");
            Task cleared = staleView ? sender.ClearScene(SceneActorClear.Hide) : Task.CompletedTask;
            if (staleView) TestCheck.That(sender.PendingBytes == 17 + 51 + 4 * 23, "阶段清场控制消息保留完整状态帧额度");
            Task barrier = sender.Send(1,1347,[1],"barrier");
            stream.Release.TrySetResult();
            await Task.WhenAll(held,cleared,barrier).WaitAsync(TimeSpan.FromSeconds(5));
            TestCheck.That(sender.PendingBytes == 0 && stream.Frames.Count == (staleView ? 2 : 6),
                "旧视图不会产生幽灵实体或删除未见Actor，所有阶段消息释放原额度");
            if (!staleView)
                TestCheck.Bytes(stream.Frames[4],GameFrame.Build(0,3,4,[2,1,0,1,1,0,0]),
                    "精确membership只隐藏一次且在同帧恢复城镇状态，没有NOTI6");
            sender.Enter(Actor(1,3,1,1,1));
            await sender.Send(1,1347,[1],"reenter");
            int before = stream.Frames.Count;
            await sender.ClearScene(SceneActorClear.Hide);
            TestCheck.That(stream.Frames.Count == before + 1 && sender.PendingBytes == 0,
                "新阶段清场隐藏已送达实体且完成后预算归零");
            TestCheck.Bytes(stream.Frames[^1],GameFrame.Build(0,3,(ushort)before,[2,1,0,1,1,0,0]),
                "本人阶段清场也保留Actor和队伍引用");
        }
    }

    static RemoteTownActor Actor(ushort id, long membership, int actor, int state, int position) =>
        new(id, membership, new byte[actor], new byte[state], new byte[position], () => true);

    static async Task FailuresAsync(IEnumerable<Task> tasks)
    {
        foreach (var task in tasks)
        {
            bool rejected = false;
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { rejected = true; }
            TestCheck.That(rejected, "reliable waiter ends with failure, never hangs or succeeds after cancellation");
        }
    }

    internal sealed class HeldStream : MemoryStream
    {
        public bool FailWrite { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<byte[]> Frames { get; } = [];
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (FailWrite) throw new IOException("synthetic send failure");
            Frames.Add(buffer.ToArray());
        }
    }
}
