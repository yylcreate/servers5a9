using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Testing;

namespace DfoServer;

internal static class TownPresenceConcurrencyTests
{
    public static async Task RunAsync()
    {
        int before = TestCheck.Count;
        await VisibilityAsync();
        await CancellationAsync();
        await RaidScopesAsync();
        Console.WriteLine($"PASS {TestCheck.Count - before} 城镇跨账号锁序、可见性、选图离场与取消收尾断言");
    }

    static async Task VisibilityAsync()
    {
        var location = new Location(1, 0, 10, 10);
        var area = new TownArea(1, 0, 1, [], [], [], location,
            new("shared.map", [new(new(0, 0, 20, 20), [], [])], [], false, []), [], []);
        var towns = new TownCatalog(new() { [(1, 0)] = area }, location, location, new(0, [], []), [], new Dictionary<uint, uint[]>());
        var presence = new TownPresence(towns);
        var owners = new AccountOwners();
        using var a = owners.Acquire("scene-a", () => { });
        using var b = owners.Acquire("scene-b", () => { });
        using var stopA = new CancellationTokenSource();
        using var stopB = new CancellationTokenSource();
        var sentA = new List<(byte Kind, ushort Opcode, byte[] Body)>();
        var sentB = new List<(byte Kind, ushort Opcode, byte[] Body)>();
        await using var sendA = new GameConnectionSender(a, Stream.Null, stopA, 0,
            (kind, opcode, _, body, _) => sentA.Add((kind, opcode, body.ToArray())));
        await using var sendB = new GameConnectionSender(b, Stream.Null, stopB, 0,
            (kind, opcode, _, body, _) => sentB.Add((kind, opcode, body.ToArray())));
        var roleA = new Character(1, 0, "SceneA", 1, location, location);
        var roleB = new Character(2, 0, "SceneB", 1, location, location);
        presence.Join(a, sendA, roleA);
        presence.Join(b, sendB, roleB);
        await Task.WhenAll(Drain(sendA), Drain(sendB));
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocked = Task.Run(() => a.Execute(() =>
        {
            presence.Refresh(a, sendA, roleA);
            ready.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return true;
        }));
        TestCheck.That(ready.Wait(TimeSpan.FromSeconds(5)), "源账号发布快照后仍持业务锁");
        try
        {
            await Drain(sendB);
            TestCheck.That(!stopB.IsCancellationRequested && presence.Count == 2, "接收者可见性检查不等待源账号锁");
        }
        finally { release.Set(); }
        await blocked.WaitAsync(TimeSpan.FromSeconds(5));

        using var both = new CountdownEvent(2);
        Task Update(AccountOwners.Lease owner, GameConnectionSender sender, Character character) => Task.Run(() => owner.Execute(() =>
        {
            both.Signal();
            if (!both.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Account gates are not independent");
            presence.Move(owner, sender, character);
            return true;
        }));
        await Task.WhenAll(Update(a, sendA, roleA), Update(b, sendB, roleB)).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(Drain(sendA), Drain(sendB));
        TestCheck.That(!stopA.IsCancellationRequested && !stopB.IsCancellationRequested, "双向广播不嵌套对方账号锁");
        await Task.WhenAll(Task.Run(() => presence.Remove(sendA)), Task.Run(() => presence.Remove(sendB)));
        await Task.WhenAll(Drain(sendA), Drain(sendB));
        TestCheck.That(presence.Count == 0, "并发精确离场回收全部索引");

        using var observer = owners.Acquire("scene-observer", () => { });
        using var stopObserver = new CancellationTokenSource();
        var sentObserver = new List<(byte Kind, ushort Opcode, byte[] Body)>();
        await using var sendObserver = new GameConnectionSender(observer, Stream.Null, stopObserver, 0,
            (kind, opcode, _, body, _) => sentObserver.Add((kind, opcode, body.ToArray())));
        presence.Join(a, sendA, roleA);
        presence.Join(b, sendB, roleB);
        presence.Join(observer, sendObserver, new(3, 0, "Observer", 1, location, location));
        await Task.WhenAll(Drain(sendA), Drain(sendB), Drain(sendObserver));
        sentA.Clear();
        sentB.Clear();
        sentObserver.Clear();
        presence.Remove(sendA, preserveActors: new HashSet<ushort> { roleA.Id, roleB.Id });
        await sendA.ClearScene(SceneActorClear.Hide);
        await Task.WhenAll(Drain(sendA), Drain(sendB), Drain(sendObserver));
        TestCheck.That(sentB.Any(frame => frame is { Kind: 0, Opcode: 3 } &&
            frame.Body.SequenceEqual(new byte[] { 2, 1, 0, 1, 1, 0, 0 })) && sentB.All(frame => frame.Opcode != 6),
            "组队选图在队友视图中只隐藏实体，不发送删除Actor的6号通知");
        TestCheck.That(sentObserver.Any(frame => frame is { Kind: 0, Opcode: 6 } &&
            frame.Body.SequenceEqual(new byte[] { 1, 0 })) && sentObserver.All(frame => frame is not { Kind: 0, Opcode: 3, Body.Length: 7 }),
            "非队友城镇观察者仍删除离场Actor，不改变原有离场语义");
        TestCheck.That(new byte[] { 2, 3 }.All(id => sentA.Any(frame => frame is { Kind: 0, Opcode: 3 } &&
            frame.Body.SequenceEqual(new byte[] { 2, id, 0, 1, id, 0, 0 }))) && sentA.All(frame => frame.Opcode != 6),
            "本人选图清场隐藏旧实体并清理同屏账本，不销毁已缓存Actor");
        presence.Remove(sendB);
        presence.Remove(sendObserver);
        await Task.WhenAll(Drain(sendB), Drain(sendObserver));
        TestCheck.That(presence.Count == 0, "保留Actor的选图离场仍回收全部城镇成员索引");
    }

    static async Task CancellationAsync()
    {
        var owners = new AccountOwners();
        using var source = owners.Acquire("source", () => { });
        using var target = owners.Acquire("target", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BlockedStream();
        await using var sender = new GameConnectionSender(target, stream, stop, 0, (_, _, _, _, _) => { });
        var sends = new List<Task> { sender.Send(0, 2, new byte[65520], "blocked") };
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task held = Task.Run(() => target.Execute(() =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return true;
        }));
        TestCheck.That(entered.Wait(TimeSpan.FromSeconds(5)), "接收账号持锁以验证取消回调不反向等待");
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = stop.Token.Register(() =>
        {
            target.Dispose();
            callback.TrySetResult();
        });
        try
        {
            await Task.Run(() => source.Execute(() =>
            {
                for (int i = 0; i < 32; i++) sends.Add(sender.Send(0, 2, new byte[65520], "overflow"));
                return true;
            })).WaitAsync(TimeSpan.FromSeconds(2));
            TestCheck.That(stop.IsCancellationRequested && !callback.Task.IsCompleted, "源账号不等待接收账号取消清理，取消标记立即生效");
        }
        finally { release.Set(); }
        await held.WaitAsync(TimeSpan.FromSeconds(5));
        await sender.DisposeAsync();
        await callback.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException) { }
        TestCheck.That(sends.All(task => task.IsCanceled || task.IsFaulted) && sender.PendingBytes == 0 && !target.IsCurrent,
            "收尾等待取消回调、发送泵及全部可靠任务，不遗留owner和队列");
        TestCheck.That(source.Execute(() => true), "源账号未被慢接收者取消");
    }

    static Task Drain(GameConnectionSender sender) => sender.Send(1, 3, [1], "presence-concurrency-barrier").WaitAsync(TimeSpan.FromSeconds(2));

    internal static async Task RaidScopesAsync()
    {
        int before = TestCheck.Count;
        var location = new Location(57, 2, 10, 10);
        var areas = new Dictionary<(byte, byte), TownArea>();
        foreach (byte area in new byte[] { 0, 1, 2, 3, 33 })
            areas.Add((57, area), new(57, area, 1, [], [], [], location with { Area = area },
                new("raid-scope.map", [new(new(0, 0, 30, 30), [], [])], [], false, []), [], []));
        var towns = new TownCatalog(areas, location, location, new(0, [], []), [], new Dictionary<uint, uint[]>());
        var presence = new TownPresence(towns);
        var owners = new AccountOwners();
        var all = Enumerable.Range(0, 4).Select(index => new ScopePeer(owners, (ushort)(index + 1))).ToList();
        var peers = all.ToArray();
        var roles = Enumerable.Range(0, 4).Select(index => new Character((ushort)(index + 1), 0,
            "Scope" + index, 1, location, location)).ToArray();
        var groups = new[] { new RaidTownLifetime(), new RaidTownLifetime() };
        var scopes = Enumerable.Range(0, 4).Select(index => new RaidTownScope(new(groups[index / 2]),
            Member: new())).ToArray();
        async Task Flush() { foreach (var peer in peers) await Drain(peer.Sender); }
        void Clear() { foreach (var peer in peers) peer.Sent.Clear(); }
        bool From(ScopePeer peer, ushort opcode, ushort id) => peer.Sent.Any(row => row.Opcode == opcode &&
            row.Body.Length >= 2 && (ushort)(row.Body[0] | row.Body[1] << 8) == id);
        void Join(int index, RaidTownScope scope) => presence.Join(peers[index].Owner, peers[index].Sender, roles[index], scope: scope);
        try
        {
            for (int i = 0; i < peers.Length; i++) Join(i, scopes[i]);
            await Flush();
            for (int i = 0; i < peers.Length; i++)
                TestCheck.That(peers[i].Sent.Count(row => row.Opcode == 23) == 1 && From(peers[i], 23, roles[i ^ 1].Id),
                    "两团各两个不同账号：同地只建立本团地图实体");
            TestCheck.That(presence.CanInteract(peers[0].Owner, 1, peers[1].Owner, 2) &&
                !presence.CanInteract(peers[0].Owner, 1, peers[2].Owner, 3), "同团同屏可交互，异团不共享场景资格");
            Clear();
            roles[0] = roles[0] with { Position = location with { X = 11 } };
            presence.Move(peers[0].Owner, peers[0].Sender, roles[0], scope: scopes[0]);
            presence.Refresh(peers[0].Owner, peers[0].Sender, roles[0]);
            presence.Publish(peers[0].Owner, peers[0].Sender, 22, TownPackets.Position(roles[0], false), "scope-publish");
            await Flush();
            TestCheck.That(From(peers[1], 22, 1) && peers[1].Sent.Any(row => row.Opcode == 2) &&
                peers.Skip(2).All(peer => !peer.Sent.Any(row => row.Opcode is 2 or 22 or 23)),
                "Move、默认Refresh保留scope，通用Publish不越过团身份");

            presence.Refresh(peers[0].Owner, peers[0].Sender, roles[0] with { Position = location with { Area = 3 } },
                broadcast: false, scope: new(new(groups[1]), Member: new()), sameAreaOnly: true);
            TestCheck.That(presence.CanInteract(peers[0].Owner, 1, peers[1].Owner, 2) &&
                !presence.CanInteract(peers[0].Owner, 1, peers[2].Owner, 3),
                "同地团通知遇到已提交跨区位置不抢占原旅行，也不安装目标scope");

            // 真正阻塞发送器的WriteAsync，再提交三次同地身份变化；不是依赖客户端暂时不读。
            Clear();
            var held = new List<Task>();
            foreach (var peer in peers.Skip(1))
            {
                peer.Stream.Arm();
                held.Add(peer.Sender.Send(1, 3, new byte[65520], "scope-held-write"));
                await peer.Stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            roles[0] = roles[0] with { Position = location with { X = 12 } };
            presence.Move(peers[0].Owner, peers[0].Sender, roles[0]);
            scopes[0].Member!.Invalidate();
            TestCheck.That(!presence.CanInteract(peers[0].Owner, 1, peers[1].Owner, 2), "退团提交立即撤销旧成员资格，不等通知回调");
            scopes[0] = scopes[0] with { Member = new() };
            presence.Refresh(peers[0].Owner, peers[0].Sender, roles[0], broadcast: false, scope: scopes[0]);
            presence.Refresh(peers[0].Owner, peers[0].Sender, roles[0], broadcast: false,
                scope: new(new(groups[1]), Member: new()));
            roles[0] = roles[0] with { Position = location with { X = 15 } };
            presence.Refresh(peers[0].Owner, peers[0].Sender, roles[0], broadcast: false, scope: scopes[0]);
            // 慢账号的owner被占用不影响另一团的原owner与成员锁。
            await Task.Run(() => peers[2].Owner.Execute(() =>
            {
                presence.Move(peers[2].Owner, peers[2].Sender, roles[2]);
                return true;
            })).WaitAsync(TimeSpan.FromSeconds(2));
            foreach (var peer in peers.Skip(1)) peer.Stream.Release();
            await Task.WhenAll(held).WaitAsync(TimeSpan.FromSeconds(3));
            await Flush();
            TestCheck.That(peers[1].Sent.All(row => row.Opcode != 6) && From(peers[1], 23, 1) &&
                peers[1].Sent.Where(row => row.Opcode == 22 && row.Body[0] == 1 && row.Body[1] == 0)
                    .All(row => row.Body[2] == 15 && row.Body[3] == 0),
                "A→B→A旧位置不复活；旧Hide不删除新membership或队伍Actor");
            TestCheck.That(peers.Skip(2).All(peer => !From(peer, 23, 1)), "短暂异团scope的排队入场不能在返回后复活");

            var party = new RaidParty(7, 2, "before", [], default, 1, [new(null!, 0)], 8, 1);
            var changed = party with { Title = "after", Revision = 2,
                Members = [party.Members[0] with { Squad = 2, Inactive = true }] };
            var reused = new RaidParty(7, 2, "reused", [], default, 1, [new(null!, 0)], 8, 3);
            TestCheck.That(ReferenceEquals(changed.TownIdentity, party.TownIdentity) &&
                ReferenceEquals(changed.Members[0].TownPublication, party.Members[0].TownPublication) &&
                !ReferenceEquals(reused.TownIdentity, party.TownIdentity) &&
                !ReferenceEquals(reused.Members[0].TownPublication, party.Members[0].TownPublication),
                "改名/编队/活动with保留生命周期；复用团Key与新成员不复用token");
            var started = new RaidStarted(Guid.NewGuid(), default, []);
            TestCheck.That(new RaidTownScene(party.TownIdentity, started) !=
                new RaidTownScene(party.TownIdentity, started with { }),
                "开战身份按原对象引用区分，值相等record不冒充原实例");
            groups[0].Invalidate();
            Clear();
            presence.Publish(peers[0].Owner, peers[0].Sender, 22, TownPackets.Position(roles[0], false), "removed-raid");
            await Flush();
            TestCheck.That(!From(peers[1], 22, 1), "已删除团的旧token不可恢复为可见");

            for (int i = 0; i < peers.Length; i++)
            {
                roles[i] = roles[i] with { Position = location with { Area = 1 } };
                Join(i, RaidTownScope.Public);
            }
            await Flush();
            var old = peers[0];
            var replacement = new ScopePeer(owners, 1); all.Add(replacement); peers[0] = replacement;
            Join(0, RaidTownScope.Public);
            presence.Remove(old.Sender);
            await Flush();
            TestCheck.That(presence.Count == 4 && presence.CanInteract(replacement.Owner, 1, peers[1].Owner, 2),
                "旧owner精确收尾不能删除同角色新连接成员");
            foreach (byte area in new byte[] { 0, 1, 33 })
            {
                Clear();
                for (int i = 0; i < peers.Length; i++)
                {
                    roles[i] = roles[i] with { Position = location with { Area = area } };
                    Join(i, RaidTownScope.Public);
                }
                await Flush();
                TestCheck.That(peers.All(peer => peer.Sent.Where(row => row.Opcode == 23)
                    .Select(row => (ushort)(row.Body[0] | row.Body[1] << 8)).Distinct().Count() == 3),
                    "公共门厅/招募区及官方引导保留公共scope：" + area);
            }
        }
        finally
        {
            foreach (var peer in all) presence.Remove(peer.Sender);
            foreach (var peer in all) await peer.DisposeAsync();
        }
        TestCheck.That(presence.Count == 0, "攻坚scope矩阵结束后索引全部回收");
        Console.WriteLine($"PASS {TestCheck.Count - before} 漩涡团同屏、失效token、同地迁场及慢写membership断言");
    }

    sealed class ScopePeer : IAsyncDisposable
    {
        readonly CancellationTokenSource stop = new();
        internal AccountOwners.Lease Owner { get; }
        internal GameConnectionSender Sender { get; }
        internal ScopeStream Stream { get; } = new();
        internal System.Collections.Concurrent.ConcurrentQueue<(ushort Opcode, byte[] Body)> Sent { get; } = new();
        internal ScopePeer(AccountOwners owners, ushort id)
        {
            Owner = owners.Acquire("raid-scope-" + id, stop.Cancel);
            Sender = new(Owner, Stream, stop, id, (_, opcode, _, body, _) => Sent.Enqueue((opcode, body.ToArray())));
        }
        public async ValueTask DisposeAsync()
        {
            Stream.Release();
            await Sender.DisposeAsync();
            Owner.Dispose(); stop.Dispose(); Stream.Dispose();
        }
    }
    sealed class ScopeStream : MemoryStream
    {
        int armed;
        readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm() => Volatile.Write(ref armed, 1);
        internal void Release() => released.TrySetResult();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) != 0)
            {
                Entered.TrySetResult();
                await released.Task.WaitAsync(cancellationToken);
            }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    sealed class BlockedStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
