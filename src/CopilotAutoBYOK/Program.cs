using copilot_auto_byok.Data;
using copilot_auto_byok.Filters;
using copilot_auto_byok.Middleware;
using copilot_auto_byok.Models;
using copilot_auto_byok.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using System.Net;

var builder = WebApplication.CreateBuilder(args);

// Add services
builder.Services.AddMemoryCache();
builder.Services.Configure<BasicAuthOptions>(builder.Configuration.GetSection(BasicAuthOptions.SectionName));
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // OpenAPI 3 规定 header 参数名为 Authorization 的定义必须被忽略（Swagger UI 不会发送），
    // 因此鉴权必须通过 securitySchemes 暴露，让 Authorize 对话框自动生成请求头。
    options.AddSecurityDefinition("BearerAuth", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "API Key",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Description = "本服务的 API Key。输入密钥本身即可，Swagger UI 会自动添加 Bearer 前缀。"
    });
    options.AddSecurityDefinition("ApiKeyAuth", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.ApiKey,
        Name = "x-api-key",
        In = ParameterLocation.Header,
        Description = "Anthropic 兼容方式：用 x-api-key 请求头传递同一个 API Key。"
    });
    options.OperationFilter<HeaderParameterOperationFilter>();
});
// Configure the proxy HttpClient with automatic decompression so upstream
// gzip/deflate/brotli responses are transparently decoded. Without this the
// proxy would forward compressed bytes as if they were plaintext and the
// upstream Content-Encoding header (a content header) would never be passed
// through to the client, corrupting both streaming and non-streaming responses.
builder.Services.AddHttpClient("ProxyClient")
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip |
                                 DecompressionMethods.Deflate |
                                 DecompressionMethods.Brotli
    });
// 测速专用客户端：与代理共用解压设置，但超时完全由 CancellationToken 控制，
// 且不经过 ProxyService / IMetricsService，保证探测流量不进指标库。
builder.Services.AddHttpClient(ModelProbeService.ProbeClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip |
                                 DecompressionMethods.Deflate |
                                 DecompressionMethods.Brotli
    })
    .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// Register EF Core
//var parentDir = Directory.GetParent(builder.Environment.ContentRootPath)?.FullName
//                ?? builder.Environment.ContentRootPath;
//var dbPath = Path.Combine(parentDir, "Data", "app.db");
// 数据库存放位置，恢复到 /app/Data/app.db
var currentDir = Directory.GetCurrentDirectory();
var dataDir = Path.Combine(currentDir, "Data");
var dbPath = Path.Combine(dataDir, "app.db");
Console.WriteLine($"SQLite database path: {dbPath}");
builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

// Register services
builder.Services.AddSingleton<IConfigService, ConfigService>();
// 必须复用同一个实例：AddHostedService<MetricsService>() 会另外创建一个实例，
// 导致 IMetricsService 写入的 channel 与 IHostedService 消费的 channel 不是同一个。
builder.Services.AddSingleton<MetricsService>();
builder.Services.AddSingleton<IMetricsService>(sp => sp.GetRequiredService<MetricsService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MetricsService>());
builder.Services.AddSingleton<LogCleanupService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LogCleanupService>());
builder.Services.AddScoped<IProxyService, ProxyService>();
builder.Services.AddSingleton<IPoolService, PoolService>();
builder.Services.AddSingleton<IModelRanker, ModelRanker>();
builder.Services.AddSingleton<IModelResolver, ModelResolver>();
builder.Services.AddSingleton<IModelCatalogService, ModelCatalogService>();
builder.Services.AddSingleton<IRequestLogCache, RequestLogCache>();
builder.Services.AddScoped<IModelInfoService, ModelInfoService>();
// 同一个实例既作为 IModelProbeService 使用，也作为后台"冷却到期恢复探测"的 HostedService。
builder.Services.AddSingleton<ModelProbeService>();
builder.Services.AddSingleton<IModelProbeService>(sp => sp.GetRequiredService<ModelProbeService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ModelProbeService>());
// 以下代码通过 appsettings.json 配置 "Urls"："http://*:15959" 实现
// // 监听0.0.0.0
// builder.WebHost.ConfigureKestrel(options =>
// {
//     options.ListenAnyIP(15959); // Listen on port 15959
// });

var app = builder.Build();

// Ensure Data directory exists
//var dataDir = Path.Combine(parentDir, "Data");
if (!Directory.Exists(dataDir))
{
    Directory.CreateDirectory(dataDir);
}

// Migrate JSON data to SQLite (one-time)
var configPath = Path.Combine(dataDir, "models.json");
if (File.Exists(configPath))
{
    using var scope = app.Services.CreateScope();
    var configService = scope.ServiceProvider.GetRequiredService<IConfigService>();
    MigrateJsonToSqlite(configPath, configService);
    File.Move(configPath, configPath + ".backup", overwrite: true);
}

// 老库升级：EnsureCreated 只在数据库不存在时建表，新增的候选池表必须靠原生 DDL 补齐。
// 解析 IPoolService 会顺带触发 ConfigService 的 EnsureCreated，顺序有保证。
app.Services.GetRequiredService<IPoolService>().EnsureSchema();
// 老库补表：模型元数据缓存表
app.Services.GetRequiredService<IModelCatalogService>().EnsureSchema();
// 老库补列：request_metrics.RequestId，用于关联内存中的请求/响应正文
app.Services.GetRequiredService<MetricsService>().EnsureSchema();

// Configure HTTP pipeline
app.UseMiddleware<copilot_auto_byok.Middleware.GlobalExceptionMiddleware>();
app.UseCors();
// BASIC 鉴权需放在静态文件之前，才能保护页面；本机请求会自动跳过
app.UseMiddleware<BasicAuthMiddleware>();
app.UseDefaultFiles();
// 单机工具，用协商缓存即可：index.html 禁止存储，避免升级后界面/JS 还是旧的；
// 其余静态资源给 no-cache，浏览器每次用 ETag 校验（命中即 304，开销很小）。
var staticFileOptions = new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var name = ctx.File.Name;
        ctx.Context.Response.Headers["Cache-Control"] =
            name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                ? "no-store, no-cache, must-revalidate"
                : "no-cache";
    }
};
app.UseStaticFiles(staticFileOptions);

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "CopilotAutoBYOK API v1");
    options.RoutePrefix = "swagger";
    options.DocExpansion(Swashbuckle.AspNetCore.SwaggerUI.DocExpansion.None);
    options.InjectJavascript("/js/swagger-ui.js");
});

// Auth middleware
app.UseMiddleware<AuthMiddleware>();

app.UseRouting();
app.MapControllers();

// Fallback to index.html for SPA
app.MapFallbackToFile("/index.html", staticFileOptions);

app.Run();

static void MigrateJsonToSqlite(string configPath, IConfigService configService)
{
    try
    {
        var json = File.ReadAllText(configPath);
        var oldConfig = System.Text.Json.JsonSerializer.Deserialize<AppConfiguration>(json);
        if (oldConfig == null) return;

        foreach (var provider in oldConfig.Providers)
        {
            if (configService.GetProvider(provider.Id) == null)
                configService.AddProvider(provider);
        }

        foreach (var key in oldConfig.ApiKeys)
        {
            var existing = configService.GetApiKeys().FirstOrDefault(k => k.Id == key.Id);
            if (existing == null)
                configService.AddApiKey(key);
        }

        if (!string.IsNullOrWhiteSpace(oldConfig.AutoCopilot.OpenAICurrentModel) ||
            !string.IsNullOrWhiteSpace(oldConfig.AutoCopilot.AnthropicCurrentModel))
        {
            configService.UpdateAutoCopilotBinding(oldConfig.AutoCopilot);
        }

        if (!string.IsNullOrWhiteSpace(oldConfig.ByokEnv.ProviderBaseUrl))
        {
            configService.UpdateByokEnv(oldConfig.ByokEnv);
        }
    }
    catch
    {
        // Ignore migration errors
    }
}

