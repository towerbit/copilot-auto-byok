using copilot_auto_byok.Services;
using Microsoft.Extensions.Caching.Memory;

namespace copilot_auto_byok.Middleware;

public class AuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<AuthMiddleware> _logger;
    private readonly IMemoryCache _cache;
    private const string CacheKey = "valid_api_keys";
    private static readonly TimeSpan CacheExpiration = TimeSpan.FromMinutes(2);

    public AuthMiddleware(RequestDelegate next, ILogger<AuthMiddleware> logger, IMemoryCache cache)
    {
        _next = next;
        _logger = logger;
        _cache = cache;
    }

    public async Task InvokeAsync(HttpContext context, IConfigService configService)
    {
        var path = context.Request.Path.Value ?? "";

        // 本机（127.0.0.1 / ::1）请求不检查 API 密钥，避免把自己锁在外面
        if (LocalRequestHelper.IsLocal(context))
        {
            await _next(context);
            return;
        }

        // Skip auth for static files, admin API, and fallback routes
        if (path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var apiKeys = GetCachedApiKeys(configService);
        if (apiKeys.Count == 0)
        {
            // No keys configured — setup mode, allow all
            await _next(context);
            return;
        }

        // Swagger UI 的 Authorize 会发送 "Bearer <key>"；Anthropic 兼容客户端发送 "x-api-key"。
        // 也兼容直接把密钥填进 Authorization 头（不带 Bearer 前缀）的情况。
        var authHeader = context.Request.Headers.Authorization.ToString();
        var providedKey = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader["Bearer ".Length..].Trim()
            : authHeader.Trim();

        if (string.IsNullOrEmpty(providedKey) &&
            context.Request.Headers.TryGetValue("x-api-key", out var apiKeyHeader))
        {
            providedKey = apiKeyHeader.ToString().Trim();
        }

        if (string.IsNullOrEmpty(providedKey))
        {
            context.Response.StatusCode = 401;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"error\":{\"message\":\"Missing API key. Use Authorization: Bearer <key> or x-api-key: <key>\",\"type\":\"auth_error\"}}");
            return;
        }

        var isValid = apiKeys.Contains(providedKey);

        if (!isValid)
        {
            _logger.LogDebug("Invalid API key attempted from {RemoteIp}", context.Connection.RemoteIpAddress);
            context.Response.StatusCode = 403;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"error\":{\"message\":\"Invalid API key\",\"type\":\"auth_error\"}}");
            return;
        }

        await _next(context);
    }

    private HashSet<string> GetCachedApiKeys(IConfigService configService)
    {
        if (_cache.TryGetValue(CacheKey, out HashSet<string>? cached))
            return cached ?? new();

        var keys = configService.GetApiKeys();
        var keySet = new HashSet<string>(keys.Select(k => k.Key));

        _cache.Set(CacheKey, keySet, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = CacheExpiration,
            Size = 1
        });

        return keySet;
    }
}
