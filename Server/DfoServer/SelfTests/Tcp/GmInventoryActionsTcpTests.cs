using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class GmInventoryActionsTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        await using var fixture = new TcpTestFixture(source with { GmWebPort = port },
            Path.Combine(root, "gm-inventory-live"), resources: resources);
        await fixture.StartAsync();
        using var peer = TcpPeer.Open(fixture);
        peer.Create("GmInventory");
        peer.Select();
        peer.Barrier();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) };
        async Task<(HttpStatusCode Status, JsonElement Body)> Sort(bool returnFirst)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/items/sort")
            {
                Content = JsonContent.Create(new { account = "10000", name = "GmInventory", characterId = peer.Id,
                    container = 0, confirm = true, returnFirst })
            };
            request.Headers.Add("X-GM-Request", "1");
            using var response = await http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }
        string before = fixture.Snapshot();
        var refused = await Sort(false);
        That(refused.Status == HttpStatusCode.BadRequest && fixture.Snapshot() == before,
            "真实在线整理未确认小退时拒绝，持久资产不变");
        peer.Barrier();
        var accepted = await Sort(true);
        That(accepted.Status == HttpStatusCode.OK && accepted.Body.GetProperty("ok").GetBoolean() &&
            accepted.Body.GetProperty("data").GetProperty("returned").GetBoolean() &&
            accepted.Body.GetProperty("data").GetProperty("characterId").GetInt32() == peer.Id,
            "真实HTTP小退经原连接命令闸门完成后才返回管理提交回执");
        peer.Expect(1, 7, [1]);
        That(peer.Expect(0, 2).Body.Length > 0, "真实小退按原协议刷新选角名册，不断开原连接");
        peer.Select();
        peer.Barrier();
        That((await Sort(false)).Status == HttpStatusCode.BadRequest,
            "重新入城后管理入口仍识别在线阶段，不沿用上次小退许可");
    }
}
