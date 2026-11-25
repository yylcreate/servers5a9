using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 合成资源、真实SQLite与owner接管，确定性截住生产Task.Yield；不声称TCP连接全流程。
internal static class LukePhaseExitOwnerTests
{
    internal static async Task RunCoreAsync()
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "s5a9-phase-exit-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        bool passed = false;
        try
        {
            await QueuedTownReturnAsync(reselect: false);
            await QueuedTownReturnAsync(reselect: true);
            foreach (bool takeover in new[] { false, true })
            {
                using var stop = new CancellationTokenSource();
                var owners = new AccountOwners();
                using var owner = owners.Acquire("phase-exit", () => stop.Cancel());
                AccountOwners.Lease? replacement = null;
                var point = new Location(1, 0, 10, 10);
                var map = new TownMap("synthetic/exit.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
                var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) },
                    point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
                var repository = new CharacterRepository(Path.Combine(root, takeover ? "takeover.db" : "current.db"));
                repository.Create(owner, new("ExitOwner", point, point) { Level = 90, CompletedQuests = [2903, 4872] });
                var session = new GameSession(repository, towns, owner, entry: new(new(2, 20), 32, "[raid]"));
                session.Select(0); session.MarkReady();
                var actor = session.CaptureRaidActor(new RaidRegistry())!;
                That(actor is { IsCurrent: true }, "原角色经真实选角就绪取得actor");
                var clock = new LukeRaidClockTests.Clock();
                var battle = new AntonRaidBattle(AntonRaidBattleTests.Script(10, 20), kind: RaidKind.Luke,
                    clock: clock, phaseTimeout: new("fixture/phase-exit-seconds", [1, 1]));
                var policies = Enumerable.Range(0, 2).Select(phase => new RaidPhaseRewardPolicy("fixture/exit",
                    [new(0, 0, [new(100, 1)], [])], new(0, (byte)phase, 1, 0, 0, 0))).ToImmutableArray();
                That(session.AttachRaidCombat(actor!, battle, policies), "隔离绑定真实Battle，不伪造过期字段");
                await using var clocks = new LukeRaidClocks(clock, repository, (_, error) => throw error);
                using var timer = clocks.Reserve(battle)!;
                timer.Activate(); clock.Advance(1);
                That(battle.View.PhaseExpired && ReferenceEquals(session.CurrentRaidBattle(actor!), battle), "实际阶段时钟生成原实例到期view");
                string stored = JsonSerializer.Serialize(repository.LoadCharacter(owner, 0));
                using var stream = new MemoryStream();
                await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
                var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), owner, session, sender);
                using var log = new ServerLog(Path.Combine(root, takeover ? "takeover-log" : "current-log"));
                var town = new TownProjection(towns, new CharacterStatComputer(new CharacterCatalog([])), null,
                    new EpicPieceCatalog("[piece list]\n9001 9002\n[/piece list]"));
                var projection = new LukePhaseExitProjection(context, new PartyDungeonService(new PartyService(repository), repository), town, log, repository);
                try
                {
                    var held = new HeldPostContext();
                    var previous = SynchronizationContext.Current;
                    try { SynchronizationContext.SetSynchronizationContext(held); projection.Notice(battle.View, actor!); }
                    finally { SynchronizationContext.SetSynchronizationContext(previous); }
                    That(held.Count == 1 && !projection.Completion.IsCompleted, "确定截住生产Yield而非sleep竞争");
                    if (takeover)
                    {
                        That(owners.TryAcquire(owner.Account, () => { }, DuplicateLoginPolicy.ReplaceExisting, out replacement, out _), "合法账号接管");
                        That(!owner.IsCurrent && replacement!.IsCurrent && stop.IsCancellationRequested, "真实旧连接回调取消且新owner成立");
                    }
                    held.Release();
                    await projection.Completion.WaitAsync(TimeSpan.FromSeconds(3));
                    await projection.DisposeAsync();
                    That(stream.Length == 0 && JsonSerializer.Serialize(repository.LoadCharacter(replacement ?? owner, 0)) == stored,
                        "到期候战无Run或接管取消不发包、不修改角色资产");
                    That((replacement ?? owner).IsCurrent, "退出投影不能释放当前owner");
                }
                finally
                {
                    try { await projection.DisposeAsync(); }
                    finally { try { session.End(); } finally { replacement?.Dispose(); } }
                }
            }
            passed = true;
        }
        finally { if (passed) TestFiles.DeleteDirectory(root, true); else Console.WriteLine("FAIL fixture: " + root); }
        Console.WriteLine($"PASS {Count - before} 阶段退场owner接管与取消断言");
    }

    internal static async Task QueuedTownReturnAsync(bool reselect)
    {
        await QueuedTownReturnForKindAsync(reselect, RaidKind.Luke);
        await QueuedTownReturnForKindAsync(reselect, RaidKind.Anton);
    }

    static async Task QueuedTownReturnForKindAsync(bool reselect, RaidKind kind)
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-queued-town-return-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        bool passed = false;
        try
        {
            using var stop = new CancellationTokenSource();
            var owners = new AccountOwners();
            using var owner = owners.Acquire("queued-return", () => stop.Cancel());
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("synthetic/queued-return.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) },
                point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var repository = new CharacterRepository(Path.Combine(root, "return.db"));
            repository.Create(owner, new("QueuedReturn", point, point) { Level = 90, CompletedQuests = [2903, 4872] });
            var session = new GameSession(repository, towns, owner, entry: new(new(2, 20), 32, "[raid]"));
            session.Select(0); session.MarkReady();
            var actor = session.CaptureRaidActor(new RaidRegistry())!;
            var battle = new AntonRaidBattle(AntonRaidBattleTests.Script(10, 20), kind: kind);
            var policies = Enumerable.Range(0, 2).Select(phase => new RaidPhaseRewardPolicy("fixture/queued-return",
                [new(0, 0, [new(100, 1)], [])], new(0, (byte)phase, 1, 0, 0, 0))).ToImmutableArray();
            That(session.AttachRaidCombat(actor, battle, policies), "原会话安装真实攻坚绑定");
            if (kind == RaidKind.Anton)
            {
                var identity = new DungeonRunIdentity(session.Selected!.Id, 0, 1, Guid.NewGuid(), 1);
                var clear = new DungeonClearFact(identity, 10, [Guid.NewGuid()])
                { ClearMap = new DfoServer.GameWorld.Dungeons.DungeonMap("boss", new(0, 0), 77, "synthetic/return-boss.map") };
                That(battle.BindDungeon(identity, 10) && battle.CompleteDungeon(clear) is not null &&
                    battle.View.State == AntonRaidBattleState.Reward, "真实清图进入奖励阶段以覆盖24写后状态投递");
            }
            var receipt = new DfoServer.Game.Town.TownTravelReceipt(session.Selected!, owner.Generation, session.SelectionEpoch);
            var sent = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var stream = new HeldOutput();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, action) => sent.Enqueue(action));
            var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), owner, session, sender);
            var town = new TownProjection(towns, new CharacterStatComputer(new CharacterCatalog([])), null,
                new EpicPieceCatalog("[piece list]\n9001 9002\n[/piece list]"));
            var first = sender.Send(1, 0, [], "held");
            await stream.Started.WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                using (sender.QueuePublication(() => actor.IsCurrent))
                    await town.ReturnFromFormalDungeonAsync(context, receipt, "queued_raid_return");
                That(!sent.Contains("queued_raid_return"), "确定截住发送泵而非sleep竞争");
                if (reselect)
                {
                    session.ReturnToRoster(); session.Select(0); session.MarkReady();
                }
                else
                {
                    That(session.Move(new(11, 10, 0, 0, 0, 0)), "返城入队后同选角合法城镇移动提交");
                    That(!ReferenceEquals(session.Selected, receipt.Character), "真实位置写库替换角色快照");
                }
            }
            finally { stream.Release(); }
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));
            // 24写后追加的状态可能排在第一道barrier后，再等一道验证真正写帧顺序。
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));
            That(!stop.IsCancellationRequested, "合法后续移动或换角不能使旧返城包抛异常掉线");
            That(sent.Contains("queued_raid_return") != reselect, "同选角返城保留，新选角旧返城丢弃");
            if (kind == RaidKind.Anton && !reselect)
            {
                var order = sent.ToArray();
                That(Array.IndexOf(order, "raid_return_state") > Array.IndexOf(order, "queued_raid_return"),
                    "角色快照更新后仍在24真正写完之后投递攻坚奖励状态");
            }
            if (reselect) That(!sent.Contains("raid_return_state"), "旧返城写后回调不污染新选角状态");
            That(repository.LoadCharacter(owner, 0).Position == session.Selected!.Position, "发送投影不回写旧位置或重复提交");
            if (!reselect)
            {
                bool rejected = false;
                try { await town.ReturnFromFormalDungeonAsync(context, receipt, "stale_return_not_admitted"); }
                catch (InvalidOperationException error) when (error.Message == "Town travel snapshot changed before publication") { rejected = true; }
                That(rejected && !sent.Contains("stale_return_not_admitted"), "尚未入队的过期完整回执仍严格拒绝");
            }
            session.End();
            passed = true;
        }
        finally { if (passed) TestFiles.DeleteDirectory(root, true); else Console.WriteLine("FAIL fixture: " + root); }
    }

    sealed class HeldOutput : MemoryStream
    {
        readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Started => started.Task;
        internal void Release() => release.TrySetResult();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    sealed class HeldPostContext : SynchronizationContext
    {
        readonly Queue<(SendOrPostCallback Callback, object? State)> callbacks = new();
        internal int Count => callbacks.Count;
        public override void Post(SendOrPostCallback callback, object? state) => callbacks.Enqueue((callback, state));
        internal void Release() { var item = callbacks.Dequeue(); item.Callback(item.State); }
    }
}
