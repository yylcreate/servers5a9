using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.Game.Marriage;
using DfoServer.GameWorld.Guilds;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Marriage;

namespace DfoServer.Infrastructure;

internal sealed record GmSocialChange(string Account, string Name, bool? Confirm, string Operation, int CharacterId, long Revision, long? GuildId, long? GuildRevision,
    string? MarriageId, long? MarriageRevision, string? Mode, string? NewName, long? Level, long? Tier,
    long? Experience, long? PublicFunds, long? Crystal, long? Contribution);

internal sealed class GmSocialManagement(ICharacterGmSocialStore store, IMarriageStore marriages, AccountOwners owners,
    GuildNpcCatalog npcs, MarriageCatalog wedding, ItemCatalog items, Action<GuildManagementCommit>? publish = null)
{
    internal object Read(string account, string name) => View(store.ReadGmSocial(account, name));
    internal object Write(string account, string name, GmSocialChange change)
    {
        var before = store.ReadGmSocial(account, name);
        if (before.Character.CharacterId != change.CharacterId || before.Character.Revision != change.Revision)
            throw new InvalidOperationException("角色身份或存档版本已变化，请重新读取");
        if (change.Operation == "marriage-max")
        {
            var relationship = before.Marriage ?? throw new InvalidOperationException("当前角色没有婚姻关系");
            if (relationship.Id.ToString("N") != change.MarriageId || relationship.Revision != change.MarriageRevision)
                throw new InvalidOperationException("婚姻关系或版本已变化，请重新读取");
            var after = MaxMarriage(relationship);
            string partnerAccount = marriages.FindMarriageRecipient(relationship.Other(before.Character.CharacterId))?.Account
                ?? throw new InvalidOperationException("配偶角色不存在");
            GmSocialSnapshot Commit(AccountOwners.Lease first, AccountOwners.Lease second) => store.SetGmMarriage(first, second, before, after);
            if (partnerAccount == account) return View(WithOwner(account, owner => Commit(owner, owner)));
            var order = new[] { account, partnerAccount }.Order(StringComparer.Ordinal).ToArray();
            return View(WithOwner(order[0], low => WithOwner(order[1], high =>
                Commit(low.Account == account ? low : high, low.Account == partnerAccount ? low : high))));
        }
        var guild = before.Guild ?? throw new InvalidOperationException("当前角色尚未加入公会");
        if (guild.Id != change.GuildId || guild.Revision != change.GuildRevision) throw new InvalidOperationException("公会关系或版本已变化，请重新读取");
        GmSocialSnapshot result;
        if (change.Operation == "guild-npcs-max") result = WithOwner(account, owner => store.SetGmGuildNpcs(owner, before, npcs));
        else
        {
            var after = guild;
            if (change.Operation == "guild-name")
            {
                if (string.IsNullOrWhiteSpace(change.NewName) || GuildTextRules.Check(change.NewName) != GuildTextStatus.Available)
                    throw new ArgumentException("公会名最多7个汉字或14个英文字符，且须为游戏支持的字符");
                after = guild with { Name = change.NewName };
            }
            else if (change.Operation == "guild-values")
            {
                if (change.Mode is not ("set" or "add" or "sub")) throw new ArgumentException("请选择设置、增加或减少");
                if (change.Level is null && change.Tier is null && change.Experience is null && change.PublicFunds is null && change.Crystal is null && change.Contribution is null)
                    throw new ArgumentException("至少填写一项公会数值");
                long Apply(long value, long? operand, long min, long max)
                {
                    if (operand is null) return value;
                    if (operand < 0) throw new ArgumentException("公会数值不能为负数");
                    if (change.Mode == "set" && (operand < min || operand > max)) throw new ArgumentException("公会数值超出允许范围");
                    return Math.Clamp(change.Mode switch { "add" => checked(value + operand.Value), "sub" => checked(value - operand.Value), _ => operand.Value }, min, max);
                }
                after = guild with { Level = checked((int)Apply(guild.Level, change.Level, 1, 10)), Tier = checked((int)Apply(guild.Tier, change.Tier, 0, 4)),
                    Experience = Apply(guild.Experience, change.Experience, 0, uint.MaxValue), PublicFunds = Apply(guild.PublicFunds, change.PublicFunds, 0, int.MaxValue),
                    Crystal = Apply(guild.Crystal, change.Crystal, 0, int.MaxValue), Contribution = Apply(guild.Contribution, change.Contribution, 0, int.MaxValue) };
            }
            else throw new ArgumentException("未知公会或婚姻操作");
            result = WithOwner(account, owner => store.SetGmGuild(owner, before, after));
        }
        publish?.Invoke(new(0, result.Guild!.Id, result.Guild.Revision, Members: result.Guild.Members) { NpcsChanged = true });
        return View(result);
    }

    T WithOwner<T>(string account, Func<AccountOwners.Lease, T> action)
    {
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var owner, out _))
            throw new InvalidOperationException("账号在线或正处理其他操作，请退出相关账号后重试");
        using (owner) return action(owner!);
    }

    MarriageRecord MaxMarriage(MarriageRecord before)
    {
        if (before.State != MarriageWeddingRules.Married) throw new InvalidOperationException("婚戒和婚房仅能对已婚角色设置");
        var scores = wedding.Furniture.Keys.ToDictionary(id => id, id => items.Get(id).ShopPrice.Materials.Sum(row => (long)row.Count));
        var furniture = before.Furniture.ToBuilder();var storage = before.Storage.ToBuilder();
        void Store(MarriageFurnitureStack stack)
        {
            if (stack.Count <= 0) return;
            var same = storage.FirstOrDefault(row => row.Value.ItemId == stack.ItemId);
            if (same.Value.ItemId > 0) { storage[same.Key] = same.Value with { Count = checked(same.Value.Count + stack.Count) };return; }
            for (ushort slot = 0; slot < MarriageCoupleRules.StorageSlots; slot++)
                if (!storage.ContainsKey(slot)) { storage[slot] = stack;return; }
            throw new InvalidOperationException("婚房储物格已满，无法保留被替换家具；本次未修改");
        }
        foreach (var position in wedding.RoomPositions.Keys.Order())
        {
            ushort key = checked((ushort)position);
            var best = wedding.Furniture.Values.Where(row => row.Placements.Any(place => place.PositionId == position))
                .OrderByDescending(row => scores[row.ItemId]).ThenBy(row => row.ItemId).FirstOrDefault();
            if (best is null) continue;
            furniture.TryGetValue(key, out var old);
            if (old.ItemId > 0 && scores.TryGetValue(old.ItemId, out var score) && score >= scores[best.ItemId])
            { if (old.Count > 1) Store(old with { Count = old.Count - 1 });furniture[key] = old with { Count = 1 };continue; }
            if (old.ItemId > 0) Store(old);
            furniture[key] = new(best.ItemId, 1);
        }
        return before with { Revision = checked(before.Revision + 1), RingLevel = checked((byte)wedding.Rings.Keys.Max()), Furniture = furniture.ToImmutable(), Storage = storage.ToImmutable() };
    }

    object View(GmSocialSnapshot snapshot)
    {
        var c = snapshot.Character;var g = snapshot.Guild;var m = snapshot.Marriage;
        var scores = m is null ? null : m.Furniture.Values.Select(row => row.ItemId).Distinct().ToDictionary(id => id, id => items.Get(id).ShopPrice.Materials.Sum(material => (long)material.Count));
        return new { c.Account, c.Name, c.CharacterId, c.Revision, guild = g is null ? null : new { g.Id, g.Revision, g.Name, g.Address, g.MasterId, g.Tier, g.Level,
            g.Experience, g.PublicFunds, g.Crystal, g.Contribution, g.Grade, g.Members,
            npcs = npcs.Definitions.OrderBy(row => row.Id).Select(row => new { row.Id, row.Contract, maximum = row.Levels.Max(level => level.Level),
                level = g.Npcs.FirstOrDefault(npc => npc.Id == row.Id)?.Level ?? 1, contractUntil = g.Npcs.FirstOrDefault(npc => npc.Id == row.Id)?.ContractUntil ?? 0 }) },
            marriage = m is null ? null : new { id = m.Id.ToString("N"), m.Revision, m.State, m.FirstId, m.SecondId, m.RingLevel, ringMaximum = wedding.Rings.Keys.Max(),
                partner = marriages.FindMarriageRecipient(m.Other(c.CharacterId))?.Name, score = m.Furniture.Values.Sum(row => scores![row.ItemId]), m.Furniture, m.Storage,
                storageMaximum = MarriageCoupleRules.StorageSlots } };
    }
}
