using DfoServer.Game.Raids;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    RaidRegistry? raidRegistry;
    public Action<RaidChange, RaidActor>? RaidNoticeArrived { get; set; }
    public Action<RaidParty, RaidActor>? RaidRecordNoticeArrived { get; set; }
    public Action<RaidActor, RaidActor, uint, bool>? RaidPeerNoticeArrived { get; set; }
    public Action<RaidDirectoryChange, RaidActor>? RaidDirectoryNoticeArrived { get; set; }
    public Action<RaidActor>? RaidPeerRefused { get; set; }
    public Action<RaidStartReceipt, RaidActor>? RaidStartArrived { get; set; }
    public Action<RaidCostStatus[], RaidActor>? RaidCostArrived { get; set; }

    // 正式开战身份归原Raid聚合，供进图轨读取；不以诊断对象代替实例。
    public RaidStarted? StartedRaid => raidRegistry?.FindCurrent(this, SelectionEpoch)?.Started;

    // 必须在进入城镇成员锁前捕获；发布只借用原聚合身份，不建立第二份团名册。
    internal RaidTownScope CaptureRaidTownScope(Characters.Character character) => owner.Execute(() =>
    {
        if (!Ready || !ReferenceEquals(Selected, character))
            throw new InvalidOperationException("城镇攻坚身份不属于当前角色快照");
        var position = character.Position;
        if (position.Town != 57 || position.Area is 0 or 1 or 33) return RaidTownScope.Public;
        var actor = new RaidActor(this, owner, SelectionEpoch, character.Id, character.Name, ChannelEntry?.Identity ?? default);
        RaidTownScope Isolated() => new(new(IsolatedOwner: owner, Epoch: SelectionEpoch), actor);
        var party = raidRegistry?.FindCurrent(this, SelectionEpoch);
        if (party is not { Type: 2, Guide: false })
            return position.Area == 2 ? Isolated() : RaidTownScope.Public;
        var member = party.Members.Single(m => ReferenceEquals(m.Actor.Session, this) && m.Actor.Epoch == SelectionEpoch);
        if (party.Started is null)
            return position.Area == 2 ? new(new(party.TownIdentity), member.Actor, member.TownPublication) : RaidTownScope.Public;
        // 真实已提交城镇位置才参与隔离；不以显示旅行、频道类型或area下界猜开战区域。
        if (raidCombat is not { } combat || combat.Actor != member.Actor ||
            combat.Battle.Instance != party.Started.InstanceId || combat.Battle.FiendwarDefinition is not { Guide: false } definition)
            return Isolated();
        bool target = position.Area == 2 || definition.Script.WaitingRoom is { Town: 57 } waiting &&
            (position.Area == waiting.Area || definition.Areas.ContainsKey(position.Area));
        return target ? new(new(party.TownIdentity, party.Started), member.Actor, member.TownPublication) : RaidTownScope.Public;
    });

    internal Characters.Character? CaptureRaidStart(RaidActor actor)
    {
        try { return owner.Execute(() => actor.IsCurrent && CanChangeTownParty ? Selected : null); }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }
    internal RaidCostStatus CaptureRaidCost(RaidActor actor, GameWorld.Raids.RaidCost cost, bool committed)
    {
        try
        {
            return owner.Execute(() =>
            {
                long now = (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
                long count = actor.IsCurrent && Selected is { } character ? character.Inventory.Items
                    .Where(item => item.Position.List == Inventory.Models.InventoryListType.Main && item.Core.ItemId == cost.ItemId &&
                        item.Core.EquipmentLockId == 0 && !item.Core.IsExpired(now)).Sum(item => (long)item.Core.Count) : 0;
                return new RaidCostStatus(actor.Character, committed ? (byte)2 : count >= cost.Count ? (byte)1 : (byte)0,
                    (short)Math.Clamp(count, 0, short.MaxValue));
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return new(actor.Character, 0, 0); }
    }
    internal RaidParty? CaptureRaidRoster(RaidActor actor) => owner.Execute(() => actor.IsCurrent ? raidRegistry?.Find(actor) : null);
    internal bool MatchesRaidStart(RaidStartReservation reservation) => reservation.Actor.IsCurrent && CanChangeTownParty &&
        ReferenceEquals(Selected, reservation.Expected);
    internal void InstallRaidStart(RaidStartReservation reservation, Characters.Character committed)
    {
        if (!MatchesRaidStart(reservation)) throw new InvalidOperationException("攻坚开战提交后原会话已变化");
        Selected = committed;
    }

    public RaidActor? CaptureRaidActor(RaidRegistry registry)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!CanChangeTownParty || Selected is not { } character || ChannelEntry is null ||
                    RaidAdmissionPlan.Rejection(ChannelEntry, character) is not null) return null;
                if (raidRegistry is not null && !ReferenceEquals(raidRegistry, registry))
                    throw new InvalidOperationException("会话不能绑定另一套攻坚队目录");
                raidRegistry = registry;
                var actor = new RaidActor(this, owner, SelectionEpoch, character.Id, character.Name, ChannelEntry.Identity);
                registry.Observe(actor);
                return actor;
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    public bool CanPublishRaid(RaidActor actor, RaidParty party) => actor.IsCurrent && raidRegistry?.IsCurrent(party) == true;
    public bool HasCurrentRaid(RaidActor actor) => actor.IsCurrent && raidRegistry?.Find(actor) is not null;
    public bool HasRaidKey(RaidActor actor, uint key) => actor.IsCurrent && raidRegistry?.Find(actor)?.Key == key;
    public bool CanPublishRaidDirectory(RaidActor actor, RaidDirectoryChange change) => raidRegistry?.CanPublishDirectory(actor, change) == true;
    public RaidWaiting[] RaidWaitingSnapshot(RaidActor actor, byte type) => raidRegistry?.Waiting(actor.Channel, type) ?? [];
    public bool CanPublishRaidWaiting(RaidActor actor, byte type, RaidWaiting[] rows) => actor.IsCurrent &&
        raidRegistry?.IsWaitingSnapshot(actor.Channel, type, rows) == true;

    // 单次退出的已提交回执，不存入Session，也不按角色号查找接管者。
    internal sealed class DepartureNotices
    {
        internal RaidRegistry? Registry;
        internal RaidRemovalNotices? Removal;
        internal AntonRaidBattle? Battle;
        internal AntonRaidDisconnectFact? Disconnect;
        internal Exception? PersistenceFailure;

        internal void CommitDisconnect()
        {
            var fact = Disconnect; Disconnect = null;
            if (fact is not null) Registry?.CommitAntonDisconnect(fact);
        }

        internal void Publish(Exception? earlier = null)
        {
            var registry = Registry; var removal = Removal; var battle = Battle;
            Registry = null; Removal = null; Battle = null;
            List<Exception> failures = [];
            if (PersistenceFailure is { } persistence) { PersistenceFailure = null; failures.Add(persistence); }
            try { if (removal is not null) registry!.PublishRemoval(removal); }
            catch (Exception error) { failures.Add(error); }
            try { if (battle?.Kind == RaidKind.Luke) battle.Publish(battle.View); }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count == 0) return;
            // 保留先发生的业务异常及全部发布异常；发布故障不能截断已经提交的本地失效。
            if (earlier is not null) failures.Insert(0, earlier);
            if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            throw new AggregateException(failures);
        }
    }

    void InvalidateRaids(DepartureNotices notices, bool disconnected = false)
    {
        // 魔界大战开战记录随选角代次失效（CurrentEvildomWar 比较 SelectionEpoch），这里只清战斗状态。
        var registry = raidRegistry;
        AntonRaidDisconnectFact? fact = disconnected ? preparedAntonDisconnect : null;
        if (disconnected && registry is not null && raidCombat is { } combat)
        {
            bool inRun = Phase is SessionPhase.Loading or SessionPhase.Dungeon;
            fact ??= registry.CaptureAntonDisconnect(combat.Actor, combat.Battle,
                inRun ? PartyDungeon?.Id ?? partyDungeonRun : null, Phase == SessionPhase.Loading);
        }
        if (raidCombat is { } previous)
        {
            try { RecordFiendwarDeparture(previous.Actor, previous.Battle, disconnected); }
            catch (Exception error) { notices.PersistenceFailure = error; }
            previous.Battle.DetachStart(previous.Actor, disconnected);
            notices.Battle = previous.Battle;
        }
        raidCombat = null;
        raidDungeonAdmission = null;
        raidRegistry = null;
        partyDungeonRun = null;
        if (registry is not null)
        {
            notices.Registry = registry;
            notices.Removal = registry.RemoveSessionNotices(this, SelectionEpoch);
        }
        notices.Disconnect = fact;
        preparedAntonDisconnect = null;
    }
}
