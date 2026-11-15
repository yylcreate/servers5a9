using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Pvp;

namespace DfoServer.Infrastructure;

// 复用游戏已加载的决斗资源和存储；展示选项按本次请求投影，不建立另一份全局GM目录。
internal sealed class GmProgressManagement(ICharacterGmProgressStore store, AccountOwners owners, PvpRatingCatalog rules)
{
    static readonly string[] Titles = ["无称谓", "武者", "斗士", "高手", "强者", "达人", "大师", "至尊", "天王", "武尊"];
    readonly PvpRatingCalculator calculator = new(rules);

    internal object Read(string account, string name) => View(store.ReadGmProgress(account, name));

    internal object Write(string account, string name, string operation, int characterId, long revision, long? pvpRevision,
        int level, int? rating, int? powerTitle)
    {
        if (revision < 0 || characterId <= 0 || operation is not ("honor" or "pvp")) throw new ArgumentException("角色身份或进度操作无效");
        var before = store.ReadGmProgress(account, name);
        if (before.CharacterId != characterId || before.Revision != revision) throw new InvalidOperationException("角色身份或版本已变化，请重新读取");
        PvpRatingState? after = null;
        if (operation == "honor")
        {
            if (level < 0 || level > ProficiencyCatalog.MaximumLevel) throw new ArgumentException("荣誉等级超出允许范围");
        }
        else
        {
            if (pvpRevision is null || pvpRevision != (before.Pvp?.Revision ?? 0)) throw new InvalidOperationException("决斗版本已变化，请重新读取");
            if (level < 0 || level >= rules.Experience.Length - 1 || rating is < 0 || powerTitle is < 0 or > 9) throw new ArgumentException("决斗等级、战斗力或称谓无效");
            var state = before.Pvp?.State ?? calculator.Initial();
            after = state with { Experience = rules.Experience[level], HighestGrade = Math.Max(state.HighestGrade, level),
                Rating = rating ?? state.Rating, HighestRating = Math.Max(state.HighestRating, rating ?? state.Rating),
                PowerTitle = checked((byte)(powerTitle ?? state.PowerTitle)), Initialized = true };
            calculator.Grade(after);
        }
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var owner, out _))
            throw new InvalidOperationException("账号在线或正在处理其他操作，请退出整个账号后重试");
        using (owner)
            return View(operation == "honor" ? store.SetGmHonor(owner!, before, checked((uint)level)) : store.SetGmPvp(owner!, before, after!));
    }

    object View(GmProgressSnapshot snapshot)
    {
        var state = snapshot.Pvp?.State ?? calculator.Initial();
        return new { characterId = snapshot.CharacterId, snapshot.Account, snapshot.Name, snapshot.Revision,
            honor = new { level = snapshot.HonorLevel, experience = snapshot.HonorExperience, maximum = ProficiencyCatalog.MaximumLevel },
            pvp = new { revision = snapshot.Pvp?.Revision ?? 0, grade = calculator.Grade(state), state.Experience, state.Rating,
                state.Initialized, state.PowerTitle, state.Played, state.Wins, state.Losses, state.Draws,
                grades = Enumerable.Range(0, rules.Experience.Length - 1).Select(value => new { value, experience = rules.Experience[value], label = GradeLabel(value) }),
                titles = Titles.Select((label, value) => new { value, label }) } };
    }
    string GradeLabel(int value) => rules.Experience.Length == 22 ? value == 0 ? "入门" :
        new[] { "青铜", "白银", "黄金", "钻石", "泰拉石" }[(value - 1) / 4] + " " + ((value - 1) % 4 + 1) + " 星" : "等级 " + value;
}
