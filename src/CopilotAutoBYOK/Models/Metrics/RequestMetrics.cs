namespace copilot_auto_byok.Models.Metrics;

public class RequestMetrics
{
    public int Id { get; set; }

    /// <summary>与内存请求正文缓存关联的 ID；旧记录可能为空。</summary>
    public string RequestId { get; set; } = "";

    public DateTime Timestamp { get; set; }
    
    // Request info
    public string RequestedModel { get; set; } = "";
    public string ActualModel { get; set; } = "";
    public string Provider { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string Protocol { get; set; } = "";
    public bool IsStreaming { get; set; }
    
    // Token usage
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public int CachedTokens { get; set; }

    // Performance
    public long LatencyMs { get; set; }
    public long TotalDurationMs { get; set; }
    public double TokensPerSecond { get; set; }
    public bool IsCacheHit { get; set; }
    
    // Status
    public int StatusCode { get; set; }
    public bool IsSuccess { get; set; }
    public string? Error { get; set; }
    
    // Cost
    public double EstimatedCost { get; set; }

    /// <summary>仅用于接口返回：该条记录在内存详情缓存中是否仍可查看。</summary>
    public bool HasCachedBody { get; set; }
}
