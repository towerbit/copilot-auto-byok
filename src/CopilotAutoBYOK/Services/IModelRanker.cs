namespace copilot_auto_byok.Services;

/// <summary>排名中的一条候选。</summary>
public class RankedModel
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public string ProviderType { get; set; } = "openai";
    public int ManualOrder { get; set; }
    public int? TtftMs { get; set; }
    public double? Tps { get; set; }
    public string? Status { get; set; }
    public DateTime? LastProbeAt { get; set; }
    public DateTime AddedAt { get; set; }

    public bool HasMetrics => TtftMs.HasValue || Tps.HasValue;
}

public class RoutedInfo
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public DateTime At { get; set; }
}

/// <summary>失败类型决定冷却策略。</summary>
public enum ModelFailureKind
{
    /// <summary>429 / 5xx：临时性失败，冷却 30s → 60s → 90s → 120s 递增。</summary>
    Transient,

    /// <summary>401 / 403 / 404：配置问题（key 失效、模型不存在），冷却 10 分钟。</summary>
    Configuration
}

public interface IModelRanker
{
    /// <summary>池子或测速结果发生变化后调用，下一次查询重新从数据库构建。</summary>
    void Invalidate();

    /// <summary>按当前排序模式返回可用候选（已排除禁用、配置错误、冷却中的条目）。</summary>
    IReadOnlyList<RankedModel> GetRanking(string providerType);

    string GetSortBy(string providerType);
    void SetSortBy(string providerType, string sortBy);

    /// <summary>
    /// 请求失败后进入不可用状态。
    /// Transient（429/5xx）：冷却 30s → 60s → 90s → 120s 递增；到期后由恢复探测定夺。
    /// Configuration（401/403/404）：直接<strong>永久降级</strong>（无冷却期），不会自动恢复。
    /// </summary>
    void ReportFailure(string providerId, string model, ModelFailureKind kind);

    /// <summary>请求成功后清零失败计数并解除冷却；不会解除永久降级（需要人工复位）。</summary>
    void ReportSuccess(string providerId, string model);

    /// <summary>配置类失败：永久降级，只能靠测速复位。</summary>
    void Demote(string providerId, string model);

    /// <summary>测速成功：清空冷却、失败计数与永久降级，模型回到正常排名。</summary>
    void ResetDemotion(string providerId, string model);

    /// <summary>是否处于永久降级（界面显示"已降级"）。</summary>
    bool IsDemoted(string providerId, string model);

    bool IsRecovering(string providerId, string model);

    /// <summary>取出冷却已到期、需要做一次恢复探测的模型，并标记为"恢复探测中"（期间不参与路由）。</summary>
    List<(string ProviderId, string Model)> TakeExpiredRecoveries();

    /// <summary>恢复探测结束（成功/失败/取消）时调用，解除"恢复中"标记。</summary>
    void EndRecovery(string providerId, string model);

    void RecordRouted(string providerType, string providerId, string model);
    RoutedInfo? GetLastRouted(string providerType);

    /// <summary>排名为空时给出人类可读的原因，以及最早解冻时间（仅在全部冷却时非空）。</summary>
    (string Message, TimeSpan? RetryAfter) DescribeUnavailable(string providerType);
}
