using System.Text.Json;
using copilot_auto_byok.Data;
using copilot_auto_byok.Models;
using Microsoft.EntityFrameworkCore;

namespace copilot_auto_byok.Services;

public class PoolService : IPoolService
{
    public const string SortByKeyOpenAi = "fast_pool.sortBy.openai";
    public const string SortByKeyAnthropic = "fast_pool.sortBy.anthropic";

    private const int MaxSamples = 5;
    private static readonly TimeSpan StaleThreshold = TimeSpan.FromHours(24);

    // 与 EF 根据实体推导出的 schema 保持一致（列名/类型/主键约束），
    // 否则新装（EnsureCreated）与老库升级（下方 DDL）会得到两套略有差异的表。
    private const string FastPoolItemsDdl = """
        CREATE TABLE IF NOT EXISTS "FastPoolItems" (
            "ProviderId"   TEXT    NOT NULL,
            "Model"        TEXT    NOT NULL,
            "ProviderType" TEXT    NOT NULL DEFAULT 'openai',
            "Enabled"      INTEGER NOT NULL DEFAULT 1,
            "ManualOrder"  INTEGER NOT NULL DEFAULT 0,
            "AddedAt"      TEXT    NOT NULL,
            "LastProbeAt"  TEXT    NULL,
            "TtftMs"       INTEGER NULL,
            "Tps"          REAL    NULL,
            "Status"       TEXT    NULL,
            "HttpStatus"   INTEGER NULL,
            "LastError"    TEXT    NULL,
            "SamplesJson"  TEXT    NULL,
            CONSTRAINT "PK_FastPoolItems" PRIMARY KEY ("ProviderId", "Model")
        );
        """;

    private const string AppSettingsDdl = """
        CREATE TABLE IF NOT EXISTS "AppSettings" (
            "SettingKey" TEXT NOT NULL,
            "Value"      TEXT NOT NULL,
            CONSTRAINT "PK_AppSettings" PRIMARY KEY ("SettingKey")
        );
        """;

    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly IConfigService _configService;
    private readonly ILogger<PoolService> _logger;

    public PoolService(
        IDbContextFactory<AppDbContext> contextFactory,
        IConfigService configService,
        ILogger<PoolService> logger)
    {
        _contextFactory = contextFactory;
        _configService = configService;
        _logger = logger;
    }

    public void EnsureSchema()
    {
        using var context = _contextFactory.CreateDbContext();
        context.Database.ExecuteSqlRaw(FastPoolItemsDdl);
        context.Database.ExecuteSqlRaw(AppSettingsDdl);

        // 老库升级：EnsureCreated 不会给已存在的表补列，这里单独检查 ManualOrder
        var columns = context.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('FastPoolItems')")
            .ToList();
        if (!columns.Any(c => string.Equals(c, "ManualOrder", StringComparison.OrdinalIgnoreCase)))
        {
            context.Database.ExecuteSqlRaw(
                "ALTER TABLE \"FastPoolItems\" ADD COLUMN \"ManualOrder\" INTEGER NOT NULL DEFAULT 0");
            _logger.LogInformation("Added ManualOrder column to FastPoolItems");
        }

        _logger.LogInformation("Fast pool schema ensured");
    }

    // ===== 查询 =====

    public List<PoolItemDto> GetItems(string? providerType = null)
    {
        using var context = _contextFactory.CreateDbContext();
        var query = context.FastPoolItems.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(providerType))
            query = query.Where(x => x.ProviderType == providerType);

        var rows = query.OrderBy(x => x.ManualOrder).ThenBy(x => x.AddedAt).ToList();
        if (rows.Count == 0)
            return new List<PoolItemDto>();

        var providers = _configService.GetProviders()
            .ToDictionary(p => p.Id, p => p, StringComparer.Ordinal);

        var now = DateTime.UtcNow;
        var result = new List<PoolItemDto>(rows.Count);
        foreach (var row in rows)
        {
            var exists = providers.TryGetValue(row.ProviderId, out var provider);
            var dto = new PoolItemDto
            {
                ProviderId = row.ProviderId,
                ProviderName = exists ? provider!.Name : "",
                ProviderType = exists ? provider!.Type : row.ProviderType,
                Model = row.Model,
                Enabled = row.Enabled,
                ManualOrder = row.ManualOrder,
                AddedAt = row.AddedAt,
                LastProbeAt = row.LastProbeAt,
                TtftMs = row.TtftMs,
                Tps = row.Tps,
                // 提供商已被删除时不改写库里的状态，只在展示层标记
                Status = exists ? row.Status : "orphaned",
                HttpStatus = row.HttpStatus,
                LastError = row.LastError,
                Stale = row.LastProbeAt == null || now - row.LastProbeAt.Value > StaleThreshold
            };
            result.Add(dto);
        }

        return result;
    }

    public List<PoolCandidateDto> GetCandidates(string providerType)
    {
        var list = new List<PoolCandidateDto>();

        foreach (var provider in _configService.GetProviders())
        {
            if (!string.Equals(provider.Type, providerType, StringComparison.OrdinalIgnoreCase))
                continue;

            // 与工作台绑定下拉保持一致：严格按 visibleModels 过滤，
            // 空数组表示“用户主动不暴露任何模型”，不回退到 models。
            var visibleSet = new HashSet<string>(provider.VisibleModels ?? new List<string>(), StringComparer.Ordinal);

            foreach (var model in provider.Models ?? new List<string>())
            {
                if (!visibleSet.Contains(model))
                    continue;

                list.Add(new PoolCandidateDto
                {
                    ProviderId = provider.Id,
                    ProviderName = provider.Name,
                    Model = model
                });
            }
        }

        return list;
    }

    public List<PoolProbeState> GetProbeStates(string? providerType = null)
    {
        using var context = _contextFactory.CreateDbContext();
        var query = context.FastPoolItems.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(providerType))
            query = query.Where(x => x.ProviderType == providerType);

        // 先物化再反序列化：DeserializeSamples 无法被 EF 翻译成 SQL
        var rows = query.OrderBy(x => x.ManualOrder).ThenBy(x => x.AddedAt).ToList();

        return rows.Select(x => new PoolProbeState
        {
            ProviderId = x.ProviderId,
            Model = x.Model,
            ProviderType = x.ProviderType,
            Enabled = x.Enabled,
            ManualOrder = x.ManualOrder,
            AddedAt = x.AddedAt,
            LastProbeAt = x.LastProbeAt,
            Status = x.Status,
            TtftMs = x.TtftMs,
            Tps = x.Tps,
            Samples = DeserializeSamples(x.SamplesJson)
        }).ToList();
    }

    // ===== 增删改 =====

    public PoolMutationResult AddItems(IEnumerable<PoolItemRef> items)
    {
        var result = new PoolMutationResult();
        using var context = _contextFactory.CreateDbContext();

        var providers = _configService.GetProviders()
            .ToDictionary(p => p.Id, p => p, StringComparer.Ordinal);

        var existing = context.FastPoolItems.AsNoTracking()
            .Select(x => new { x.ProviderId, x.Model })
            .ToList()
            .Select(x => (x.ProviderId, x.Model))
            .ToHashSet();

        // 新条目追加到对应协议手动顺序的末尾
        var nextOrderByType = context.FastPoolItems.AsNoTracking()
            .Select(x => new { x.ProviderType, x.ManualOrder })
            .ToList()
            .GroupBy(x => x.ProviderType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(x => x.ManualOrder) + 1, StringComparer.Ordinal);

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.ProviderId) || string.IsNullOrWhiteSpace(item.Model))
                continue;

            if (!providers.TryGetValue(item.ProviderId, out var provider))
            {
                result.Skipped.Add($"{item.ProviderId},{item.Model}（提供商不存在）");
                continue;
            }

            if (!provider.Models.Contains(item.Model, StringComparer.Ordinal))
            {
                result.Skipped.Add($"{provider.Name},{item.Model}（模型不在该提供商配置中）");
                continue;
            }

            // 同时起到输入去重的作用
            if (!existing.Add((item.ProviderId, item.Model)))
                continue;

            nextOrderByType.TryGetValue(provider.Type, out var manualOrder);
            nextOrderByType[provider.Type] = manualOrder + 1;

            context.FastPoolItems.Add(new FastPoolItemEntity
            {
                ProviderId = item.ProviderId,
                Model = item.Model,
                ProviderType = provider.Type,
                Enabled = true,
                ManualOrder = manualOrder,
                AddedAt = DateTime.UtcNow
            });
            result.Affected++;
        }

        if (result.Affected > 0)
            context.SaveChanges();

        if (result.Skipped.Count > 0)
            _logger.LogWarning("Skipped {Count} pool items: {Items}", result.Skipped.Count, string.Join("; ", result.Skipped));

        return result;
    }

    public PoolMutationResult RemoveItems(IEnumerable<PoolItemRef> items)
    {
        var result = new PoolMutationResult();
        using var context = _contextFactory.CreateDbContext();

        foreach (var item in items)
        {
            var entity = context.FastPoolItems
                .FirstOrDefault(x => x.ProviderId == item.ProviderId && x.Model == item.Model);
            if (entity == null)
                continue;

            context.FastPoolItems.Remove(entity);
            result.Affected++;
        }

        if (result.Affected > 0)
            context.SaveChanges();

        return result;
    }

    public bool SetEnabled(string providerId, string model, bool enabled)
    {
        using var context = _contextFactory.CreateDbContext();
        var entity = context.FastPoolItems
            .FirstOrDefault(x => x.ProviderId == providerId && x.Model == model);
        if (entity == null)
            return false;

        entity.Enabled = enabled;
        context.SaveChanges();
        return true;
    }

    public bool ReorderItems(string providerType, IEnumerable<PoolItemRef> ordered)
    {
        using var context = _contextFactory.CreateDbContext();
        var rows = context.FastPoolItems
            .Where(x => x.ProviderType == providerType)
            .ToList();
        if (rows.Count == 0)
            return false;

        var map = rows.ToDictionary(x => (x.ProviderId, x.Model));
        var seen = new HashSet<(string, string)>();
        var order = 0;

        // 按前端给出的完整顺序重排；未出现的条目（理论上不会有）保持原有相对顺序排在最后
        foreach (var item in ordered)
        {
            var key = (item.ProviderId, item.Model);
            if (!map.TryGetValue(key, out var entity) || !seen.Add(key))
                continue;

            entity.ManualOrder = order++;
        }

        foreach (var row in rows.OrderBy(x => x.ManualOrder).ThenBy(x => x.AddedAt))
        {
            if (!seen.Contains((row.ProviderId, row.Model)))
                row.ManualOrder = order++;
        }

        context.SaveChanges();
        return true;
    }

    public int SyncProviderItems(ProviderConfig provider)
    {
        using var context = _contextFactory.CreateDbContext();
        var models = new HashSet<string>(provider.Models ?? new List<string>(), StringComparer.Ordinal);
        // VisibleModels 才是候选池的可选范围：模型还在 Models 里但被取消勾选，同样要移出候选池
        var visible = new HashSet<string>(
            (provider.VisibleModels ?? new List<string>()).Where(models.Contains),
            StringComparer.Ordinal);

        var rows = context.FastPoolItems
            .Where(x => x.ProviderId == provider.Id)
            .ToList();

        var removed = 0;
        foreach (var row in rows)
        {
            if (!visible.Contains(row.Model))
            {
                context.FastPoolItems.Remove(row);
                removed++;
                continue;
            }

            // 提供商类型变更时同步，避免候选池分组与路由协议不一致
            row.ProviderType = provider.Type;
        }

        if (rows.Count > 0)
            context.SaveChanges();

        return removed;
    }

    public int RemoveProviderItems(string providerId)
    {
        using var context = _contextFactory.CreateDbContext();
        var rows = context.FastPoolItems
            .Where(x => x.ProviderId == providerId)
            .ToList();
        if (rows.Count == 0)
            return 0;

        context.FastPoolItems.RemoveRange(rows);
        context.SaveChanges();
        return rows.Count;
    }

    // ===== 全局设置 =====

    public string GetSetting(string key, string fallback)
    {
        using var context = _contextFactory.CreateDbContext();
        var row = context.AppSettings.AsNoTracking().FirstOrDefault(x => x.SettingKey == key);
        return string.IsNullOrWhiteSpace(row?.Value) ? fallback : row!.Value;
    }

    public void SetSetting(string key, string value)
    {
        using var context = _contextFactory.CreateDbContext();
        var row = context.AppSettings.FirstOrDefault(x => x.SettingKey == key);
        if (row == null)
            context.AppSettings.Add(new AppSettingEntity { SettingKey = key, Value = value });
        else
            row.Value = value;

        context.SaveChanges();
    }

    // ===== 测速结果 =====

    public void SaveProbeResult(string providerId, string model, ProbeResultSnapshot snapshot)
    {
        using var context = _contextFactory.CreateDbContext();
        var entity = context.FastPoolItems
            .FirstOrDefault(x => x.ProviderId == providerId && x.Model == model);

        // 本轮进行中被移除：直接丢弃结果
        if (entity == null)
            return;

        var now = DateTime.UtcNow;
        entity.LastProbeAt = now;
        entity.Status = snapshot.Status;
        entity.HttpStatus = snapshot.HttpStatus;
        entity.LastError = snapshot.LastError;

        if (!snapshot.KeepPreviousMetrics)
        {
            entity.TtftMs = snapshot.TtftMs;
            entity.Tps = snapshot.Tps;
        }

        if (snapshot.AppendSample)
        {
            var samples = DeserializeSamples(entity.SamplesJson);
            samples.Add(new PoolProbeSample
            {
                T = now,
                Ttft = snapshot.KeepPreviousMetrics ? null : snapshot.TtftMs,
                Tps = snapshot.KeepPreviousMetrics ? null : snapshot.Tps,
                Status = snapshot.Status
            });

            if (samples.Count > MaxSamples)
                samples = samples.Skip(samples.Count - MaxSamples).ToList();

            entity.SamplesJson = JsonSerializer.Serialize(samples);
        }

        context.SaveChanges();
    }

    private static List<PoolProbeSample> DeserializeSamples(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new List<PoolProbeSample>();

        try
        {
            return JsonSerializer.Deserialize<List<PoolProbeSample>>(json) ?? new List<PoolProbeSample>();
        }
        catch
        {
            return new List<PoolProbeSample>();
        }
    }
}
