using System.Security.Cryptography;
using System.Text;
using copilot_auto_byok.Models;
using Microsoft.Extensions.Options;

namespace copilot_auto_byok.Middleware;

public class BasicAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<BasicAuthMiddleware> _logger;
    private readonly BasicAuthOptions _options;

    public BasicAuthMiddleware(RequestDelegate next, ILogger<BasicAuthMiddleware> logger, IOptions<BasicAuthOptions> options)
    {
        _next = next;
        _logger = logger;
        _options = options.Value;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // 本机请求（127.0.0.1 / ::1）完全跳过 BASIC 鉴权，避免把自己锁在外面
        var remoteIp = context.Connection.RemoteIpAddress;
        if (LocalRequestHelper.IsLocal(context))
        {
            await _next(context);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;

        // 普通 API 请求由 AuthMiddleware 的 Bearer 密钥机制保护，不走 BASIC；
        // /api/keys 会返回完整密钥，必须和页面一样受 BASIC 保护
        var isKeysEndpoint = path.StartsWith("/api/keys", StringComparison.OrdinalIgnoreCase);
        if (!isKeysEndpoint &&
            (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)))
        {
            await _next(context);
            return;
        }

        if (!_options.Enabled ||
            string.IsNullOrWhiteSpace(_options.Username) ||
            string.IsNullOrWhiteSpace(_options.Password))
        {
            await _next(context);
            return;
        }

        if (IsAuthenticated(context))
        {
            await _next(context);
            return;
        }

        _logger.LogDebug("BASIC auth failed for {Path} from {RemoteIp}", path, remoteIp);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers["WWW-Authenticate"] = "Basic realm=\"CopilotAutoBYOK\", charset=\"UTF-8\"";
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("401 Unauthorized");
    }

    private bool IsAuthenticated(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
            var separatorIndex = decoded.IndexOf(':');
            if (separatorIndex < 0) return false;

            var username = decoded[..separatorIndex];
            var password = decoded[(separatorIndex + 1)..];

            return FixedTimeEquals(username, _options.Username) &&
                   FixedTimeEquals(password, _options.Password);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool FixedTimeEquals(string provided, string expected)
    {
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided),
            Encoding.UTF8.GetBytes(expected));
    }
}
