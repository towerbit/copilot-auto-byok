namespace copilot_auto_byok.Services;

/// <summary>
/// 拼接上游地址。提供商既可能配置成 https://host，也可能配置成 https://host/v1，
/// 转发路径同样可能以 /v1 开头，需要避免 /v1/v1 重复。
/// 探测与代理必须共用这段逻辑，否则探测会 404。
/// </summary>
public static class UpstreamUrl
{
    public static string Build(string baseUrl, string path)
    {
        var targetBase = (baseUrl ?? "").TrimEnd('/');
        var normalizedPath = path ?? "";

        if (targetBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) &&
            normalizedPath.StartsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = normalizedPath.Substring("/v1".Length);
        }

        return $"{targetBase}{normalizedPath}";
    }
}
