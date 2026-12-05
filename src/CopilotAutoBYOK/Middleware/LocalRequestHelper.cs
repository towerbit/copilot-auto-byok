using System.Net;

namespace copilot_auto_byok.Middleware;

internal static class LocalRequestHelper
{
    /// <summary>
    /// 仅当来源 IP 和请求 Host 都是本机回环地址时才视为本机请求。
    /// 同时检查 Host 可避免本机反向代理转发公网流量时被误判为请求而绕过鉴权。
    /// </summary>
    public static bool IsLocal(HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp == null || !IPAddress.IsLoopback(remoteIp))
            return false;

        var host = context.Request.Host.Host;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               (IPAddress.TryParse(host, out var hostIp) && IPAddress.IsLoopback(hostIp));
    }
}
