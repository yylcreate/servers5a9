using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    // 与真实路由共用此委托；默认仅采信当前 Up 网卡地址，并按短周期惰性刷新，避免断网或租约收回后保留旧本机来源。
    internal static Func<HttpContext, RequestDelegate, Task> CreateRequestBoundary(int managementPort, bool clientPages,
        Func<IEnumerable<IPAddress>>? localAddresses = null, Action<string>? reportSnapshotFailure = null,
        TimeProvider? clock = null, TimeSpan? refreshInterval = null)
    {
        var local = new HashSet<IPAddress>();
        var time = clock ?? TimeProvider.System;
        var effectiveRefresh = refreshInterval ?? (localAddresses is null ? TimeSpan.FromSeconds(30) : Timeout.InfiniteTimeSpan);
        bool autoRefresh = managementPort != 0 && effectiveRefresh > TimeSpan.Zero && effectiveRefresh != Timeout.InfiniteTimeSpan;
        object refreshGate = new();
        long lastRefreshTicks = 0;
        bool snapshotFailed = false;
        static IEnumerable<IPAddress> ReadActiveLocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(item => item.Address);
        void RefreshSnapshot(bool initial)
        {
            try
            {
                var updated = (localAddresses?.Invoke() ?? ReadActiveLocalAddresses())
                    .Select(NormalizeAddress)
                    .Where(address => (address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                        && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
                    .ToHashSet();
                Volatile.Write(ref local, updated);
                snapshotFailed = false;
            }
            catch (Exception error) when (error is NetworkInformationException or SocketException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                // Fail-closed：刷新失败时清空已缓存地址集合，仅保留回环与实际监听端点。
                Volatile.Write(ref local, new HashSet<IPAddress>());
                if (initial || !snapshotFailed)
                {
                    snapshotFailed = true;
                    (reportSnapshotFailure ?? Console.Error.WriteLine)("[WARN] [gm_local_addresses_failed] Local interface snapshot unavailable; "
                        + "only loopback and the actual local endpoint remain allowed. " + error.GetType().Name + ": " + error.Message);
                }
            }
            finally
            {
                Volatile.Write(ref lastRefreshTicks, time.GetTimestamp());
            }
        }
        if (managementPort != 0)
            RefreshSnapshot(initial: true);
        return async (context, next) =>
        {
            string host = context.Request.Host.Host;
            var peer = context.Connection.RemoteIpAddress is { } remote ? NormalizeAddress(remote) : null;
            var listener = context.Connection.LocalIpAddress is { } endpoint ? NormalizeAddress(endpoint) : null;
            bool loopback = peer is not null && IPAddress.IsLoopback(peer);
            bool localhost = loopback && string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
            bool listenerHost = IPAddress.TryParse(host, out var address) && NormalizeAddress(address).Equals(listener);
            if (!localhost && !listenerHost)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            bool recharge = context.Request.Path.StartsWithSegments(RechargeRoot.TrimEnd('/'), StringComparison.Ordinal);
            bool clientPath = clientPages && (context.Request.Path.StartsWithSegments("/client", StringComparison.Ordinal) ||
                recharge || context.Request.Path == "/favicon.ico");
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Content-Security-Policy"] = clientPath
                ? "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'"
                : "default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            if (!clientPath)
            {
                if (managementPort == 0)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                bool sameMachine = peer is not null && listener is not null && (loopback || peer.Equals(listener));
                if (!sameMachine && peer is not null && listener is not null)
                {
                    if (autoRefresh && time.GetElapsedTime(Volatile.Read(ref lastRefreshTicks)) >= effectiveRefresh)
                    {
                        lock (refreshGate)
                        {
                            if (time.GetElapsedTime(Volatile.Read(ref lastRefreshTicks)) >= effectiveRefresh)
                                RefreshSnapshot(initial: false);
                        }
                    }
                    sameMachine = Volatile.Read(ref local).Contains(peer);
                }
                if (!sameMachine || context.Connection.LocalPort != managementPort ||
                    (context.Request.Host.Port ?? 80) != context.Connection.LocalPort)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                // 保留充值票据和几何只读POST的原合同；管理来源不能由这些请求头替代证明。
                string? origin = context.Request.Headers.Origin;
                bool geometryQuery = clientPages && HttpMethods.IsPost(context.Request.Method) && context.Request.Path == GeometryBatchRoute;
                if ((!geometryQuery && context.Request.Headers[recharge ? "X-Recharge-Request" : "X-GM-Request"] != "1") ||
                    origin is not null && origin != "http://" + context.Request.Host.Value)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next(context);
        };
    }

    private static IPAddress NormalizeAddress(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
