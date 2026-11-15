using DfoServer.Game.Accounts;
using DfoServer.Game.Guild;
using DfoServer.Game.Marriage;
using DfoServer.GameWorld.Guilds;

namespace DfoServer.Game.Characters;

internal sealed record GmGuildNpc(uint Id, int Level, int UpgradeTarget, long UpgradeUntil, long ContractUntil);
internal sealed record GmGuildState(uint Id, long Revision, string Name, string Address, ushort MasterId,
    int Tier, int Level, long Experience, long PublicFunds, long Crystal, long Contribution, byte Grade,
    GuildManagementTarget[] Members, GmGuildNpc[] Npcs);
internal sealed record GmSocialSnapshot(GmProgressSnapshot Character, GmGuildState? Guild, MarriageRecord? Marriage);

// 公会沿用guild_settings版本，婚姻沿用聚合CAS；管理界面不直接接触玩家数据库。
internal interface ICharacterGmSocialStore
{
    GmSocialSnapshot ReadGmSocial(string account, string name);
    GmSocialSnapshot SetGmGuild(AccountOwners.Lease owner, GmSocialSnapshot expected, GmGuildState after);
    GmSocialSnapshot SetGmGuildNpcs(AccountOwners.Lease owner, GmSocialSnapshot expected, GuildNpcCatalog catalog);
    GmSocialSnapshot SetGmMarriage(AccountOwners.Lease owner, AccountOwners.Lease partner, GmSocialSnapshot expected, MarriageRecord after);
}
