using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class PartyDungeonProjection
{
    // 先提交原分队退场，再确认请求；退出者发送失败也必须通知幸存成员。
    public static Task<CommandResult> DepartAsync(GameConnectionContext context,
        PartyDungeonService? dungeons, PartyService? parties, Func<Task> acknowledge) =>
        DepartAsync(context.Session, dungeons, parties, acknowledge);

    internal static async Task<CommandResult> DepartAsync(GameSession session,
        PartyDungeonService? dungeons, PartyService? parties, Func<Task> acknowledge)
    {
        var departure = dungeons?.Depart(session, preserveSolo: true);
        if (departure is null || departure.Error != 0) return CommandResult.Unhandled;
        try { await acknowledge(); }
        finally
        {
            await PublishAsync(departure.DungeonNotices.Where(n => n.Kind != PartyDungeonNoticeKind.Departure));
            (parties ?? throw new InvalidOperationException("组队副本缺少队伍服务")).Publish(departure.PartyNotices);
            await PublishAsync(departure.DungeonNotices.Where(n => n.Kind == PartyDungeonNoticeKind.Departure));
        }
        return CommandResult.Handled;
    }

    sealed class Gates(List<SemaphoreSlim> held) : IDisposable
    {
        public void Dispose()
        {
            for (int i = held.Count - 1; i >= 0; i--) held[i].Release();
        }
    }

    public static async Task<IDisposable> AcquirePeersAsync(GameConnectionContext caller, PartyMember[] members, CancellationToken? stop = null,
        Func<SemaphoreSlim, bool>? holdsCommandGate = null)
    {
        var held = new List<SemaphoreSlim>();
        try
        {
            foreach (var member in members.OrderBy(m => m.Actor.Character.Id))
            {
                if (ReferenceEquals(member.Actor.Session, caller.Session)) continue;
                var gate = member.Actor.Session.CommandGate;
                if (holdsCommandGate?.Invoke(gate) == true) continue;
                await gate.WaitAsync(stop ?? caller.Stop);
                held.Add(gate);
            }
            return new Gates(held);
        }
        catch
        {
            new Gates(held).Dispose();
            throw;
        }
    }

    public static async Task PublishAsync(IEnumerable<PartyDungeonNotice> notices)
    {
        var batch = notices.ToArray();
        static bool IsCompletedWar(PartyDungeonNotice notice) =>
            notice.Kind == PartyDungeonNoticeKind.EvildomWarUpdated && notice.WarView is { Completed: true };
        if (batch.Any(IsCompletedWar) && batch.Any(notice => !IsCompletedWar(notice)))
        {
            var preceding = batch.Where(notice => !IsCompletedWar(notice)).ToArray();
            var completedWar = batch.Where(IsCompletedWar).ToArray();
            await PublishBatchAsync(preceding);
            PrepareEvildomWarRewards(completedWar);
            await PublishBatchAsync(completedWar);
        }
        else
        {
            PrepareEvildomWarRewards(batch);
            await PublishBatchAsync(batch);
        }
        // 全员31发布完成后再计算共享资格，避免先完成者把仍在发送中的队友误判为不能再挑战。
        await Task.WhenAll(batch.Where(n => n.Kind is PartyDungeonNoticeKind.Death or PartyDungeonNoticeKind.Loaded or PartyDungeonNoticeKind.Move &&
                n.Scene?.Entry.IsCosmo == true && n.Recipient.Actor.Session.FormalDungeonResultFocus() is not null)
            .Select(n => PublishOneAsync(n with { Kind = PartyDungeonNoticeKind.RetryEligibility })));
        // 原死亡与战场通知全部完成后才消费称号；不能换掉仍被前序投影引用的角色快照。
        await Task.WhenAll(batch.Where(n => n.Kind is PartyDungeonNoticeKind.Death or PartyDungeonNoticeKind.RaidBattleSync &&
                n.Recipient.Actor.Session.RaidCombatKind() == Game.Raids.RaidKind.Fiendwar)
            .GroupBy(n => n.Recipient.Actor.Session).Select(group => PublishOneAsync(group.Last() with { Kind = PartyDungeonNoticeKind.FiendwarTitles })));
        foreach (var instance in batch.Where(n => n.Kind == PartyDungeonNoticeKind.MemberLeft)
            .Select(n => n.Recipient.Actor.Session.PartyDungeon).OfType<PartyDungeonInstance>().Distinct())
            await TryReleaseSettlementAsync(instance);

        static Task PublishBatchAsync(PartyDungeonNotice[] items) =>
            // 同一连接按事实顺序发送，尤其退场时须先迁移主机再释放加载；不同连接仍并行。
            Task.WhenAll(items.GroupBy(n => n.Recipient.Actor.Session).Select(async notices =>
            {
                foreach (var notice in notices) await PublishOneAsync(notice);
            }));
    }

    // 调用方持有原队伍命令门禁；没有收齐报告时直接返回，不锁住任何成员等下一条包。
    internal static async Task TryReleaseSettlementAsync(PartyDungeonInstance instance)
    {
        var pending = instance.ReadReadySettlement();
        if (pending.Length == 0) return;
        foreach (var work in pending)
        {
            if (work.Result is not null) continue;
            if (!work.Member.IsCurrent() || !ReferenceEquals(work.Member.Actor.Session.PartyDungeon, instance)) return;
            var prepare = work.Member.Actor.Session.PartyResultPreparing ??
                throw new InvalidOperationException("组队成员缺少原结算入口");
            // 每次只走本人的原事务；一个成员失败时不重做此前成员的已提交回执。
            if (!instance.RecordSettlementCommit(work, await prepare(work.Report))) return;
        }
        var ready = instance.ReleaseSettlement();
        if (ready.Length == 0) return;
        var initial = new DungeonCardView?[8];
        var partyRecords = new Dictionary<ushort, DungeonPlayResultMember>(ready.Length);
        foreach (var work in ready)
        {
            initial[work.Member.Slot] = new(null, false, null)
                { Slot = work.Member.Slot, Free = work.Result!.Card, BlackDiamond = work.Result.BlackDiamond };
            var receipt = work.Result.Receipt!;
            var presentation = work.Result.Presentation!;
            partyRecords[receipt.Character.Id] = new(receipt.Character.Id, presentation.BestClearTimeMilliseconds, presentation.IsNewRecord);
        }
        var followUps = new List<Action>(ready.Length);
        foreach (var work in ready)
        {
            if (!work.Member.IsCurrent()) continue;
            var publish = work.Member.Actor.Session.PartyResultPublishing ??
                throw new InvalidOperationException("组队成员缺少原结算投影");
            try { followUps.Add(await publish(work.Result!, initial, partyRecords)); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
            {
                work.Member.Actor.Session.Disconnect();
            }
        }
        // 公会刷新可能替换队友的角色快照，必须在全员的原回执入队后再发布。
        foreach (var followUp in followUps) followUp();
    }

    static void PrepareEvildomWarRewards(PartyDungeonNotice[] batch)
    {
        var completed = batch.Select((notice, index) => (Notice: notice, Index: index))
            .Where(row => row.Notice.Kind == PartyDungeonNoticeKind.EvildomWarUpdated && row.Notice.WarView is { Completed: true })
            .GroupBy(row => (row.Notice.WarView!.BattleId, row.Notice.WarView.Revision));
        foreach (var group in completed)
        {
            var source = group.First().Notice;
            var view = source.WarView!;
            if (source.Members.Length is < 1 or > 4 || source.Members.Any(member => member.Slot >= 4) ||
                source.Members.Select(member => member.Slot).Distinct().Count() != source.Members.Length ||
                source.Members.Select(member => member.Actor.Character.Id).Distinct().Count() != source.Members.Length ||
                group.Any(row => !row.Notice.Members.SequenceEqual(source.Members)))
                throw new InvalidOperationException("魔界奖励通知的原成员表不一致");
            var rewards = ImmutableArray.CreateBuilder<EvildomWarPartyReward>();
            // 先在发送队列外逐人提交一次，再向所有接收者投影同一个表；不持本人owner扩取队友锁。
            foreach (var member in source.Members.OrderBy(member => member.Slot))
            {
                if (!member.Actor.IsCurrent()) continue;
                var recipient = group.FirstOrDefault(row => row.Notice.Recipient == member).Notice;
                if (recipient is null || member.Actor.Session.EvildomWarRewardPreparing is not { } prepare)
                    throw new InvalidOperationException("魔界奖励缺少原成员的提交入口");
                EvildomWarRewardReceipt? receipt;
                try { receipt = prepare(view); }
                catch (InvalidOperationException) when (!member.Actor.Owner.IsCurrent) { continue; }
                if (receipt is null) continue;
                var reward = new EvildomWarPartyReward(member, receipt);
                if (!reward.IsFrom(view))
                    throw new InvalidOperationException("魔界奖励不是原完成成员的已提交结果");
                rewards.Add(reward);
            }
            var table = rewards.ToImmutable();
            foreach (var row in group)
            {
                batch[row.Index] = row.Notice with { EvildomWarRewards = table };
            }
        }
    }

    // 连接清理从命令门禁外进入，始终先串行原组队 Commands 锁（即使 CurrentParty 已被拆离），再等待剩余连接；不得拿实例锁等待账号锁。
    public static async Task DetachAsync(GameConnectionContext context)
    {
        context.Session.PrepareAntonRejoinDisconnect();
        if (context.Session.PartyDungeon is not { } instance) return;
        var partyGate = instance.Commands;
        await partyGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(context.Session.PartyDungeon, instance)) return;
            using var peers = await AcquirePeersAsync(context, instance.Members, CancellationToken.None);
            await PublishAsync(instance.Detach(context.Session));
        }
        finally { partyGate.Release(); }
    }

    public static Task PublishEventAsync(GameConnectionContext context, PartyDungeonNoticeKind kind, ushort peer, byte state, byte option = 0)
    {
        var instance = context.Session.PartyDungeon;
        if (instance is null) return Task.CompletedTask;
        return PublishAsync(instance.Execute(current => current.Where(m => !ReferenceEquals(m.Actor.Session, context.Session))
            .Select(m => new PartyDungeonNotice(kind, m, current, m.Actor.Session.CurrentFormalDungeonScene(),
                Peer: peer, State: state, Option: option)).ToArray()));
    }

    static async Task PublishOneAsync(PartyDungeonNotice notice)
    {
        if (!notice.Recipient.IsCurrent() || notice.Recipient.Actor.Session.PartyDungeonNoticeArrived is not { } deliver) return;
        try { await deliver(notice); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            notice.Recipient.Actor.Session.Disconnect();
        }
    }
}
