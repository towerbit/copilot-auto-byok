using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

public interface IModelInfoService
{
    /// <summary>
    /// 通过 auto-copilot 批量查询模型元数据。单次最多 50 个模型，调用方负责分片。
    /// 查询成功后会把结果写入 ModelCatalog。
    /// </summary>
    Task<ModelInfoQueryResult> QueryAsync(
        IReadOnlyList<string> models,
        CancellationToken cancellationToken = default);
}
