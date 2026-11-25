using DfoServer.Game.Inventory.Models;

namespace DfoServer.Game.Auction;

// 对应匹配客户端169的action表；退竞拍款等未实现动作不进入此合同。
internal enum AuctionMailAction : byte
{
    Sold = 1,
    Bought = 2,
    Expired = 3,
    Cancelled = 5
}

internal sealed record AuctionMailNotice(byte Mode, AuctionMailAction Action, ItemCore Item);
