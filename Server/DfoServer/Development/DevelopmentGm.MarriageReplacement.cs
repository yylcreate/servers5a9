using System.Globalization;
using System.Security.Cryptography;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Marriage;
using DfoServer.Game.Session;

namespace DfoServer.Development;

internal static partial class DevelopmentGm
{
    static string ReplaceMarriage(ICharacterRepository repository, AccountOwners owners, Func<string, GameSession?> find,
        DevelopmentRequest request, DevelopmentCatalog? catalog)
    {
        if (request.Args is not [var partnerAccount, var partnerName, var firstIdText, var revisionText,
            var marriageText, var marriageRevisionText, var partnerIdText, var partnerRevisionText] ||
            !ushort.TryParse(firstIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var firstId) || firstId == 0 ||
            !ushort.TryParse(partnerIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var partnerId) || partnerId == 0 ||
            firstId == partnerId || !long.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ||
            !long.TryParse(partnerRevisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var partnerRevision) ||
            !Guid.TryParseExact(marriageText, "N", out var marriageId) || marriageId == Guid.Empty ||
            !long.TryParse(marriageRevisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var marriageRevision) || marriageRevision <= 0)
            throw new InvalidDataException("更换伴侣需要双方角色身份、版本及原婚姻身份、版本，请重新读取");
        new DevelopmentRequest(DevelopmentAction.Show, partnerAccount, partnerName, 0, 0).Validate();
        var store = repository as IMarriageStore ?? throw new InvalidOperationException("当前服务端不支持更换伴侣");
        var resources = catalog ?? throw new InvalidOperationException("结婚职业资源未装配");
        var before = store.FindMarriage(firstId);
        if (before is null || before.Id != marriageId || before.Revision != marriageRevision || before.IsMember(partnerId))
            throw new InvalidOperationException("原婚姻关系已变化或新对象就是原伴侣，请重新读取");
        var previous = store.FindMarriageRecipient(before.Other(firstId)) ?? throw new InvalidOperationException("原伴侣角色不存在");
        string[] accounts = new[] { request.Account, partnerAccount, previous.Account }.Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        if (accounts.Any(account => find(account) is not null))
            throw new InvalidOperationException("更换伴侣前请退出本人、原伴侣及新对象的账号，再重新登录生效");
        var leases = new Dictionary<string, AccountOwners.Lease>(StringComparer.Ordinal);
        string Acquire(int index)
        {
            if (index != accounts.Length)
                return WithLease(owners, accounts[index], owner =>
                {
                    leases.Add(owner.Account, owner);
                    return Acquire(index + 1);
                });
            var first = LoadByName(repository, leases[request.Account], request.Name);
            var partner = LoadByName(repository, leases[partnerAccount], partnerName);
            var old = LoadByName(repository, leases[previous.Account], previous.Name);
            if (first.Id != firstId || first.Revision != revision || partner.Id != partnerId || partner.Revision != partnerRevision || old.Id != previous.Id)
                throw new InvalidOperationException("参与角色身份或版本已变化，请重新读取");
            var time = DateTimeOffset.UtcNow;
            var ended = MarriageReplacementRules.End(before, time.ToUnixTimeSeconds());
            uint context;
            do { context = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(sizeof(uint))); } while (context == 0);
            var after = MarriageDirectRules.Create(Guid.NewGuid(), context, first.Id, partner.Id,
                resources.MarriageMale(first.Job), resources.MarriageMale(partner.Job), time.ToUnixTimeSeconds());
            var mail = MarriageRefundPlanner.Create(before, ended.Principal, store.FindMarriageRecipient, resources.Resources.Items, time);
            var committed = store.CommitMarriageReplacement([
                new(leases[request.Account], first), new(leases[previous.Account], old), new(leases[partnerAccount], partner)], before, after, mail);
            return Ok(new { account = request.Account, name = first.Name, characterId = first.Id, revision = first.Revision,
                marriageId = committed.Id.ToString("N"), marriageRevision = committed.Revision, state = (int)committed.State,
                partnerAccount, partnerId = partner.Id, partnerName = partner.Name, partnerRevision = partner.Revision,
                previousMarriageId = before.Id.ToString("N"), refunds = mail.Count,
                text = "已原子更换伴侣；重新登录角色后生效。" });
        }
        return Acquire(0);
    }
}
