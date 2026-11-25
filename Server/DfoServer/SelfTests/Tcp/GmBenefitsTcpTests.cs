using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DfoServer.Network.Management;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class GmBenefitsTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        await using var fixture = new TcpTestFixture(source with { GmWebPort = port },
            Path.Combine(root, "gm-benefits-live"), gm: true, resources: resources);
        var repository = new CharacterRepository(fixture.Database, growthCatalog: resources.Growth);
        ushort id;
        long expires = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds();
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, static () => { }))
        {
            var plan = CharacterCreation.Prepare("BenefitsHero", resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get) with { Level = 60, CompletedQuests = [3145] };
            id = repository.Create(owner, plan).Id;
            repository.SetCardMembership(owner, "BenefitsHero", CardMembershipKind.GoldCard, expires);
        }
        fixture.Sql("UPDATE account_wallets SET premium_contracts=json_set(premium_contracts,'$.580',$p0,'$.581',$p1) WHERE account=$p2",
            expires, expires + 86400, fixture.Options.DevelopmentAccount);
        fixture.Sql("INSERT INTO character_fatigue_battery(character_id,charging,buff) VALUES($p0,17,9)", id);
        int today = CardMembership.ServiceDay(DateTimeOffset.UtcNow);
        int yesterday = CardMembership.ServiceDay(DateTimeOffset.UtcNow.AddDays(-1));
        fixture.Sql("INSERT INTO character_gold_card_uses(character_id,account,service_day,used) VALUES($p0,$p1,$p2,3),($p0,$p1,$p3,8)",
            id, fixture.Options.DevelopmentAccount, today, yesterday);
        await fixture.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) };
        string route = $"/api/characters/{fixture.Options.DevelopmentAccount}/BenefitsHero/management-benefits";
        async Task<JsonElement> Read()
        {
            using var response = await http.GetAsync(route);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            That(response.StatusCode == HttpStatusCode.OK && body.GetProperty("ok").GetBoolean(), "实际福利HTTP成功返回权威状态");
            return body.GetProperty("data").Clone();
        }
        string Snapshot() => fixture.Snapshot() + fixture.Snapshot("SELECT * FROM character_fatigue_battery ORDER BY character_id") +
            fixture.Snapshot("SELECT * FROM character_gold_card_uses ORDER BY character_id,service_day") +
            fixture.Snapshot("SELECT * FROM character_fatigue_reset_days ORDER BY character_id");
        string before = Snapshot();
        var offline = await Read();
        var battery = offline.GetProperty("battery"); var gold = offline.GetProperty("goldCard");
        That(offline.GetProperty("characterId").GetInt32() == id && battery.GetProperty("current").GetInt32() == 9 &&
            battery.GetProperty("charging").GetInt32() == 17 && battery.GetProperty("maximum").GetInt32() == resources.Growth.FatigueBattery.BuffLimit(60) &&
            battery.GetProperty("eligible").GetBoolean(), "离线查询区分可用电量、充能池、真实等级上限与资格");
        That(gold.GetProperty("expires").GetInt64() == expires && gold.GetProperty("active").GetBoolean() &&
            gold.GetProperty("used").GetInt32() == 3 && gold.GetProperty("dailyLimit").GetInt32() == 10 &&
            !offline.GetProperty("returning").GetProperty("active").GetBoolean(), "黄金牌账号期限、角色06点业务日次数及回归缺省真实分开");
        _ = await Read();
        That(Snapshot() == before, "重复福利查询不触发充能、日切、角色版本或使用次数写入");
        string SetGoldCard(int days)
        {
            That(DevelopmentGmClient.TryExecute(fixture.Options.GmPort,
                $"account {fixture.Options.DevelopmentAccount} gold-card BenefitsHero {days}", out var reply), "真实GM端口完成黄金牌设置");
            return reply;
        }
        That(SetGoldCard(1).StartsWith("OK ", StringComparison.Ordinal), "GM黄金牌绝对设为一天接受");
        var shorter = (await Read()).GetProperty("goldCard");
        That(shorter.GetProperty("active").GetBoolean() && shorter.GetProperty("expires").GetInt64() < expires &&
            shorter.GetProperty("expires").GetInt64() > offline.GetProperty("now").GetInt64(),
            "真实GM可缩短已购580较长期限，不被max旧来源顶回");
        That(SetGoldCard(0).StartsWith("OK ", StringComparison.Ordinal), "GM黄金牌清零接受");
        var cleared = (await Read()).GetProperty("goldCard");
        That(!cleared.GetProperty("active").GetBoolean() && cleared.GetProperty("expires").GetInt64() == 0 &&
            cleared.GetProperty("remaining").GetInt32() == 0 && cleared.GetProperty("used").GetInt32() == 3,
            "清零真实禁用58及580来源，保角色当日已用次数");
        That(Convert.ToInt64(fixture.Query("SELECT json_extract(premium_contracts,'$.581') FROM account_wallets WHERE account=$p0",
            fixture.Options.DevelopmentAccount).Single()[0]) == expires + 86400, "GM黄金牌设置不改其他魔王契约服务期限");
        That(SetGoldCard(1).StartsWith("OK ", StringComparison.Ordinal), "清零后可重新开通黄金牌");
        using (var peer = TcpPeer.Open(fixture))
        {
            peer.Select(); peer.Barrier(); PartyDungeonTcpTests.Drain(peer);
            before = Snapshot();
            var online = await Read();
            long actualBuff = Convert.ToInt64(fixture.Query("SELECT buff FROM character_fatigue_battery WHERE character_id=$p0", id).Single()[0]);
            That(online.GetProperty("battery").GetProperty("current").GetInt64() == actualBuff && Snapshot() == before,
                "真实在线owner查询使用当前角色快照，不接管租约或回填旧电量");
            That(SetGoldCard(0).StartsWith("OK ", StringComparison.Ordinal) &&
                !(await Read()).GetProperty("goldCard").GetProperty("active").GetBoolean(),
                "真实在线设置后原owner和权威读态同步清零，不被角色旧快照恢复");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/adventurer-benefit")
            { Content = JsonContent.Create(new { account = fixture.Options.DevelopmentAccount, name = "BenefitsHero", action = "returning-adventurer", confirm = true }) };
            request.Headers.Add("X-GM-Request", "1");
            using var changed = await http.SendAsync(request);
            That(changed.IsSuccessStatusCode, "既有回归设置入口继续正常提交");
            var returning = (await Read()).GetProperty("returning");
            That(returning.GetProperty("active").GetBoolean() && returning.GetProperty("expires").GetInt64() > offline.GetProperty("now").GetInt64(),
                "设置后回读真实账号回归期限，不误用幸运status默认0或旧会员列");
            peer.Barrier();
        }
        using var missing = await http.GetAsync($"/api/characters/{fixture.Options.DevelopmentAccount}/Missing/management-benefits");
        That(missing.StatusCode == HttpStatusCode.BadRequest, "不存在的角色不伪造福利默认成功");
    }
}
