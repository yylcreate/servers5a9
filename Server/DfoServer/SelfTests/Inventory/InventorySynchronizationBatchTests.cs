using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;

namespace DfoServer.Testing.Inventory;

// 真实Session/Repository/Projection/Sender，合成资源与临时库；预期只用独立字段读取和固定字节。
internal static class InventorySynchronizationBatchTests
{
    internal static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-sync-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            using var owner = new AccountOwners().Acquire("sync-batch", () => { });
            var point = new Location(1, 0, 10, 10);
            var towns = new TownCatalog([], point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var role = repository.Create(owner, new("SyncBatch", point, point));
            // 默认建角后沿原事务一起提交扩展、金币、五容器与详情，避免把内存扩展误当成已落库。
            var commonSlot = new InventorySlot(InventoryListType.AccountCommon, 49);
            role = repository.CommitInventory(owner, role, new(role.Inventory, role.Inventory with
            {
                Gold = 100,
                AvatarExpansion = 315,
                Items = [.. role.Inventory.Items,
                    new(0, new(InventoryListType.Main, 9), new(18400, ItemKind.Equipment, 17) { SortLockFlag = 1, EquipmentLockId = 1 }),
                    new(0, new(InventoryListType.Avatar, 419), new(100, ItemKind.Avatar, 0) { SortLockFlag = 1 })
                        { Avatar = new() { Socket0 = new(8, 17), Color1 = 1, Color2 = 2 } },
                    new(0, new(InventoryListType.Pet, 0), new(200, ItemKind.Creature, 0) { SortLockFlag = 1 })
                        { Creature = new() { Satiety = 90, Mode = 1, Mode1Field0 = 1, Mode1Field1 = 2, Level = 2, Experience = 123, TailFlag = 3 } },
                    new(0, new(InventoryListType.Equipment, 12), new(18401, ItemKind.Equipment, 17) { SortLockFlag = 1, EquipmentLockId = 2 }),
                    new(0, commonSlot, new(300, ItemKind.Material, 9) { SortLockFlag = 1, EquipmentLockId = 3 })
                ]
            }, "sync_batch_fixture"));
            var shared = role.Inventory.Find(commonSlot)!;
            var session = new GameSession(repository, towns, owner);
            session.Select(role.Slot);
            session.MarkReady();
            var loaded = session.Selected!.Inventory;
            TestCheck.That(shared.Uid > 0 && loaded.Find(commonSlot) == shared &&
                loaded.AccountCargo.Revision == role.Inventory.AccountCargo.Revision &&
                role.Inventory.AccountCargo.Revision > 0,
                "公共49槽经建角后真实账号资产事务提交、分配UID及原锁，并由Session选角装载同一共享版本");
            TestCheck.That(loaded.AvatarExpansion == 315 && loaded.Gold == 100 && loaded.Items.Length == 5 &&
                loaded.Items.All(item => item.Uid > 0 && role.Inventory.Find(item.Position) == item) &&
                loaded.Items.Select(item => item.Uid).Distinct().Count() == 5,
                "五容器、真实UID及详情、金币100与时装扩展315均经事务持久化后完整重载");
            var projection = new InventoryProjection(null!, new TownProjection(towns, null!, null, null!), null!);
            await GoldenAsync(owner, session, projection);
            await StaleCaptureAsync(owner, session, projection);
            await AdmittedBeforeCommitAsync(owner, session, projection);
            await LockCompatibilityAsync(owner, session);
            await ScopeInvalidationAsync(owner, session, projection, role.Slot);
            await AvatarBoundsAsync(owner, session, projection);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(root, recursive: true);
        }
    }

    static GameConnectionContext Context(AccountOwners.Lease owner, GameSession session, GameConnectionSender sender,
        Stream stream, CancellationTokenSource stop) => new(new(1, IPAddress.Loopback, stream, stop), owner, session, sender);

    static ushort Opcode(byte[] frame) => BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(1));
    static byte[] Body(byte[] frame) => frame.AsSpan(16).ToArray();

    static uint Gold(byte[] frame, bool full)
    {
        byte[] body = Body(frame);
        int offset = full ? 5 : 3;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(full ? 3 : 1));
        for (int i = 0; i < count; i++, offset += 123)
            if (BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(offset)) == 0)
                return BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(offset + 6));
        throw new InvalidDataException("同步测试缺少真实金币槽");
    }

    static async Task GoldenAsync(AccountOwners.Lease owner, GameSession session, InventoryProjection projection)
    {
        using var stop = new CancellationTokenSource();
        using var stream = new GameSenderBudgetTests.BatchOutput();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        var context = Context(owner, session, sender, stream, stop);
        var snapshot = session.ReadInventoryForSynchronization()!;
        long revision = snapshot.Character.Revision;
        await projection.SynchronizeItemSpaceAsync(context, snapshot).WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 14 && stream.Frames.Take(7).Select(Opcode).SequenceEqual(new ushort[] { 105, 13, 13, 13, 13, 13, 1449 }) &&
            stream.Frames.Take(7).All(frame => frame[0] == 0) && Opcode(stream.Frames[^1]) == 870 && stream.Frames[^1][0] == 1,
            "真实870完整顺序为详情、五容器、克隆、原锁及末尾成功ACK");
        TestCheck.Bytes(Body(stream.Frames[^1]), [1], "870只回原单字节成功体");
        var creature = snapshot.Character.Inventory.Items.Single(item => item.Creature is not null);
        byte[] details = Body(stream.Frames[0]);
        TestCheck.That(details.Length == 19 && details[0] == 1 && BinaryPrimitives.ReadInt32LittleEndian(details.AsSpan(1)) == creature.Uid &&
            details[5] == 90 && details[6] == 1 && BinaryPrimitives.ReadInt32LittleEndian(details.AsSpan(7)) == 123 &&
            details[11] == 1 && details[12] == 2 && details[13] == 2 && BinaryPrimitives.ReadInt32LittleEndian(details.AsSpan(14)) == 0 && details[18] == 3,
            "独立解析宠物真实UID、mode1字段和完整尾部");
        TestCheck.That(Gold(stream.Frames[1], full: true) == 100, "Main全量来自已提交金币100");
        byte[] avatar = Body(stream.Frames[2]);
        TestCheck.That(avatar.Length == 170 && avatar[0] == 1 && BinaryPrimitives.ReadUInt16LittleEndian(avatar.AsSpan(1)) == 315 &&
            BinaryPrimitives.ReadUInt16LittleEndian(avatar.AsSpan(3)) == 1 && BinaryPrimitives.ReadInt16LittleEndian(avatar.AsSpan(5)) == 419 &&
            BinaryPrimitives.ReadInt32LittleEndian(avatar.AsSpan(7)) == 100 && BinaryPrimitives.ReadInt32LittleEndian(avatar.AsSpan(128)) == 30 &&
            BinaryPrimitives.ReadUInt16LittleEndian(avatar.AsSpan(132)) == 8 && BinaryPrimitives.ReadInt32LittleEndian(avatar.AsSpan(134)) == 17 &&
            BinaryPrimitives.ReadInt32LittleEndian(avatar.AsSpan(162)) == 4 && BinaryPrimitives.ReadUInt16LittleEndian(avatar.AsSpan(166)) == 1 &&
            BinaryPrimitives.ReadUInt16LittleEndian(avatar.AsSpan(168)) == 2,
            "合法slot419保留165B时装核心、RAW30/RAW4与染色，不按397截断槽号");
        byte[] equipment = Body(stream.Frames[4]);
        TestCheck.That(equipment.Length == 126 && equipment[0] == 3 && BinaryPrimitives.ReadUInt16LittleEndian(equipment.AsSpan(1)) == 1 &&
            BinaryPrimitives.ReadInt16LittleEndian(equipment.AsSpan(3)) == 12 && equipment[3 + 95] == 0 && equipment[3 + 96] == 2,
            "Equipment无扩展头，蓝锁隐藏但安全锁保留");
        byte[] common = Body(stream.Frames[5]);
        TestCheck.That(common.Length == 126 && common[0] == 45 && BinaryPrimitives.ReadInt16LittleEndian(common.AsSpan(3)) == 49 &&
            BinaryPrimitives.ReadInt32LittleEndian(common.AsSpan(5)) == 300 && BinaryPrimitives.ReadInt32LittleEndian(common.AsSpan(9)) == 9,
            "公共容器保留真实49槽与绝对数量");
        byte[] clones = Body(stream.Frames[6]);
        TestCheck.That(clones.Length == 34 && clones[0] == 11 && Enumerable.Range(0, 11).All(i =>
            clones[1 + i * 3] == i && BinaryPrimitives.ReadUInt16LittleEndian(clones.AsSpan(2 + i * 3)) == 0),
            "克隆来源11条独立读取且全部完整消费");
        var locks = stream.Frames.Skip(7).Take(5).ToArray();
        TestCheck.That(locks.All(frame => frame[0] == 1 && Body(frame).Length == 4 && Body(frame)[0] == 1) &&
            locks.Count(frame => Opcode(frame) == 713) == 4 && locks.Count(frame => Opcode(frame) == 714) == 1 &&
            locks.Where(frame => Opcode(frame) == 714).All(frame => Body(frame).SequenceEqual(new byte[] { 1, 3, 12, 0 })),
            "排序锁逐实例恢复，Equipment独立使用SortUnlock ACK");
        byte[] locked = Body(stream.Frames[^2]);
        TestCheck.That(Opcode(stream.Frames[^2]) == 251 && locked.Length == 14 && BinaryPrimitives.ReadUInt16LittleEndian(locked) == 3 &&
            Enumerable.Range(0, 3).All(i => locked[5 + 4 * i] == 1), "安全锁一次聚合，三条状态无剩余时间字段");
        TestCheck.That(session.Selected!.Revision == revision && ReferenceEquals(session.Selected, snapshot.Character) && sender.PendingBytes == 0,
            "870只读重放不写revision或替换已安装快照");
    }

    static InventoryResult CommitGold(GameSession session, uint gold) => session.MutateInventory(character =>
        new(true, 0, new(character.Inventory, character.Inventory with { Gold = gold }, "sync_batch_test")));

    static async Task StaleCaptureAsync(AccountOwners.Lease owner, GameSession session, InventoryProjection projection)
    {
        using var stop = new CancellationTokenSource();
        using var stream = new GameSenderBudgetTests.BatchOutput();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        var context = Context(owner, session, sender, stream, stop);
        var stale = session.ReadInventoryForSynchronization()!;
        var committed = CommitGold(session, 200);
        TestCheck.That(committed.Accepted && committed.Receipt is not null, "先捕获后真实提交新库存");
        using (sender.QueuePublication(() => true)) await projection.RefreshAsync(context, committed, refreshEquipment: false);
        await projection.SynchronizeItemSpaceAsync(context, stale);
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 1 && Opcode(stream.Frames[0]) == 14 && Gold(stream.Frames[0], full: false) == 200,
            "确定性捕获→新提交发布→旧同步拒绝：旧870零帧，不把快照反向排到新delta后");
    }

    static async Task AdmittedBeforeCommitAsync(AccountOwners.Lease owner, GameSession session, InventoryProjection projection)
    {
        using var stop = new CancellationTokenSource();
        using var stream = new GameSenderBudgetTests.BatchOutput { HoldAt = 2 };
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        var context = Context(owner, session, sender, stream, stop);
        var snapshot = session.ReadInventoryForSynchronization()!;
        Task synchronizing = projection.SynchronizeItemSpaceAsync(context, snapshot);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var committed = CommitGold(session, 300);
        TestCheck.That(committed.Accepted && !session.CanPublishInventory(snapshot) && session.CanContinueInventorySynchronization(snapshot),
            "同scope新revision使严格receipt失效，但已准入批次的scope仍有效");
        using (sender.QueuePublication(() => true)) await projection.RefreshAsync(context, committed, refreshEquipment: false);
        stream.Release.TrySetResult();
        await synchronizing.WaitAsync(TimeSpan.FromSeconds(5));
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        TestCheck.That(stream.Frames.Count == 15 && Gold(stream.Frames[1], full: true) == 200 && Opcode(stream.Frames[^2]) == 870 &&
            Opcode(stream.Frames[^1]) == 14 && Gold(stream.Frames[^1], full: false) == 300,
            "确定性反向时序：已开始旧完整快照及末尾ACK先写完，再写新提交绝对金币");
    }

    static async Task LockCompatibilityAsync(AccountOwners.Lease owner, GameSession session)
    {
        using var stop = new CancellationTokenSource();
        using var stream = new GameSenderBudgetTests.BatchOutput();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        var context = Context(owner, session, sender, stream, stop);
        var before = new InventorySnapshot([new(10, new(InventoryListType.Main, 9), new(18400, ItemKind.Equipment, 1)
            { SortLockFlag = 1, EquipmentLockId = 7 })]);
        var current = new InventorySnapshot([
            new(11, new(InventoryListType.Main, 9), new(18401, ItemKind.Equipment, 1)),
            new(10, new(InventoryListType.Main, 10), new(18400, ItemKind.Equipment, 1))]);
        await InventoryProjection.RestoreLocksAsync(context, current,
            [new(InventoryListType.Main, 9), new(InventoryListType.Main, 10), new(InventoryListType.Main, 9)], before);
        TestCheck.That(stream.Frames.Select(Opcode).SequenceEqual(new ushort[] { 714, 252, 714 }),
            "共享锁规划保留旧槽安全锁清除及同UID前槽排序锁分支，重复槽仍去重");
        TestCheck.Bytes(Body(stream.Frames[0]), [1, 0, 9, 0], "旧槽排序解锁原字节");
        TestCheck.Bytes(Body(stream.Frames[1]), [0, 9, 0], "旧槽安全解锁原字节");
        TestCheck.Bytes(Body(stream.Frames[2]), [1, 0, 10, 0], "同UID移动后排序解锁原字节");
    }

    static async Task ScopeInvalidationAsync(AccountOwners.Lease owner, GameSession session, InventoryProjection projection, ushort slot)
    {
        var snapshot = session.ReadInventoryForSynchronization()!;
        // 仅给真实Session的predicate提供负输入，不把构造的回执用于发布或冒充提交。
        var wrongEpoch = new InventoryCommitReceipt(snapshot.Character, snapshot.Generation, snapshot.SelectionEpoch + 1)
            { Phase = snapshot.Phase, DungeonIdentity = snapshot.DungeonIdentity };
        var wrongPhase = new InventoryCommitReceipt(snapshot.Character, snapshot.Generation, snapshot.SelectionEpoch)
            { Phase = SessionPhase.MapSelect, DungeonIdentity = snapshot.DungeonIdentity };
        var wrongRun = new InventoryCommitReceipt(snapshot.Character, snapshot.Generation, snapshot.SelectionEpoch)
            { Phase = snapshot.Phase, DungeonIdentity = new(snapshot.Character.Id, 1, 1, Guid.NewGuid(), 1) };
        TestCheck.That(session.CanContinueInventorySynchronization(snapshot) &&
            !session.CanContinueInventorySynchronization(wrongEpoch) && !session.CanContinueInventorySynchronization(wrongPhase) &&
            !session.CanContinueInventorySynchronization(wrongRun),
            "真实Session predicate分别拒绝不同epoch、phase和run的负输入");
        using var stop = new CancellationTokenSource();
        using var stream = new GameSenderBudgetTests.BatchOutput { HoldAt = 2 };
        await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
        Task synchronizing = projection.SynchronizeItemSpaceAsync(Context(owner, session, sender, stream, stop), snapshot);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.ReturnToRoster();
        TestCheck.That(!session.CanContinueInventorySynchronization(snapshot), "真实退选角使旧scope失效");
        session.Select(slot);
        session.MarkReady();
        TestCheck.That(session.Selected!.Id == snapshot.Character.Id && session.SelectionEpoch != snapshot.SelectionEpoch &&
            !session.CanContinueInventorySynchronization(snapshot), "同角色重新选角也不能复活旧批次");
        stream.Release.TrySetResult();
        bool failed = false;
        try { await synchronizing.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (InvalidOperationException) when (synchronizing.IsCompleted) { failed = true; }
        await sender.DisposeAsync();
        TestCheck.That(failed && stop.IsCancellationRequested && sender.PendingBytes == 0 && stream.Frames.Count == 2 &&
            stream.Frames.All(frame => Opcode(frame) != 870),
            "真实换角发生于在途第二帧：该帧不可回滚，后续帧与末尾870不再发起");
    }

    static async Task AvatarBoundsAsync(AccountOwners.Lease owner, GameSession session, InventoryProjection projection)
    {
        foreach (int count in new[] { 397, 398, 420, 1 })
        {
            var items = Enumerable.Range(0, count).Select(i => new InventoryItem(0,
                new(InventoryListType.Avatar, checked((short)(count == 1 ? 419 : i))), new(100, ItemKind.Avatar, 0)) { Avatar = new() }).ToImmutableArray();
            var result = session.MutateInventory(character => new(true, 0,
                new(character.Inventory, character.Inventory with { AvatarExpansion = 315, Items = items }, "sync_avatar_bound")));
            TestCheck.That(result.Accepted && result.Receipt is not null, "模型仍允许最大扩展及真实装扮实例集合：" + count);
            session.Selected!.Inventory.Validate();
            using var stop = new CancellationTokenSource();
            using var stream = new GameSenderBudgetTests.BatchOutput();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, _) => { });
            var context = Context(owner, session, sender, stream, stop);
            if (count is 398 or 420)
            {
                bool rejected = false;
                try { await projection.SynchronizeItemSpaceAsync(context, result.Receipt!); }
                catch (InvalidDataException) { rejected = true; }
                TestCheck.That(rejected && stream.Frames.Count == 0 && sender.PendingBytes == 0 && !stop.IsCancellationRequested,
                    "原65520单帧缺口整批准入前拒绝且零半批，不改模型或假装分页：" + count);
            }
            else
            {
                await projection.SynchronizeItemSpaceAsync(context, result.Receipt!).WaitAsync(TimeSpan.FromSeconds(5));
                byte[] avatar = Body(stream.Frames[2]);
                TestCheck.That(stream.Frames.Count == 8 && avatar.Length == 5 + count * 165 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(avatar.AsSpan(3)) == count &&
                    (count != 1 || BinaryPrimitives.ReadInt16LittleEndian(avatar.AsSpan(5)) == 419),
                    "397条可编码及单件slot419均保持完整原包：" + count);
            }
        }
    }
}
