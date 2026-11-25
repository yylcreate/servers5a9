using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Game.Settings;

namespace DfoServer.Development;

internal static partial class DevelopmentGm
{
    static string ReadBenefitStatus(ICharacterRepository repository, AccountOwners owners, Func<string, GameSession?> find,
        DevelopmentRequest request, DevelopmentCatalog? catalog, GameDebugSettings? settings)
    {
        // 等级资源在取得账号锁前解析；查询不触发日切、充能或资格续期。
        var battery = (catalog ?? throw new InvalidOperationException("疲劳蓄电池资源未装配")).FatigueBattery;
        var service = settings?.AdventurerBenefits ?? throw new InvalidOperationException("冒险家活动资源未装配");
        var time = DateTimeOffset.UtcNow;
        long now = time.ToUnixTimeSeconds();
        return Target(find(request.Account), owners, repository, request, false, (owner, character) =>
        {
            var fatigue = character.Fatigue ?? throw new InvalidDataException("角色疲劳状态缺失");
            var membership = repository.LoadCardMembership(owner, character.Id, time);
            long until = service.Configuration.ReturningUntil.GetValueOrDefault(owner.Account);
            bool goldActive = CardMembership.DevilContractService0Enabled && membership.GoldCardActive(now);
            return Ok(new
            {
                account = owner.Account, name = character.Name, characterId = character.Id, revision = character.Revision, now,
                battery = new { current = fatigue.BatteryBuff, maximum = battery.BuffLimit(character.Level),
                    charging = fatigue.BatteryCharging, chargingMaximum = battery.ChargingLimit, eligible = battery.Eligible(character.Level) },
                goldCard = new { expires = membership.GoldCardExpires, active = goldActive, used = membership.GoldCardUsed,
                    dailyLimit = CardMembership.DevilContractService0Enabled ? CardMembership.GoldCardDailyLimit : 0,
                    remaining = goldActive ? Math.Max(0, CardMembership.GoldCardDailyLimit - membership.GoldCardUsed) : 0,
                    serviceDay = membership.Day, walletRevision = membership.Revision },
                returning = new { expires = until, active = until > now }
            });
        });
    }
}
