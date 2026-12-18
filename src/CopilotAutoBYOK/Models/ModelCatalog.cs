namespace copilot_auto_byok.Models;

/// <summary>
/// 模型元数据。按模型名全局缓存，与具体供应商无关。
/// </summary>
public class ModelInfo
{
    public string Model { get; set; } = "";
    public string? Type { get; set; }
    public string? ParamSize { get; set; }
    public string? Notes { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class ModelInfoRequest
{
    public List<string> Models { get; set; } = new();
}

public class ModelInfoQueryResult
{
    public List<ModelInfo> Models { get; set; } = new();
    public List<string> Missing { get; set; } = new();
    public string? Error { get; set; }
}
