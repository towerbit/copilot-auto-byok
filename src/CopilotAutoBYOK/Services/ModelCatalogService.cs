using copilot_auto_byok.Data;
using copilot_auto_byok.Models;
using Microsoft.EntityFrameworkCore;

namespace copilot_auto_byok.Services;

public class ModelCatalogService : IModelCatalogService
{
    // 与 EF 根据实体推导出的 schema 保持一致（列名/类型/主键约束），
    // 否则新装（EnsureCreated）与老库升级（下方 DDL）会得到两套略有差异的表。
    private const string ModelCatalogDdl = """
        CREATE TABLE IF NOT EXISTS "ModelCatalog" (
            "Model"     TEXT NOT NULL,
            "Type"      TEXT NULL,
            "ParamSize" TEXT NULL,
            "Notes"     TEXT NULL,
            "UpdatedAt" TEXT NOT NULL,
            CONSTRAINT "PK_ModelCatalog" PRIMARY KEY ("Model")
        );
        """;

    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ILogger<ModelCatalogService> _logger;

    public ModelCatalogService(
        IDbContextFactory<AppDbContext> contextFactory,
        ILogger<ModelCatalogService> logger)
    {
        _contextFactory = contextFactory;
        _logger = logger;
    }

    public void EnsureSchema()
    {
        using var context = _contextFactory.CreateDbContext();
        context.Database.ExecuteSqlRaw(ModelCatalogDdl);
        _logger.LogInformation("Model catalog schema ensured");
    }

    public List<ModelInfo> GetAll()
    {
        using var context = _contextFactory.CreateDbContext();
        return context.ModelCatalog
            .AsNoTracking()
            .OrderBy(e => e.Model)
            .Select(e => new ModelInfo
            {
                Model = e.Model,
                Type = e.Type,
                ParamSize = e.ParamSize,
                Notes = e.Notes,
                UpdatedAt = e.UpdatedAt
            })
            .ToList();
    }

    public List<ModelInfo> Upsert(IEnumerable<ModelInfo> items)
    {
        var incoming = items
            .Where(i => !string.IsNullOrWhiteSpace(i.Model))
            .GroupBy(i => i.Model.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        if (incoming.Count == 0)
            return new();

        using var context = _contextFactory.CreateDbContext();

        // 表很小，整表加载后用大小写不敏感的字典匹配，避免同名不同大小写产生重复行。
        var existing = new Dictionary<string, ModelCatalogEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in context.ModelCatalog.ToList())
            existing[row.Model] = row;

        var saved = new List<ModelInfo>(incoming.Count);

        foreach (var item in incoming)
        {
            var model = TrimTo(item.Model, 200);
            if (string.IsNullOrWhiteSpace(model))
                continue;

            if (!existing.TryGetValue(model, out var entity))
            {
                entity = new ModelCatalogEntity { Model = model };
                context.ModelCatalog.Add(entity);
                existing[model] = entity;
            }

            var type = TrimTo(item.Type, 50);
            var paramSize = TrimTo(item.ParamSize, 50);
            var notes = TrimTo(item.Notes, 500);

            // 新值为空或“未知”时保留旧值，避免一次不完整的查询把已有信息冲掉。
            if (entity.Type == null || HasMeaningfulValue(type))
                entity.Type = type;
            if (entity.ParamSize == null || HasMeaningfulValue(paramSize))
                entity.ParamSize = paramSize;
            if (entity.Notes == null || HasMeaningfulValue(notes))
                entity.Notes = notes;

            entity.UpdatedAt = DateTime.UtcNow;

            saved.Add(new ModelInfo
            {
                Model = entity.Model,
                Type = entity.Type,
                ParamSize = entity.ParamSize,
                Notes = entity.Notes,
                UpdatedAt = entity.UpdatedAt
            });
        }

        context.SaveChanges();
        return saved;
    }

    private static bool HasMeaningfulValue(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        !string.Equals(value, "未知", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(value, "—", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(value, "-", StringComparison.OrdinalIgnoreCase);

    private static string? TrimTo(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
