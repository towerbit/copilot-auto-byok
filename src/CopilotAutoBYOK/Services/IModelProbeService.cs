namespace copilot_auto_byok.Services;

public class ProbeProgress
{
    public bool Running { get; set; }

    /// <summary>已收到取消请求、正在等待在途请求收尾。</summary>
    public bool Cancelling { get; set; }

    public int Done { get; set; }
    public int Total { get; set; }

    /// <summary>本轮针对的类型；null 表示“测全部”。</summary>
    public string? Type { get; set; }
}

public class ProbeStartResult
{
    public bool Started { get; set; }
    public string? Reason { get; set; }
    public int Total { get; set; }
}

public interface IModelProbeService
{
    ProbeProgress GetProgress();

    /// <summary>该类型是否处于“测速中不可增删”的锁定状态。</summary>
    bool IsLocked(string? providerType);

    /// <summary>
    /// 开始一轮测速。
    /// items 非空时只测这些模型（单条"测速 / 恢复"）；providerType 为空表示不限类型。
    /// </summary>
    ProbeStartResult Start(string? providerType, IReadOnlyList<Models.PoolItemRef>? items = null);

    /// <summary>请求取消本轮测速；未在运行时返回 false（幂等，不抛异常）。</summary>
    bool Cancel();
}
