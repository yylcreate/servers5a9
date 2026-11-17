using System.Collections.Immutable;
using DfoServer.Game.Characters;

namespace DfoServer.Game.Inventory.Models;

// 库存、溢出邮件和业务领奖回执由同一事务提交；零邮件编号表示已直接入包。
internal sealed record ClearRewardDelivery(Character Character, InventoryPlan Inventory, ImmutableArray<uint> MailIds)
{
    public uint MailId => MailIds.FirstOrDefault();
}
