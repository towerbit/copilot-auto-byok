namespace copilot_auto_byok.Services;

/// <summary>内存中保留的一条请求/响应正文。</summary>
public class CachedRequestLog
{
    public string Id { get; init; } = "";
    public DateTime Timestamp { get; init; }
    public string RequestBody { get; init; } = "";
    public string ResponseBody { get; init; } = "";
    public bool RequestTruncated { get; init; }
    public bool ResponseTruncated { get; init; }
    public bool IsStreaming { get; init; }
    public int StatusCode { get; init; }
    public bool IsSuccess { get; init; }
}

public interface IRequestLogCache
{
    /// <summary>
    /// 写入最近一次请求的正文。只保留最近 20 条，超出后自动淘汰最旧的一条。
    /// 单条正文最多保留 1MB（UTF-8），超出部分截断。
    /// </summary>
    void Add(
        string id,
        DateTime timestamp,
        string? requestBody,
        string? responseBody,
        bool isStreaming,
        int statusCode,
        bool isSuccess);

    CachedRequestLog? Get(string id);

    bool Contains(string id);
}
