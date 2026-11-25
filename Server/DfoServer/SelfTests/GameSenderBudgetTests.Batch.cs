using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Network;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GameSenderBudgetTests
{
    static async Task RunBatchAsync()
    {
        await BatchFifoAsync();
        await BatchGuardsAsync();
        await BatchCanceledAdmissionAsync();
        await BatchBoundsAsync();
        await BatchStructuralBudgetAsync();
        await BatchOverflowAsync(byBytes: true);
        await BatchOverflowAsync(byBytes: false);
        foreach (string failure in new[] { "write", "sent", "capture", "scope", "cancel", "owner" })
            await BatchFailureAsync(failure);
        await BatchEdgeFailuresAsync();
        await PublishedAdmissionAsync();
        await Testing.Inventory.InventorySynchronizationBatchTests.RunAsync();
    }

    static GameConnectionSender.BatchFrame BatchFrame(byte value, bool protectedFrame = false) =>
        new(0, 100, new byte[] { value }, "batch_test", protectedFrame);

    static async Task BatchFifoAsync()
    {
        using var owner = new AccountOwners().Acquire("batch-fifo", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput { HoldAt = 2 };
        await using var sender = new GameConnectionSender(owner, stream, stop, 60000, (_, _, _, _, _) => { });
        byte[] last = [3];
        GameConnectionSender.BatchFrame[] frames = [BatchFrame(1), BatchFrame(2, protectedFrame: true), new(0, 100, last, "last")];
        bool admit = true;
        Task<bool> written = sender.SendBatchConfirmedAsync(frames, () => admit, () => true);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        long batchBytes = 3 * 17;
        TestCheck.That(sender.PendingBytes == batchBytes && !written.IsCompleted && stream.Frames.Count == 1,
            "活动批次写过首帧仍保留整批预算，确认不提前完成");
        last[0] = 99;
        frames[2] = BatchFrame(98);
        admit = false;
        int callback = 0, after = 0;
        TestCheck.That(sender.TryPost(0, 101, [4], "after_batch", written: () => callback++, afterWritten: () => after++),
            "活动批次之后的普通callback帧可准入");
        using var healthyOwner = new AccountOwners().Acquire("batch-healthy", () => { });
        using var healthyStop = new CancellationTokenSource();
        using var healthyStream = new MemoryStream();
        await using var healthy = new GameConnectionSender(healthyOwner, healthyStream, healthyStop, 0, (_, _, _, _, _) => { });
        await healthy.Send(0, 102, [5], "healthy").WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(healthyStream.Length == 17 && callback == 0 && after == 0 && sender.PendingBytes == batchBytes + 17,
            "慢批次不阻塞其他账号，后置callback未越过批次");
        stream.Release.TrySetResult();
        TestCheck.That(await written.WaitAsync(TimeSpan.FromSeconds(5)), "批次true只在全部帧写完后返回");
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 4 && callback == 1 && after == 1 && sender.PendingBytes == 0,
            "整批及普通回调各完成一次且归还预算");
        byte[] values = stream.Frames.Select(frame => frame[16]).ToArray();
        TestCheck.Bytes(values, [1, 2, 3, 4], "批次不穿插，锁外冻结后不借用调用者包体或帧数组");
        TestCheck.That(BinaryPrimitives.ReadUInt16LittleEndian(stream.Frames[0].AsSpan(11)) == 60000 &&
            BinaryPrimitives.ReadUInt32LittleEndian(stream.Frames[1].AsSpan(7)) == 1 && stream.Frames[1][15] == 1 &&
            BinaryPrimitives.ReadUInt16LittleEndian(stream.Frames[2].AsSpan(11)) == 60001 &&
            BinaryPrimitives.ReadUInt16LittleEndian(stream.Frames[3].AsSpan(11)) == 60002,
            "Protected帧不消费普通sequence，批次外帧继续原序");
        foreach (var frame in new[] { stream.Frames[0], stream.Frames[2], stream.Frames[3] })
            TestCheck.That(BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(3)) == 17 &&
                BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(7)) == BatchCrc(frame.AsSpan(11)),
                "独立逐位CRC核批次与后置普通帧");
    }

    static uint BatchCrc(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x4DB89129u : crc >> 1;
        }
        return ~crc;
    }

    static async Task BatchGuardsAsync()
    {
        using var owner = new AccountOwners().Acquire("batch-guards", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput { HoldAt = 1 };
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        Task blocker = sender.Send(0, 1, [8], "guard_blocker");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        long before = sender.PendingBytes;
        TestCheck.That(!await sender.SendBatchConfirmedAsync([BatchFrame(1)], () => false, () => true) && sender.PendingBytes == before,
            "严格准入失效零帧零预算，确认false");
        bool scope = true;
        Task<bool> stale = sender.SendBatchConfirmedAsync([BatchFrame(2)], () => true, () => scope);
        int callback = 0;
        Task ordinary = sender.Send(0, 1, [9], "ordinary_skip", () => false);
        sender.Post(0, 1, [9], "ordinary_callback_skip", () => false, () => callback++);
        bool outer = true;
        using (sender.QueuePublication(() => outer))
        {
            Task admitted = sender.SendBatch([BatchFrame(3)], () => true, () => true);
            TestCheck.That(admitted.IsCompletedSuccessfully && !blocker.IsCompleted, "共享批次只等待准入，不等待慢socket");
        }
        scope = false;
        outer = false;
        stream.Release.TrySetResult();
        await Task.WhenAll(blocker, ordinary).WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(!await stale.WaitAsync(TimeSpan.FromSeconds(5)), "泵开始前scope失效整批false");
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 1 && ordinary.IsCompletedSuccessfully && callback == 0 && sender.PendingBytes == 0,
            "批次outer失效不发送；普通Done跳过仍成功且无Written");
    }

    static async Task BatchCanceledAdmissionAsync()
    {
        using var owner = new AccountOwners().Acquire("batch-canceled-admission", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        stop.Cancel();
        await BatchThrowsAsync<IOException>(() => sender.SendBatchConfirmedAsync([BatchFrame(1)], () => true, () => true));
        await BatchThrowsAsync<IOException>(() => sender.SendBatch([BatchFrame(2)], () => true, () => true));
        using (sender.QueuePublication(() => true))
            await BatchThrowsAsync<IOException>(() => sender.SendBatch([BatchFrame(3)], () => true, () => true));
        await BatchThrowsAsync<IOException>(() => sender.SendBatchConfirmedAsync([BatchFrame(4)], () => false, () => false));
        await sender.DisposeAsync();
        TestCheck.That(stream.Frames.Count == 0 && sender.PendingBytes == 0,
            "调用前连接已取消时confirmed、普通和shared批次都失败；不能伪装为scope过时false或成功");
    }

    static async Task BatchBoundsAsync()
    {
        using var owner = new AccountOwners().Acquire("batch-bounds", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        await BatchThrowsAsync<InvalidDataException>(() => sender.SendBatchConfirmedAsync([], () => true, () => true));
        await BatchThrowsAsync<InvalidDataException>(() => sender.SendBatchConfirmedAsync(
            Enumerable.Repeat(BatchFrame(1), 1104).ToArray(), () => true, () => true));
        await BatchThrowsAsync<InvalidDataException>(() => sender.SendBatchConfirmedAsync(
            [BatchFrame(1), new(0, 100, new byte[65521], "oversize")], () => true, () => true));
        await BatchThrowsAsync<InvalidDataException>(() => sender.SendBatchConfirmedAsync(
            [new(2, 100, ReadOnlyMemory<byte>.Empty, "bad_kind")], () => true, () => true));
        TestCheck.That(stream.Frames.Count == 0 && sender.PendingBytes == 0 && !stop.IsCancellationRequested,
            "帧数、单帧长度或Kind无效在准入前整批拒绝，不留前缀");
        TestCheck.That(await sender.SendBatchConfirmedAsync(Enumerable.Repeat(BatchFrame(1), 1103).ToArray(), () => true, () => true)
            .WaitAsync(TimeSpan.FromSeconds(5)) && stream.Frames.Count == 1103 && sender.PendingBytes == 0,
            "1103帧逻辑上限接受，不误按256帧截断");
        var readOnce = new ReadOnceBatch([BatchFrame(2), BatchFrame(3)]);
        TestCheck.That(await sender.SendBatchConfirmedAsync(readOnce, () => true, () => true).WaitAsync(TimeSpan.FromSeconds(5)) &&
            readOnce.CountReads == 1 && readOnce.Reads.All(count => count == 1),
            "调用方集合Count与每项仅读一次，该项验证、计费和冻结使用同一值");
    }

    static async Task BatchStructuralBudgetAsync()
    {
        using var owner = new AccountOwners().Acquire("batch-structural-budget", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        await BatchThrowsAsync<IOException>(() => sender.SendBatchConfirmedAsync(
            Enumerable.Repeat(new GameConnectionSender.BatchFrame(0, 100, new byte[65520], "oversize_batch"), 33).ToArray(), () => true, () => true));
        await sender.DisposeAsync();
        TestCheck.That(stream.Frames.Count == 0 && sender.PendingBytes == 0 && stop.IsCancellationRequested,
            "单个批次自身超过2MiB在准入前整批失败，不依赖已有活动预算");
    }

    static async Task BatchOverflowAsync(bool byBytes)
    {
        using var owner = new AccountOwners().Acquire("batch-overflow-" + byBytes, () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput { HoldAt = 1 };
        int failures = 0;
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { }, failed: (_, _) => failures++);
        Task blocker = sender.Send(0, 1, [1], "overflow_blocker");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var waiting = new List<Task> { blocker };
        if (byBytes)
        {
            // 32×65536恰为2MiB；活动帧也计费，因此本次整批应拒绝。
            await BatchThrowsAsync<IOException>(() => sender.SendBatchConfirmedAsync(
                Enumerable.Repeat(new GameConnectionSender.BatchFrame(0, 100, new byte[65520], "full_budget"), 32).ToArray(), () => true, () => true));
        }
        else
        {
            for (int i = 0; i < 256; i++) waiting.Add(sender.Send(0, 1, [2], "queued"));
            await BatchThrowsAsync<IOException>(() => sender.SendBatchConfirmedAsync([BatchFrame(3), BatchFrame(4)], () => true, () => true));
        }
        foreach (Task task in waiting) await BatchFailedTaskAsync(task);
        await sender.DisposeAsync();
        TestCheck.That(stop.IsCancellationRequested && failures == 1 && stream.Frames.Count == 0 && sender.PendingBytes == 0,
            "容量或字节拒绝无半批，取消活动及所有queued Done，预算最终归零");
    }

    static async Task BatchFailureAsync(string failure)
    {
        var owners = new AccountOwners();
        using var owner = owners.Acquire("batch-failure", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput { HoldAt = 2, FailAt = failure == "write" ? 2 : 0, IgnoreCancellation = failure == "cancel" };
        int reports = 0, sent = 0, captured = 0;
        bool scope = true;
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, _, _, _, _) => { if (++sent == 2 && failure == "sent") throw new IOException("synthetic sent callback"); },
            _ => { if (++captured == 2 && failure == "capture") throw new IOException("synthetic capture callback"); },
            (_, _) => reports++);
        Task<bool> active = sender.SendBatchConfirmedAsync([BatchFrame(1), BatchFrame(2), BatchFrame(3)], () => true, () => scope);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> queued = sender.SendBatchConfirmedAsync([BatchFrame(4)], () => true, () => true);
        Task ordinary = sender.Send(0, 1, [5], "failure_waiter");
        if (failure == "scope") scope = false;
        if (failure == "cancel") stop.Cancel();
        using var replacement = failure == "owner" ? owners.Acquire("batch-failure", () => { }) : null;
        stream.Release.TrySetResult();
        await BatchFailedTaskAsync(active);
        await BatchFailedTaskAsync(queued);
        await BatchFailedTaskAsync(ordinary);
        await sender.DisposeAsync();
        TestCheck.That(stop.IsCancellationRequested && sender.PendingBytes == 0 && stream.Frames.Count is 1 or 2 &&
            stream.Frames.All(frame => frame[16] is 1 or 2) && reports == (failure == "cancel" ? 0 : 1),
            "中途" + failure + "不继续第三帧或后置消息，所有确认终结；在途帧不回滚");
    }

    static async Task BatchEdgeFailuresAsync()
    {
        foreach (int failAt in new[] { 1, 3 })
        {
            using var owner = new AccountOwners().Acquire("batch-edge-" + failAt, () => { });
            using var stop = new CancellationTokenSource();
            using var stream = new BatchOutput { FailAt = failAt };
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
            Task<bool> done = sender.SendBatchConfirmedAsync([BatchFrame(1), BatchFrame(2), BatchFrame(3)], () => true, () => true);
            await BatchFailedTaskAsync(done);
            await sender.DisposeAsync();
            TestCheck.That(stream.Frames.Count == failAt - 1 && sender.PendingBytes == 0,
                "首帧/末帧写失败仍不能确认全批且结清预算：" + failAt);
        }
        using var lastOwner = new AccountOwners().Acquire("batch-last-cancel", () => { });
        using var lastStop = new CancellationTokenSource();
        using var lastStream = new BatchOutput { IgnoreCancellation = true, AfterWrite = _ => lastStop.Cancel() };
        await using var last = new GameConnectionSender(lastOwner, lastStream, lastStop, 0, (_, _, _, _, _) => { });
        Task<bool> canceled = last.SendBatchConfirmedAsync([BatchFrame(1)], () => true, () => true);
        await BatchFailedTaskAsync(canceled);
        TestCheck.That(lastStream.Frames.Count == 1 && canceled.IsCompleted && !canceled.IsCompletedSuccessfully && last.PendingBytes == 0,
            "忽略token的末帧虽已在途写出，Write返回后取消仍不得确认true");
    }

    static async Task BatchFailedTaskAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (task.IsCompleted && error is (IOException or OperationCanceledException or InvalidOperationException))
        {
            TestCheck.That(true, "原Task已故障/取消并在期限内终结");
            return;
        }
        throw new InvalidOperationException("Expected completed batch failure");
    }

    static async Task PublishedAdmissionAsync()
    {
        // 同步观察真实owner竞争与FIFO；不将该调度观测称为旧检查/入队间隙的确定性复现。
        using var owner = new AccountOwners().Acquire("published-admission", () => { });
        using var stop = new CancellationTokenSource();
        using var stream = new BatchOutput { HoldAt = 1 };
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        Task blocker = sender.Send(0, 1, [0], "publication_blocker");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var guardEntered = new ManualResetEventSlim();
        using var releaseGuard = new ManualResetEventSlim();
        var successorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successorObserved = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        int revision = 1;
        Task published = Task.Run(async () =>
        {
            using (sender.QueuePublication(() => true))
                await sender.Send(0, 100, [1], "old_committed", () =>
                {
                    guardEntered.Set();
                    if (!releaseGuard.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("publication guard test");
                    return revision == 1;
                });
        });
        Task newer = Task.CompletedTask;
        Exception? failure = null;
        try
        {
            TestCheck.That(guardEntered.Wait(TimeSpan.FromSeconds(5)), "发布已进入本人owner内receipt守卫");
            newer = Task.Run(async () =>
            {
                try
                {
                    successorStarted.TrySetResult();
                    long pendingAtCommit = owner.Execute(() => { revision = 2; return sender.PendingBytes; });
                    successorObserved.TrySetResult(pendingAtCommit);
                    await sender.SendBatchConfirmedAsync([BatchFrame(2)], () => revision == 2, () => true);
                }
                catch (Exception error)
                {
                    successorObserved.TrySetException(error);
                    throw;
                }
            });
            await successorStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseGuard.Set();
            await published.WaitAsync(TimeSpan.FromSeconds(5));
            // 必须在释放首帧前取得owner内观测；发布完成本身不表示后续提交已读取预算。
            TestCheck.That(await successorObserved.Task.WaitAsync(TimeSpan.FromSeconds(5)) == 34,
                "后续提交取得owner时，旧receipt帧已经原子准入");
        }
        catch (Exception error) { failure = error; }
        finally
        {
            releaseGuard.Set();
            stream.Release.TrySetResult();
            try { await Task.WhenAll(blocker, published, newer).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        TestCheck.Bytes(stream.Frames.Select(frame => frame[16]).ToArray(), [0, 1, 2], "旧已提交帧在新快照之前，合法新revision不吞旧帧");
    }

    static async Task BatchThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) when (error is not TimeoutException) { TestCheck.That(true, "预期批次拒绝或失败：" + typeof(T).Name); return; }
        throw new InvalidOperationException("Expected batch failure: " + typeof(T).Name);
    }

    sealed class ReadOnceBatch(GameConnectionSender.BatchFrame[] frames) : IReadOnlyList<GameConnectionSender.BatchFrame>
    {
        internal int CountReads { get; private set; }
        internal int[] Reads { get; } = new int[frames.Length];
        public int Count => ++CountReads == 1 ? frames.Length : throw new InvalidOperationException("Count read twice");
        public GameConnectionSender.BatchFrame this[int index] => ++Reads[index] == 1 ? frames[index] : throw new InvalidOperationException("Frame read twice");
        public IEnumerator<GameConnectionSender.BatchFrame> GetEnumerator() => ((IEnumerable<GameConnectionSender.BatchFrame>)frames).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal sealed class BatchOutput : MemoryStream
    {
        internal int HoldAt { get; init; }
        internal int FailAt { get; init; }
        internal bool IgnoreCancellation { get; init; }
        internal Action<int>? AfterWrite { get; init; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<byte[]> Frames { get; } = [];
        int writes;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int number = ++writes;
            if (number == HoldAt)
            {
                Entered.TrySetResult();
                if (IgnoreCancellation) await Release.Task;
                else await Release.Task.WaitAsync(cancellationToken);
            }
            if (!IgnoreCancellation) cancellationToken.ThrowIfCancellationRequested();
            if (number == FailAt) throw new IOException("synthetic batch write failure");
            Frames.Add(buffer.ToArray());
            AfterWrite?.Invoke(number);
        }
    }
}
