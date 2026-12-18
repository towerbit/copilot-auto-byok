using Microsoft.EntityFrameworkCore;
using copilot_auto_byok.Models;

namespace copilot_auto_byok.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<ProviderConfigEntity> Providers { get; set; } = null!;
    public DbSet<ApiKeyConfigEntity> ApiKeys { get; set; } = null!;
    public DbSet<AutoCopilotBindingEntity> AutoCopilot { get; set; } = null!;
    public DbSet<ByokEnvConfigEntity> ByokEnv { get; set; } = null!;
    public DbSet<RequestMetricsEntity> RequestMetrics { get; set; } = null!;
    public DbSet<FastPoolItemEntity> FastPoolItems { get; set; } = null!;
    public DbSet<AppSettingEntity> AppSettings { get; set; } = null!;
    public DbSet<ModelCatalogEntity> ModelCatalog { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProviderConfigEntity>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Type).IsRequired().HasMaxLength(50);
            entity.Property(e => e.ApiKey).IsRequired();
            entity.Property(e => e.BaseUrl).IsRequired().HasMaxLength(500);
            entity.Property(e => e.ModelsJson).HasColumnName("Models");
            entity.Property(e => e.Description).HasMaxLength(500);
        });

        modelBuilder.Entity<ApiKeyConfigEntity>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Key).IsRequired();
        });

        modelBuilder.Entity<AutoCopilotBindingEntity>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.OpenAICurrentModel).HasMaxLength(200);
            entity.Property(e => e.OpenAICurrentProviderId).HasMaxLength(50);
            entity.Property(e => e.AnthropicCurrentModel).HasMaxLength(200);
            entity.Property(e => e.AnthropicCurrentProviderId).HasMaxLength(50);
        });

        modelBuilder.Entity<ByokEnvConfigEntity>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ProviderBaseUrl).HasMaxLength(500);
            entity.Property(e => e.ProviderType).HasMaxLength(50);
            entity.Property(e => e.ProviderApiKey);
            entity.Property(e => e.ProviderBearerToken);
            entity.Property(e => e.ProviderWireApi).HasMaxLength(50);
            entity.Property(e => e.ProviderAzureApiVersion).HasMaxLength(100);
            entity.Property(e => e.Model).HasMaxLength(200);
            entity.Property(e => e.ProviderModelId).HasMaxLength(200);
            entity.Property(e => e.ProviderWireModel).HasMaxLength(200);
        });

        modelBuilder.Entity<RequestMetricsEntity>(entity =>
        {
            entity.ToTable("request_metrics");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.RequestId).HasColumnName("request_id").HasMaxLength(64);
            entity.Property(e => e.Timestamp).IsRequired();
            entity.Property(e => e.RequestedModel).HasColumnName("requested_model").IsRequired().HasMaxLength(200);
            entity.Property(e => e.ActualModel).HasColumnName("actual_model").IsRequired().HasMaxLength(200);
            entity.Property(e => e.Provider).IsRequired().HasMaxLength(200);
            entity.Property(e => e.ProviderId).HasColumnName("provider_id").IsRequired().HasMaxLength(50);
            entity.Property(e => e.Protocol).IsRequired().HasMaxLength(50);
            entity.Property(e => e.IsStreaming).HasColumnName("is_streaming");
            entity.Property(e => e.PromptTokens).HasColumnName("prompt_tokens");
            entity.Property(e => e.CompletionTokens).HasColumnName("completion_tokens");
            entity.Property(e => e.TotalTokens).HasColumnName("total_tokens");
            entity.Property(e => e.CachedTokens).HasColumnName("cached_tokens");
            entity.Property(e => e.LatencyMs).HasColumnName("latency_ms");
            entity.Property(e => e.TotalDurationMs).HasColumnName("total_duration_ms");
            entity.Property(e => e.TokensPerSecond).HasColumnName("tokens_per_second");
            entity.Property(e => e.IsCacheHit).HasColumnName("is_cache_hit");
            entity.Property(e => e.StatusCode).HasColumnName("status_code");
            entity.Property(e => e.IsSuccess).HasColumnName("is_success");
            entity.Property(e => e.EstimatedCost).HasColumnName("estimated_cost");
            entity.Property(e => e.Error).HasMaxLength(1000);

            // Optimized indexes for common query patterns
            entity.HasIndex(e => e.Timestamp).HasDatabaseName("idx_timestamp");
            entity.HasIndex(e => e.ActualModel).HasDatabaseName("idx_actual_model");
            entity.HasIndex(e => new { e.Timestamp, e.ActualModel }).HasDatabaseName("idx_timestamp_model");
            entity.HasIndex(e => new { e.Timestamp, e.IsSuccess }).HasDatabaseName("idx_timestamp_success");
            entity.HasIndex(e => new { e.ActualModel, e.Timestamp }).HasDatabaseName("idx_model_timestamp");
        });

        // 候选池：配置与最近一次测速结果同表存放。
        // 注意：PoolService.EnsureSchema() 里有同名原生 DDL 用于老库补齐，两者必须保持一致。
        modelBuilder.Entity<FastPoolItemEntity>(entity =>
        {
            entity.ToTable("FastPoolItems");
            entity.HasKey(e => new { e.ProviderId, e.Model });
            entity.Property(e => e.ProviderId).HasMaxLength(50);
            entity.Property(e => e.Model).HasMaxLength(200);
            entity.Property(e => e.ProviderType).IsRequired().HasMaxLength(50);
            entity.Property(e => e.AddedAt).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(50);
            entity.Property(e => e.LastError).HasMaxLength(1000);
        });

        modelBuilder.Entity<AppSettingEntity>(entity =>
        {
            entity.ToTable("AppSettings");
            entity.HasKey(e => e.SettingKey);
            entity.Property(e => e.SettingKey).HasMaxLength(100);
            entity.Property(e => e.Value).IsRequired();
        });

        // 模型元数据缓存：按模型名全局共享。
        // 注意：ModelCatalogService.EnsureSchema() 里有同名原生 DDL 用于老库补表，两者必须保持一致。
        modelBuilder.Entity<ModelCatalogEntity>(entity =>
        {
            entity.ToTable("ModelCatalog");
            entity.HasKey(e => e.Model);
            entity.Property(e => e.Model).HasMaxLength(200);
            entity.Property(e => e.Type).HasMaxLength(50);
            entity.Property(e => e.ParamSize).HasMaxLength(50);
            entity.Property(e => e.Notes).HasMaxLength(500);
            entity.Property(e => e.UpdatedAt).IsRequired();
        });
    }
}

public class ProviderConfigEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Type { get; set; } = "openai";
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string ModelsJson { get; set; } = "[]";
    public string VisibleModelsJson { get; set; } = "[]";
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public List<string> GetModels() => System.Text.Json.JsonSerializer.Deserialize<List<string>>(ModelsJson) ?? new();
    public void SetModels(List<string> models) => ModelsJson = System.Text.Json.JsonSerializer.Serialize(models);
    public List<string> GetVisibleModels() => System.Text.Json.JsonSerializer.Deserialize<List<string>>(VisibleModelsJson) ?? new();
    public void SetVisibleModels(List<string> models) => VisibleModelsJson = System.Text.Json.JsonSerializer.Serialize(models);
}

public class ApiKeyConfigEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class AutoCopilotBindingEntity
{
    public int Id { get; set; } = 1;
    public string? OpenAICurrentModel { get; set; }
    public string? OpenAICurrentProviderId { get; set; }
    public string? AnthropicCurrentModel { get; set; }
    public string? AnthropicCurrentProviderId { get; set; }
}

public class ByokEnvConfigEntity
{
    public int Id { get; set; } = 1;
    public string ProviderBaseUrl { get; set; } = "";
    public string ProviderType { get; set; } = "openai";
    public string ProviderApiKey { get; set; } = "";
    public string ProviderBearerToken { get; set; } = "";
    public string ProviderWireApi { get; set; } = "completions";
    public string ProviderAzureApiVersion { get; set; } = "";
    public string Model { get; set; } = "auto-copilot";
    public string ProviderModelId { get; set; } = "";
    public string ProviderWireModel { get; set; } = "";
    public int? ProviderMaxPromptTokens { get; set; }
    public int? ProviderMaxOutputTokens { get; set; }
}

public class RequestMetricsEntity
{
    public int Id { get; set; }
    public string RequestId { get; set; } = "";
    public DateTime Timestamp { get; set; }
    public string RequestedModel { get; set; } = "";
    public string ActualModel { get; set; } = "";
    public string Provider { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string Protocol { get; set; } = "";
    public bool IsStreaming { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public int CachedTokens { get; set; }
    public long LatencyMs { get; set; }
    public long TotalDurationMs { get; set; }
    public double TokensPerSecond { get; set; }
    public bool IsCacheHit { get; set; }
    public int StatusCode { get; set; }
    public bool IsSuccess { get; set; }
    public string? Error { get; set; }
    public double EstimatedCost { get; set; }
}

/// <summary>
/// 候选池条目。配置列（ProviderId/Model/ProviderType/Enabled/AddedAt）
/// 与最近一次测速结果列（LastProbeAt 之后）同表存放。
/// </summary>
public class FastPoolItemEntity
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public string ProviderType { get; set; } = "openai";
    public bool Enabled { get; set; } = true;

    /// <summary>手动排序序号（越小越靠前），仅在“手动排序”模式下参与排名。</summary>
    public int ManualOrder { get; set; }

    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastProbeAt { get; set; }
    public int? TtftMs { get; set; }
    public double? Tps { get; set; }

    /// <summary>ok / throttled / timeout / error / misconfigured</summary>
    public string? Status { get; set; }
    public int? HttpStatus { get; set; }
    public string? LastError { get; set; }

    /// <summary>最近 5 次采样（JSON 数组），用于中位数与“数据陈旧”判断。</summary>
    public string? SamplesJson { get; set; }
}

/// <summary>全局键值设置，例如 fast_pool.sortBy.openai。</summary>
public class AppSettingEntity
{
    public string SettingKey { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>模型元数据缓存，按模型名全局共享。</summary>
public class ModelCatalogEntity
{
    public string Model { get; set; } = "";
    public string? Type { get; set; }
    public string? ParamSize { get; set; }
    public string? Notes { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
