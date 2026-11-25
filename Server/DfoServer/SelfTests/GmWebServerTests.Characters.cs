using System.Net;
using System.Net.Http.Json;
using DfoServer.Testing;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    static async Task VerifyCharacterOperationsAsync(HttpClient http, FakeData data)
    {
        async Task<HttpResponseMessage> Post(string path, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Add("X-GM-Request", "1");
            return await http.SendAsync(request);
        }
        var appearance = await http.GetStringAsync("/api/characters/acct/Hero/management-appearance");
        TestCheck.That(appearance.Contains("\"characterId\":7") && appearance.Contains("\"ownedWeapons\":[100]"), "外观HTTP仅返回目标角色状态");
        var appearanceBody = new { account = "acct", name = "Hero", characterId = 7, revision = 4, mode = "all",
            weaponIds = new[] { 100, 101 }, avatarIds = new[] { 200 },
            cosmetics = new { damageFontIds = new[] { 2 }, cutsceneIds = new[] { 30001 }, partyFrameIds = Array.Empty<int>() }, confirm = true };
        TestCheck.That((await Post("/api/characters/appearance", appearanceBody)).IsSuccessStatusCode &&
            data.AppearanceWrites.Single().WeaponIds!.SequenceEqual(new[] { 100, 101 }) && data.AppearanceWrites[0].Revision == 4 &&
            data.AppearanceWrites[0].Cosmetics?.CutsceneIds?.SequenceEqual([30001]) == true,
            "外观HTTP保留有限编号、真实身份及版本，不在HTTP重建名册");
        TestCheck.That((await Post("/api/characters/appearance", new { account = "acct", name = "Hero", mode = "extra", confirm = false })).StatusCode == HttpStatusCode.BadRequest && data.AppearanceWrites.Count == 1,
            "外观缺确认在业务执行前拒绝");
        data.RejectAppearance = true;
        TestCheck.That((await Post("/api/characters/appearance", appearanceBody)).StatusCode == HttpStatusCode.BadRequest && data.AppearanceWrites.Count == 1,
            "外观业务CAS拒绝保留错误，不二次执行或伪成功");
        data.RejectAppearance = false;
        var identity = await http.GetStringAsync("/api/characters/acct/Hero/identity");
        _ = await http.GetStringAsync("/api/characters/acct/Hero/management-benefits");
        TestCheck.That(data.Commands.Last() == "account acct benefit-status Hero", "福利HTTP只读沿原owner命令查询真实目标");
        TestCheck.That(identity.Contains("\"account\":\"acct\"") && identity.Contains("\"revision\":4") && identity.Contains("\"id\":7"),
            "角色复制凭据直接投影真实账号名册及角色版本");
        TestCheck.That((await http.GetAsync("/api/characters/acct/Missing/identity")).StatusCode == HttpStatusCode.NotFound,
            "失效角色身份明确拒绝，不生成虚假复制凭据");
        var progress = await http.GetStringAsync("/api/characters/acct/Hero/management-progress");
        TestCheck.That(progress.Contains("\"characterId\":7") && progress.Contains("\"revision\":8"), "管理进度HTTP读取保留角色及决斗版本");
        TestCheck.That((await Post("/api/characters/progress", new { account = "acct", name = "Hero", operation = "pvp", characterId = 7, revision = 4, pvpRevision = 8, level = 1, confirm = true })).IsSuccessStatusCode &&
            data.ProgressWrites.Single() == ("acct", "Hero", "pvp", 7, 4L, (long?)8, 1, (int?)null, (int?)null), "决斗HTTP无损传递双版本且留空值保持null");
        TestCheck.That((await Post("/api/characters/progress", new { account = "acct", name = "Hero", operation = "pvp", characterId = 7, revision = 4, level = 1, confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/characters/progress", new { account = "acct", name = "Hero", operation = "other", characterId = 7, revision = 4, level = 1, confirm = true })).StatusCode == HttpStatusCode.BadRequest && data.ProgressWrites.Count == 1,
            "缺决斗版本及未知进度操作在写入前拒绝");
        data.RejectProgress = true;
        TestCheck.That((await Post("/api/characters/progress", new { account = "acct", name = "Hero", operation = "honor", characterId = 7, revision = 4, level = 1, confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            data.ProgressWrites.Count == 1 && data.Audit.Query(5000, null, "character-honor", null, null, false).Length == 1, "存储拒绝真实传回并记失败审计，不自动重试");
        data.RejectProgress = false;
        TestCheck.That((await http.GetAsync("/api/characters/acct/Hero/management-social")).IsSuccessStatusCode &&
            (await Post("/api/characters/social", new { account = "acct", name = "Hero", operation = "guild-values", characterId = 7, revision = 4, guildId = 12, guildRevision = 8, mode = "add", publicFunds = 10, confirm = true })).IsSuccessStatusCode &&
            data.SocialWrites.Single() is { Account: "acct", Name: "Hero", CharacterId: 7, Revision: 4, GuildId: 12, GuildRevision: 8, Mode: "add", PublicFunds: 10, Contribution: null },
            "公会管理HTTP保留双身份版本及未填写数值");
        TestCheck.That((await Post("/api/characters/social", new { account = "acct", name = "Hero", operation = "guild-name", characterId = 7, revision = 4, newName = "Name", confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/characters/social", new { account = "acct", name = "Hero", operation = "marriage-max", characterId = 7, revision = 4, marriageId = "bad", marriageRevision = 8, confirm = true })).StatusCode == HttpStatusCode.BadRequest && data.SocialWrites.Count == 1,
            "缺公会版本或非法婚姻身份在业务执行前拒绝");
        TestCheck.That((await Post("/api/skills", new { account = "acct", name = "Hero", skill = 123, level = 9, confirm = true })).IsSuccessStatusCode &&
            data.Commands.Contains("account acct skill Hero 123 9"), "技能HTTP写入复用角色owner业务执行器");
        TestCheck.That((await Post("/api/characters/copy", new { account = "acct", name = "Hero", sourceId = 7, revision = 4, newName = "Copy", confirm = true })).IsSuccessStatusCode &&
            data.Commands.Last() == "account acct character-copy Hero 7 4 Copy", "复制HTTP无损保留原角色编号、版本和新角色名");
        TestCheck.That((await Post("/api/adventure", new { account = "acct", action = "level", level = 12, revision = 8, confirm = true })).IsSuccessStatusCode &&
            data.Commands.Contains("account acct adventure level 12 8"), "冒险团修改携带当前账号及CAS版本");
        TestCheck.That((await Post("/api/adventurer-benefit", new { account = "acct", name = "Hero", action = "lucky-profession", enabled = false, confirm = true })).IsSuccessStatusCode &&
            data.Commands.Last() == "account acct lucky-profession Hero off", "幸运开关携带明确关闭值");
        TestCheck.That((await Post("/api/marriage/create", new { account = "acct", name = "Hero", partnerAccount = "second", partnerName = "Partner", confirm = true })).IsSuccessStatusCode &&
            data.Commands.Last() == "account acct direct-marriage Hero second Partner", "直接婚姻复用双方owner事务并保留对方账号身份");
        string relationship = Guid.NewGuid().ToString("N");
        TestCheck.That((await Post("/api/marriage/replace", new { account = "acct", name = "Hero", characterId = 7, revision = 4,
            marriageId = relationship, marriageRevision = 9, partnerAccount = "second", partnerName = "Partner", partnerId = 8, partnerRevision = 2, confirm = true })).IsSuccessStatusCode &&
            data.Commands.Last() == $"account acct marriage-replace Hero second Partner 7 4 {relationship} 9 8 2", "替换HTTP无损传递双方角色及原关系CAS，不拆成两次写");
        int replaceCommands = data.Commands.Count;
        TestCheck.That((await Post("/api/marriage/replace", new { account = "acct", name = "Hero", partnerAccount = "second", partnerName = "Partner", confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            data.Commands.Count == replaceCommands, "替换缺身份和版本时在执行业务前拒绝");
        TestCheck.That((await Post("/api/guild/create", new { account = "acct", name = "Hero", guildName = "测试公会", expectedCost = 300000, confirm = true })).IsSuccessStatusCode &&
            data.Commands.Last() == "account acct guild-create Hero " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("测试公会")) + " 300000",
            "创建公会以编码名称及实读费用进入正常建会业务");
        int before = data.Commands.Count;
        TestCheck.That((await Post("/api/skills", new { account = "acct", name = "Hero", skill = 123, level = 256, confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/characters/copy", new { account = "acct", name = "Hero", sourceId = 7, revision = -1, newName = "Copy", confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/adventure", new { account = "acct", action = "name", newName = "Name account other", revision = 8, confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/adventurer-benefit", new { account = "acct", name = "Hero", action = "lucky-profession", confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/marriage/create", new { account = "acct", name = "Hero", partnerAccount = "acct", partnerName = "Hero", confirm = true })).StatusCode == HttpStatusCode.BadRequest &&
            (await Post("/api/guild/create", new { account = "acct", name = "Hero", guildName = "测试", expectedCost = 300000, confirm = false })).StatusCode == HttpStatusCode.BadRequest && data.Commands.Count == before,
            "非法等级、过期凭据、命令注入、缺明确开关、自身婚姻和缺确认均在业务执行前拒绝");
    }
}
