using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class DungeonHandler
{
    async Task EnableSettlementAsync(GameConnectionContext context, ushort? reportedBossKey = null)
    {
        await PublishSecretShopAsync(context, prepare: true);
        if (context.Session.FormalEnteredDungeonId is not (>= 11008 and <= 11107))
        {
            var change = await DungeonSettlementProjection.EnableAsync(context, reportedBossKey);
            if (change is not null && context.Session.RaidPhaseProgress)
            {
                int phaseSuccess = change.After.Symbols.TryGetValue("[1phase success]", out int success) ? success : -1;
                var raidDungeon = context.Session.FormalEnteredDungeonId;
                string hpSymbol = $"[{raidDungeon} dgn hp]";
                log.Write("anton_phase_progress", new { Connection = context.Id, change.After.Phase,
                    State = change.After.State.ToString(), PhaseSuccess = phaseSuccess, Dungeon = raidDungeon,
                    HpBefore = change.Before.Symbols.GetValueOrDefault(hpSymbol, -1), HpAfter = change.After.Symbols.GetValueOrDefault(hpSymbol, -1),
                    Timers = change.After.Timers.Count,
                    Deferred = change.After.Deferred.Count, TimerUnit = "local-seconds" });
            }
            return;
        }
        if (despairRewards is null || titles is null || titleProjection is null || inventoryProjection is null)
            throw new InvalidOperationException("绝望正式通关缺少完整奖励与称号投影依赖");
        if (context.Session.CompleteDungeonDespair(despairRewards, dungeons.Despair, titles) is not { } receipt) return;
        DungeonClearAnnouncementProjection.Despair(context, receipt, announcementOnline);
        bool Guard() => context.Session.CanPublishDespairClear(receipt);
        if (receipt.Title.Plan is not null)
            await titleProjection.PublishAsync(context, receipt.Title, inventoryProjection);
        else
            await inventoryProjection.RefreshAsync(context, new(true, 0, receipt.Commit.Inventory)
            {
                Receipt = new(receipt.Commit.Character, receipt.Dungeon.Generation, receipt.Dungeon.SelectionEpoch)
                {
                    Phase = SessionPhase.Settlement, DungeonIdentity = receipt.Pending.Fact.Identity,
                    PreviousQuests = receipt.Pending.Expected.ActiveMainQuests,
                    PreviousSkillSwitchInventory = receipt.Pending.Expected.SkillSwitchInventory
                }
            });
        bool published = false;
        await context.Notify(NotiPacketType.TOD_CLEAR_REWARD,
            DungeonDespairPackets.Clear(receipt.Pending.PlayMilliseconds, receipt.Pending.Reward!), "formal_despair_clear",
            () => published = Guard());
        if (published) context.Session.ConfirmDespairClearPublished(receipt);
        log.Write("formal_despair_clear", new { Connection = context.Id, receipt.Pending.Fact.Identity,
            receipt.Pending.Entry.Layer, receipt.Commit.Progress.NextLayer, receipt.Commit.Duplicate, Published = published,
            Rule = Game.Dungeons.DungeonDespairRewardPlan.RuleId });
    }
}
