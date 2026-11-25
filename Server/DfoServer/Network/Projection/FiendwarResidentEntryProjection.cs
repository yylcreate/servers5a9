using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

// 本连接单执行器、单待办；消费原Battle已提交的驻留遇敌，不新增兵线时钟或移动请求。
internal sealed class FiendwarResidentEntryProjection(GameConnectionContext context, FiendwarDungeonService encounters,
    Func<FiendwarResidentEncounter, Task<FiendwarEntryPreparation?>> prepare,
    Func<FiendwarEntryPreparation, Task> publish, Action<Exception>? failed = null) : IAsyncDisposable
{
    readonly object gate = new();
    readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
    FiendwarResidentEncounter? requested, executing, accepted, rejected;
    CancellationTokenSource? attemptStop;
    Task pending = Task.CompletedTask;
    bool running, disposed;
    internal Task Completion { get { lock (gate) return pending; } }

    internal void Notice(AntonRaidBattleView view, RaidActor actor)
    {
        if (!ReferenceEquals(actor.Session, context.Session) || !actor.IsCurrent) return;
        FiendwarResidentEncounter? active;
        lock (gate) { if (disposed) return; active = executing; }
        bool invalid = active is not null && (!active.Coordinator.IsCurrent ||
            context.Session.CurrentRaidBattle(active.Coordinator) != active.Battle ||
            active.Members.Members.Any(member => !member.Actor.IsCurrent) ||
            !active.Battle.IsFiendwarTargetCurrent(active.Target, active.Target.Dungeon, active.Target.MazeOrdinal));
        var candidate = encounters.CaptureResidentEncounter(context.Session, view);
        lock (gate)
        {
            if (disposed) return;
            if (ReferenceEquals(active, executing) && invalid) attemptStop?.Cancel();
            if (candidate is null || accepted?.SameAttempt(candidate) == true || rejected?.SameAttempt(candidate) == true ||
                executing?.SameRequest(candidate) == true || requested?.SameRequest(candidate) == true) return;
            requested = candidate;
            if (executing is not null) attemptStop?.Cancel();
            if (!running) { running = true; pending = DrainAsync(); }
        }
    }

    async Task DrainAsync()
    {
        // Battle/owner同步通知不能在原调用栈等待本人命令门禁。
        await Task.Yield();
        bool released = false;
        try
        {
            while (true)
            {
                FiendwarResidentEncounter request;
                lock (gate)
                {
                    if (disposed || requested is null) { running = false; released = true; return; }
                    request = requested; requested = null; executing = request;
                }
                try { await EnterAsync(request); }
                finally { lock (gate) executing = null; }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (InvalidOperationException) when (!context.Owner.IsCurrent) { }
        catch (Exception error)
        {
            try { failed?.Invoke(error); }
            finally { context.Disconnect(); }
        }
        finally { if (!released) lock (gate) { running = false; requested = null; } }
    }

    async Task EnterAsync(FiendwarResidentEncounter request)
    {
        var remaining = request.Deadline - request.Battle.FiendwarNow;
        if (remaining <= TimeSpan.Zero) return;
        using var deadline = new CancellationTokenSource(remaining, context.Session.FiendwarKeyTimeProvider);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, deadline.Token);
        lock (gate) { if (disposed) return; attemptStop = attempt; }
        try
        {
            while (true)
            {
                SemaphoreSlim? busy;
                FiendwarEntryPreparation? prepared = null;
                using (var dispatch = await DispatchGateScope.EnterAsync(context, attempt.Token))
                {
                    context.DispatchGates = dispatch;
                    if (!encounters.CanResumeResidentEncounter(request)) return;
                    using var peers = RaidStartCommands.TryEnter(request.Members, context.Session, out busy);
                    if (peers is not null)
                    {
                        if (!encounters.CanResumeResidentEncounter(request)) return;
                        prepared = await prepare(request);
                        if (prepared is null) lock (gate) rejected = request;
                    }
                }
                if (busy is not null)
                {
                    // 不持本人、共享队伍或任何成员门禁等忙成员；真实解除后按原锁序复验，无需下一次tick。
                    await busy.WaitAsync(attempt.Token);
                    busy.Release();
                    continue;
                }
                if (prepared is not null)
                {
                    await publish(prepared).WaitAsync(stop.Token);
                    lock (gate) accepted = request;
                }
                return;
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        finally { lock (gate) attemptStop = null; }
    }

    public async ValueTask DisposeAsync()
    {
        Task task; bool cancel;
        lock (gate) { cancel = !disposed; disposed = true; requested = null; task = pending; }
        try { if (cancel) await stop.CancelAsync(); await task; }
        finally { if (cancel) stop.Dispose(); }
    }
}
