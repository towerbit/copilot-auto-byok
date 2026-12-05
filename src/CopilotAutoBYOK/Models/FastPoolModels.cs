namespace copilot_auto_byok.Models;

/// <summary>
/// 候选池条目（对外 DTO），承载配置与最近一次测速结果。
/// </summary>
public class PoolItemDto
{
    public string ProviderId { get; set; } = "";
    public string ProviderName { get; set; } = "";
    public string ProviderType { get; set; } = "openai";
    public string Model { get; set; } = "";

    /// <summary>与 /v1/models 及工作台下拉一致的展示形式：providerName,modelName</summary>
    public string Qualified => $"{ProviderName},{Model}";

    public bool Enabled { get; set; } = true;

    /// <summary>手动排序序号（越小越靠前）。</summary>
    public int ManualOrder { get; set; }

    public DateTime AddedAt { get; set; }

    public DateTime? LastProbeAt { get; set; }
    public int? TtftMs { get; set; }
    public double? Tps { get; set; }
    public string? Status { get; set; }
    public int? HttpStatus { get; set; }
    public string? LastError { get; set; }

    /// <summary>数据超过 24 小时或从未测速，界面高亮提示重测。</summary>
    public bool Stale { get; set; }

    /// <summary>已降级：出错后被排除出路由，需要重新测速才能恢复（运行时状态）。</summary>
    public bool Demoted { get; set; }
}

/// <summary>
/// 可加入候选池的模型（左列数据源），口径与工作台绑定下拉完全一致：
/// 该 type 的提供商 × 其 visibleModels 子集。
/// </summary>
public class PoolCandidateDto
{
    public string ProviderId { get; set; } = "";
    public string ProviderName { get; set; } = "";
    public string Model { get; set; } = "";
    public string Qualified => $"{ProviderName},{Model}";
}

/// <summary>标识池中一条记录，用于增删。</summary>
public class PoolItemRef
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
}

public class PoolItemsRequest
{
    public List<PoolItemRef> Items { get; set; } = new();
}

public class PoolEnabledRequest
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public class PoolSortRequest
{
    /// <summary>openai / anthropic</summary>
    public string Type { get; set; } = "openai";

    /// <summary>ttft / tps / manual</summary>
    public string SortBy { get; set; } = "ttft";
}

/// <summary>手动调整候选池顺序：Items 为该协议下模型的完整目标顺序。</summary>
public class PoolReorderRequest
{
    /// <summary>openai / anthropic</summary>
    public string Type { get; set; } = "openai";

    public List<PoolItemRef> Items { get; set; } = new();
}

public class ProbeRequest
{
    /// <summary>openai / anthropic；为空表示测全部。</summary>
    public string? Type { get; set; }

    /// <summary>只测指定模型（用于单条"测速/恢复"）。为空则按 Type 范围测。</summary>
    public List<PoolItemRef>? Items { get; set; }
}

public class PoolMutationResult
{
    public int Affected { get; set; }
    public List<string> Skipped { get; set; } = new();
}

/// <summary>测速结果快照，由探测服务产出、由 PoolService 负责落库。</summary>
public class ProbeResultSnapshot
{
    public string Status { get; set; } = "ok";
    public int? TtftMs { get; set; }
    public double? Tps { get; set; }
    public int? HttpStatus { get; set; }
    public string? LastError { get; set; }

    /// <summary>
    /// true 表示本次没有拿到有效指标（如 429），只更新状态与时间，保留上一轮的 TTFT/TPS。
    /// </summary>
    public bool KeepPreviousMetrics { get; set; }

    /// <summary>被用户取消或进程退出而中断的条目应设为 false，避免污染历史样本。</summary>
    public bool AppendSample { get; set; } = true;
}

/// <summary>单次采样，用于最近 N 次的中位数计算。</summary>
public class PoolProbeSample
{
    public DateTime T { get; set; }
    public int? Ttft { get; set; }
    public double? Tps { get; set; }
    public string? Status { get; set; }
}

/// <summary>供排名组件使用的内部状态（含原始样本）。</summary>
public class PoolProbeState
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public string ProviderType { get; set; } = "openai";
    public bool Enabled { get; set; }
    public int ManualOrder { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime? LastProbeAt { get; set; }
    public string? Status { get; set; }
    public int? TtftMs { get; set; }
    public double? Tps { get; set; }
    public List<PoolProbeSample> Samples { get; set; } = new();
}
