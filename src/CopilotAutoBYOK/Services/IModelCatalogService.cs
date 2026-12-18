using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

public interface IModelCatalogService
{
    /// <summary>老库升级：EnsureCreated 不会给已存在的数据库补新表，这里用原生 DDL 补齐。</summary>
    void EnsureSchema();

    List<ModelInfo> GetAll();

    /// <summary>
    /// 按模型名 upsert；已缓存的有效信息不会被一次“未知”结果覆盖。
    /// 返回合并后的最终值，供调用方回填界面，避免界面显示“未知”而库里仍是旧值。
    /// </summary>
    List<ModelInfo> Upsert(IEnumerable<ModelInfo> items);
}
