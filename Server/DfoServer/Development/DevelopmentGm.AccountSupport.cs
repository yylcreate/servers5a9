using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Game.Settings;

namespace DfoServer.Development;

internal static partial class DevelopmentGm
{
    static string AccountSupport(ICharacterRepository repository, AccountOwners owners, GameSession? session,
        DevelopmentRequest request, GameDebugSettings? settings)
    {
        if (settings is null) throw new InvalidOperationException("账号支援配置仅支持在线服务");
        var roster = session is null ? WithLease(owners, request.Account, repository.ListRoster) : session.Roster();
        ushort? current = session?.Selected?.Id;
        var selection = settings.AccountSupports.Read(request.Account);
        if (request.AccountSupportChange() is { } change)
        {
            // 这里只读本账号的轻量名册；完整装备/技能仍在入场时重新读取、校验和冻结。
            foreach (ushort id in change.CharacterIds)
            {
                var role = roster.SingleOrDefault(role => role.Id == id);
                if (role is null || role.IsPvpPrivate || AccountSupportCharacter.AiFor(role.Job, role.GrowType) is null)
                    throw new InvalidDataException("所选角色不属于本账号，或尚未接通该职业的支援AI");
                if (id == current) throw new InvalidDataException("当前出战角色不能同时作为自己的支援兵");
            }
            selection = settings.AccountSupports.Update(request.Account, change.Revision, change.CharacterIds)
                ?? throw new InvalidOperationException("账号支援配置已变化，请刷新后重试");
        }
        return "OK " + JsonSerializer.Serialize(new
        {
            account = request.Account, revision = selection.Revision, characterIds = selection.CharacterIds,
            maxSlots = 3, maxPartySize = 4, playerPriority = true, effectiveOnNextDungeon = true,
            characters = roster.Select(role => new
            {
                id = role.Id, slot = role.Slot, name = role.Name, job = role.Job, growType = role.GrowType, level = role.Level,
                supported = !role.IsPvpPrivate && AccountSupportCharacter.AiFor(role.Job, role.GrowType) is not null,
                current = current == role.Id, selected = selection.CharacterIds.Contains(role.Id),
                ai = AccountSupportCharacter.AiFor(role.Job, role.GrowType) is { } kind ? GameDebugSettings.SupportCompanionName(kind) : null
            })
        });
    }
}
