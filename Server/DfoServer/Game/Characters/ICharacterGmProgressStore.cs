using DfoServer.Game.Accounts;
using DfoServer.Game.Pvp;

namespace DfoServer.Game.Characters;

internal sealed record GmProgressSnapshot(ushort CharacterId, string Account, string Name, long Revision,
    uint HonorLevel, ulong HonorExperience, PvpRatingSnapshot? Pvp);

// 管理操作与游戏使用同一份存档；读投影不加载背包，写入须持离线账号租约并复验版本。
internal interface ICharacterGmProgressStore
{
    GmProgressSnapshot ReadGmProgress(string account, string name);
    GmProgressSnapshot SetGmHonor(AccountOwners.Lease owner, GmProgressSnapshot expected, uint level);
    GmProgressSnapshot SetGmPvp(AccountOwners.Lease owner, GmProgressSnapshot expected, PvpRatingState after);
}
