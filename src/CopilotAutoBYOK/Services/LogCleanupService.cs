using copilot_auto_byok.Data;
using Microsoft.EntityFrameworkCore;

namespace copilot_auto_byok.Services;

/// <summary>
/// 后台定期清理过期请求日志（默认保留 30 天）。
/// 这里刻意不用 System.Threading.Timer + async void 回调：那种写法在宿主关闭时
/// 无法等待在飞的回调，异常会逃到线程池并触发 FailFast（SIGABRT，Linux 下产 core）。
/// </summary>
public class LogCleanupService : IHostedService, IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ILogger<LogCleanupService> _logger;
    private readonly IConfiguration _configuration;
    private readonly CancellationTokenSource _loopCts = new();
    private Task? _loopTask;

    public LogCleanupService(
        IDbContextFactory<AppDbContext> contextFactory,
        ILogger<LogCleanupService> logger,
        IConfiguration configuration)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _configuration = configuration;
    }

    private int RetentionDays =>
        _configuration.GetValue<int>("LogRetentionDays", 30);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Log cleanup service started, retention: {Days} days", RetentionDays);

        _loopTask = Task.Run(() => CleanupLoopAsync(_loopCts.Token), CancellationToken.None);

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Log cleanup service stopping");

        _loopCts.Cancel();

        // 必须等在飞的清理退出：否则宿主继续往下 disposing DI 容器，
        // 而清理还在用 _contextFactory / _logger。
        if (_loopTask != null)
        {
            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch
            {
                // 关闭超时/取消都忽略，不阻塞停机
            }
        }
    }

    /// <summary>
    /// 手动触发清理过期日志，返回删除的记录数。
    /// </summary>
    public async Task<int> CleanupAsync()
    {
        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);

        using var context = await _contextFactory.CreateDbContextAsync();
        var deleted = await context.RequestMetrics
            .Where(r => r.Timestamp < cutoff)
            .ExecuteDeleteAsync();

        if (deleted > 0)
        {
            _logger.LogInformation("Cleaned up {Count} log records older than {Cutoff}", deleted, cutoff);
        }

        return deleted;
    }

    /// <summary>
    /// 执行 VACUUM 压缩数据库文件，回收已删除数据占用的磁盘空间。
    /// </summary>
    public async Task<long> VacuumAsync()
    {
        using var context = await _contextFactory.CreateDbContextAsync();
        var connStr = context.Database.GetConnectionString() ?? "";
        var sourcePrefix = "Data Source=";
        var idx = connStr.IndexOf(sourcePrefix, StringComparison.OrdinalIgnoreCase);
        var filePath = idx >= 0 ? connStr[(idx + sourcePrefix.Length)..].Trim() : null;

        long sizeBefore = filePath != null && System.IO.File.Exists(filePath)
            ? new System.IO.FileInfo(filePath).Length : 0;

        await context.Database.ExecuteSqlRawAsync("VACUUM");

        long sizeAfter = filePath != null && System.IO.File.Exists(filePath)
            ? new System.IO.FileInfo(filePath).Length : 0;

        var freed = sizeBefore - sizeAfter;
        _logger.LogInformation("Database VACUUM completed, size: {Before} -> {After} bytes, freed: {Freed} bytes",
            sizeBefore, sizeAfter, freed);
        return freed;
    }

    /// <summary>
    /// 启动 1 分钟后做首次清理，之后每 24 小时一次。
    /// 用 while + Task.Delay 代替原来的 Timer + async void：Timer 回调签名是 void，
    /// 里面的异常没有任何人接得住；一旦它在宿主关闭后继续在已释放的 DI 容器上跑，
    /// 异常会逃到线程池，运行时会直接 FailFast → abort() → SIGABRT（并产 core）。
    /// </summary>
    private async Task CleanupLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), token);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await CleanupAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to clean up old log records");
                }

                await Task.Delay(TimeSpan.FromHours(24), token);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            // 兜底：连 LogError 本身都可能在关闭期抛（LoggerFactory 已释放），
            // 这里必须吞掉，绝不让异常逃出后台任务。
            try
            {
                _logger.LogError(ex, "Log cleanup loop terminated unexpectedly");
            }
            catch
            {
                // ignored
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _loopCts.Cancel();

            // 已经走过 StopAsync 时这里瞬间返回；未走 StopAsync（异常退出路径）时
            // 给 1 秒收尾，避免在清理还引用着令牌源的情况下把它释放掉。
            try
            {
                _loopTask?.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // 关闭期异常忽略
            }
        }
        finally
        {
            _loopCts.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
