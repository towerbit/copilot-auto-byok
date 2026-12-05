using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

public interface IPoolService
{
    /// <summary>
    /// 为已存在的数据库补齐 fast-copilot 需要的两张表。
    /// EnsureCreated 只在库不存在时建表，老库升级必须靠这里的原生 DDL。
    /// </summary>
    void EnsureSchema();

    List<PoolItemDto> GetItems(string? providerType = null);

    /// <summary>左列数据源：该 type 下提供商的可见模型。</summary>
    List<PoolCandidateDto> GetCandidates(string providerType);

    PoolMutationResult AddItems(IEnumerable<PoolItemRef> items);
    PoolMutationResult RemoveItems(IEnumerable<PoolItemRef> items);
    bool SetEnabled(string providerId, string model, bool enabled);

    /// <summary>按给定顺序重排某协议下的候选池（只影响该 type）。</summary>
    bool ReorderItems(string providerType, IEnumerable<PoolItemRef> ordered);

    /// <summary>排序模式等全局设置的读写。</summary>
    string GetSetting(string key, string fallback);
    void SetSetting(string key, string value);

    /// <summary>排名组件使用：带原始样本的池状态。</summary>
    List<PoolProbeState> GetProbeStates(string? providerType = null);

    /// <summary>写入一次测速结果。记录已被移除时静默丢弃。</summary>
    void SaveProbeResult(string providerId, string model, ProbeResultSnapshot snapshot);
}
