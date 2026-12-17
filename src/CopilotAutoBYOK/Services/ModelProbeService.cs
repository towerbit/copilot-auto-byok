using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

/// <summary>
/// 候选池测速。支持手动触发（POST /api/pool/probe）与"冷却到期后的恢复探测"。
/// 不做全池定时测速：后台只扫描内存中冷却已到期的条目，没有就不碰数据库、不发请求。
/// 请求直接打到上游，完全不经过代理与指标管道，因此不会污染 request_metrics。
/// 指标定义：TTFT = 首个非空内容块的到达时间；TPS = 输出 token / (末块时间 - 首块时间)。
/// </summary>
public class ModelProbeService : IModelProbeService, IHostedService, IDisposable
{
    public const string ProbeClientName = "ProbeClient";

    private const int MaxConcurrency = 8;
    private const int MaxConcurrencyPerProvider = 2;
    private const int ProbeTimeoutSeconds = 30;
    // 探测让模型做简短自我介绍，输出通常几十到上百 token，
    // 既满足 TPS 采样下限（16 token），也保证 content 非空；512 足够且成本可控。
    private const int MaxOutputTokens = 512;

    /// <summary>恢复探测的扫描间隔：只查内存，命中才真正发请求。</summary>
    private static readonly TimeSpan RecoveryScanInterval = TimeSpan.FromSeconds(10);

    /// <summary>输出 token 少于该值时 TPS 误差过大，不采信（TTFT 仍然有效）。</summary>
    private const int MinTokensForTps = 16;

    private readonly IPoolService _poolService;
    private readonly IConfigService _configService;
    private readonly IModelRanker _ranker;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ModelProbeService> _logger;

    // 全局互斥：同一时刻只允许一轮测速，避免并发翻倍触发上游限流
    private readonly SemaphoreSlim _mutex = new(1, 1);

    private volatile bool _running;
    private volatile bool _cancelling;
    private volatile string? _runningType;
    private int _done;
    private int _total;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _recoveryLoopCts;
    private Task? _recoveryLoopTask;
    // 在飞的测速轮：原先只 _ = Task.Run(...) 丢掉了引用，关闭时无从等待
    private Task? _roundTask;

    public ModelProbeService(
        IPoolService poolService,
        IConfigService configService,
        IModelRanker ranker,
        IHttpClientFactory httpClientFactory,
        IHostApplicationLifetime lifetime,
        ILogger<ModelProbeService> logger)
    {
        _poolService = poolService;
        _configService = configService;
        _ranker = ranker;
        _httpClientFactory = httpClientFactory;
        _lifetime = lifetime;
        _logger = logger;
    }

    public ProbeProgress GetProgress() => new()
    {
        Running = _running,
        Cancelling = _cancelling,
        Done = Volatile.Read(ref _done),
        Total = Volatile.Read(ref _total),
        Type = _runningType
    };

    public bool IsLocked(string? providerType)
    {
        if (!_running)
            return false;

        var runningType = _runningType;

        // 正在测全部 → 两个类型都锁
        if (string.IsNullOrEmpty(runningType))
            return true;

        // 正在测某个类型 → 只有该类型被锁
        if (string.IsNullOrEmpty(providerType))
            return true;

        return string.Equals(runningType, providerType, StringComparison.OrdinalIgnoreCase);
    }

    public ProbeStartResult Start(string? providerType, IReadOnlyList<PoolItemRef>? items = null)
    {
        var type = string.IsNullOrWhiteSpace(providerType) ? null : providerType.Trim().ToLowerInvariant();

        if (!_mutex.Wait(0))
            return new ProbeStartResult { Started = false, Reason = "已有测速正在进行" };

        List<PoolProbeState> targets;
        var lockType = type;

        try
        {
            // 手动测速完全由用户驱动，不做 misconfigured 退避：
            // 用户修好 key 后点一次就应该立刻重测，而不是被跳过。
            var states = _poolService.GetProbeStates(type);

            if (items is { Count: > 0 })
            {
                // 指定模型测速：不要求 Enabled，方便单独"恢复"一条降级/禁用的模型
                var keys = items.Select(i => (i.ProviderId, i.Model)).ToHashSet();
                targets = states.Where(x => keys.Contains((x.ProviderId, x.Model))).ToList();

                // 锁定范围收敛到实际类型，避免只测 anthropic 却把 openai 也锁了
                var types = targets
                    .Select(t => t.ProviderType)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                lockType = types.Count == 1 ? types[0].ToLowerInvariant() : null;
            }
            else
            {
                targets = states.Where(x => x.Enabled).ToList();
            }
        }
        catch
        {
            _mutex.Release();
            throw;
        }

        if (targets.Count == 0)
        {
            _mutex.Release();
            return new ProbeStartResult { Started = false, Reason = "没有可测速的模型" };
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);

        Volatile.Write(ref _done, 0);
        Volatile.Write(ref _total, targets.Count);
        _runningType = lockType;
        _cancelling = false;
        _cts = cts;
        _running = true;

        // 保留 Task 引用，StopAsync/Dispose 才能等这一轮真正退出
        _roundTask = Task.Run(() => RunAsync(targets, cts));

        _logger.LogInformation("Probe round started: type={Type}, targets={Count}", type ?? "all", targets.Count);
        return new ProbeStartResult { Started = true, Total = targets.Count };
    }

    public bool Cancel()
    {
        var cts = _cts;
        if (!_running || cts == null)
            return false;

        _cancelling = true;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 本轮刚好结束，忽略
        }

        _logger.LogInformation("Probe round cancellation requested");
        return true;
    }

    // ===== 内部 =====

    private async Task RunAsync(List<PoolProbeState> targets, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var providers = _configService.GetProviders()
                .ToDictionary(p => p.Id, p => p, StringComparer.Ordinal);

            var providerGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

            await Parallel.ForEachAsync(
                targets,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxConcurrency,
                    CancellationToken = token
                },
                async (item, ct) =>
                {
                    var gate = providerGates.GetOrAdd(item.ProviderId, _ => new SemaphoreSlim(MaxConcurrencyPerProvider));
                    await gate.WaitAsync(ct);
                    try
                    {
                        await ProbeItemAsync(item, providers, ct);
                    }
                    finally
                    {
                        gate.Release();
                        Interlocked.Increment(ref _done);
                    }
                });
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Probe round cancelled after {Done}/{Total}", Volatile.Read(ref _done), Volatile.Read(ref _total));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Probe round failed");
        }
        finally
        {
            _running = false;
            _cancelling = false;
            _runningType = null;
            _cts = null;
            cts.Dispose();

            // 取消时已完成的部分仍然是有效数据，同样需要刷新排名
            _ranker.Invalidate();
            _mutex.Release();

            _logger.LogInformation("Probe round finished: done={Done}/{Total}", Volatile.Read(ref _done), Volatile.Read(ref _total));
        }
    }

    private async Task ProbeItemAsync(
        PoolProbeState item,
        Dictionary<string, ProviderConfig> providers,
        CancellationToken token)
    {
        if (!providers.TryGetValue(item.ProviderId, out var provider))
        {
            _logger.LogWarning("Probe skipped: provider {ProviderId} no longer exists", item.ProviderId);
            return;
        }

        if (string.IsNullOrWhiteSpace(provider.ApiKey) || string.IsNullOrWhiteSpace(provider.BaseUrl))
        {
            _logger.LogWarning("Probe skipped: provider {Provider} has no api key or base url", provider.Name);
            return;
        }

        // 本次是否为"冷却到期后的恢复探测"：决定失败时要不要重新排冷却
        var recovering = _ranker.IsRecovering(item.ProviderId, item.Model);

        try
        {
            var snapshot = await ProbeOneAsync(provider, item.Model, token);
            if (snapshot == null)
                return;

            _poolService.SaveProbeResult(item.ProviderId, item.Model, snapshot);

            var ok = string.Equals(snapshot.Status, "ok", StringComparison.OrdinalIgnoreCase);
            var misconfigured = string.Equals(snapshot.Status, "misconfigured", StringComparison.OrdinalIgnoreCase);

            if (ok)
            {
                // 探测成功 = 模型恢复：解除冷却与降级（手动测速也是用这条路径复位）
                _ranker.ResetDemotion(item.ProviderId, item.Model);
            }
            else if (misconfigured)
            {
                // 认证失败 / 模型不存在：永久降级，不再自动探测
                _ranker.Demote(item.ProviderId, item.Model);
            }
            else if (recovering)
            {
                // 恢复探测失败（仍是 429/5xx/超时）：继续冷却，冷却时长按失败次数递增
                _ranker.ReportFailure(item.ProviderId, item.Model, ModelFailureKind.Transient);
            }

            _logger.LogInformation(
                "Probe {Provider},{Model}: status={Status}, ttft={Ttft}ms, tps={Tps}",
                provider.Name, item.Model, snapshot.Status, snapshot.TtftMs, snapshot.Tps);
        }
        catch (OperationCanceledException)
        {
            // 用户取消或在途请求被中断：不写库，保留上一轮结果
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Probe failed for {Provider},{Model}", provider.Name, item.Model);
        }
        finally
        {
            // 无论结果如何都要解除"恢复中"标记（未得出结论时这里会补一个最小冷却，避免空转）
            _ranker.EndRecovery(item.ProviderId, item.Model);
        }
    }

    private async Task<ProbeResultSnapshot?> ProbeOneAsync(ProviderConfig provider, string model, CancellationToken token)
    {
        var attempt = await SendProbeAsync(provider, model, includeStreamOptions: true, token);

        // 部分中转不认 stream_options，回退一次（TPS 改用 delta 计数估算）
        if (attempt.Snapshot.HttpStatus == 400 &&
            attempt.ErrorBody != null &&
            attempt.ErrorBody.Contains("stream_options", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Provider {Provider} rejected stream_options, retrying without it", provider.Name);
            attempt = await SendProbeAsync(provider, model, includeStreamOptions: false, token);
        }

        return attempt.Snapshot;
    }

    private async Task<ProbeAttempt> SendProbeAsync(
        ProviderConfig provider,
        string model,
        bool includeStreamOptions,
        CancellationToken token)
    {
        var isAnthropic = string.Equals(provider.Type, "anthropic", StringComparison.OrdinalIgnoreCase);
        var url = UpstreamUrl.Build(provider.BaseUrl, isAnthropic ? "/v1/messages" : "/v1/chat/completions");
        var body = BuildProbeBody(model, isAnthropic, includeStreamOptions);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(ProbeTimeoutSeconds));
        var ct = timeoutCts.Token;

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

            if (isAnthropic)
            {
                request.Headers.TryAddWithoutValidation("x-api-key", provider.ApiKey);
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.ApiKey);
            }

            var client = _httpClientFactory.CreateClient(ProbeClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await ReadBodySafeAsync(response, ct);
                return new ProbeAttempt(ClassifyFailure(status, errorBody), errorBody);
            }

            var (ttft, tps, hasContent, streamError) = await ReadStreamMetricsAsync(response, isAnthropic, stopwatch, ct);

            if (!hasContent)
            {
                return new ProbeAttempt(new ProbeResultSnapshot
                {
                    Status = "error",
                    HttpStatus = status,
                    KeepPreviousMetrics = false,
                    LastError = streamError ?? "流中没有内容块（可能是 200 + 空响应或流内错误）"
                }, null);
            }

            return new ProbeAttempt(new ProbeResultSnapshot
            {
                Status = "ok",
                HttpStatus = status,
                TtftMs = ttft,
                Tps = tps,
                KeepPreviousMetrics = false
            }, null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // 自身超时（不是用户取消）
            return new ProbeAttempt(new ProbeResultSnapshot
            {
                Status = "timeout",
                KeepPreviousMetrics = false,
                LastError = $"超过 {ProbeTimeoutSeconds} 秒未完成"
            }, null);
        }
        catch (HttpRequestException ex)
        {
            return new ProbeAttempt(new ProbeResultSnapshot
            {
                Status = "error",
                KeepPreviousMetrics = false,
                LastError = ex.Message
            }, null);
        }
    }

    /// <summary>
    /// 逐行读取 SSE，返回 (TTFT, TPS, 是否有内容)。
    /// TTFT 取首个非空内容块，不能用首字节——很多网关会先发 role/注释行。
    /// </summary>
    private static async Task<(int? ttft, double? tps, bool hasContent, string? streamError)> ReadStreamMetricsAsync(
        HttpResponseMessage response,
        bool isAnthropic,
        Stopwatch stopwatch,
        CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        long firstContentAt = -1;
        long lastContentAt = -1;
        var contentChunks = 0;
        int? usageTokens = null;
        string? streamError = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(token);
            if (line == null)
                break;

            if (line.Length == 0 || line[0] == ':')
                continue;

            // 只看 data: 行，event:/id: 之类的直接跳过
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line.AsSpan(5).Trim().ToString();
            if (data.Length == 0)
                continue;

            if (data == "[DONE]")
                break;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;

                // 中转常在 200 响应里塞 error 事件，必须当成失败，不能笼统报"没有内容块"
                if (TryGetStreamError(root, out var errorMessage))
                {
                    streamError = errorMessage;
                    break;
                }

                if (ContainsContent(root, isAnthropic))
                {
                    var now = stopwatch.ElapsedMilliseconds;
                    if (firstContentAt < 0)
                        firstContentAt = now;
                    lastContentAt = now;
                    contentChunks++;
                }

                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    var tokenName = isAnthropic ? "output_tokens" : "completion_tokens";
                    if (usage.TryGetProperty(tokenName, out var value) && value.TryGetInt32(out var count))
                        usageTokens = count;
                }
            }
            catch (JsonException)
            {
                // 单个事件解析失败不影响整体
            }
        }

        if (streamError != null)
            return (null, null, false, streamError);

        if (firstContentAt < 0)
            return (null, null, false, null);

        // 没有 usage 时用内容块数量粗略估算（少数中转不返回 usage）
        var tokens = usageTokens ?? contentChunks;
        double? tps = null;
        if (tokens >= MinTokensForTps && lastContentAt > firstContentAt)
            tps = Math.Round(tokens / ((lastContentAt - firstContentAt) / 1000.0), 2);

        return ((int)firstContentAt, tps, true, null);
    }

    private static bool ContainsContent(JsonElement root, bool isAnthropic)
    {
        if (isAnthropic)
        {
            // content_block_delta 的 text_delta 和 thinking_delta 都算有效输出
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "content_block_delta")
                return false;

            if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                return false;

            var deltaType = delta.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            if (deltaType == "thinking_delta")
                return HasNonEmptyString(delta, "thinking");
            if (deltaType != null && deltaType != "text_delta")
                return false;

            return HasNonEmptyString(delta, "text");
        }

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var choice in choices.EnumerateArray())
        {
            if (choice.TryGetProperty("delta", out var delta) &&
                delta.ValueKind == JsonValueKind.Object &&
                (HasNonEmptyString(delta, "content") ||
                 HasNonEmptyString(delta, "reasoning_content") ||
                 HasNonEmptyString(delta, "reasoning")))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNonEmptyString(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var value) &&
               value.ValueKind == JsonValueKind.String &&
               !string.IsNullOrEmpty(value.GetString());
    }

    private static bool TryGetStreamError(JsonElement root, out string? message)
    {
        message = null;

        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            message = ReadErrorMessage(error) ?? "上游流内错误";

        if (message == null &&
            root.TryGetProperty("type", out var type) &&
            type.ValueKind == JsonValueKind.String &&
            type.GetString() == "error")
        {
            message = root.TryGetProperty("error", out var nested) ? ReadErrorMessage(nested) : null;
            message ??= "上游流内 error 事件";
        }

        return message != null;
    }

    private static string? ReadErrorMessage(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
            return error.GetString();

        if (error.ValueKind == JsonValueKind.Object &&
            error.TryGetProperty("message", out var message) &&
            message.ValueKind == JsonValueKind.String)
            return message.GetString();

        return null;
    }

    private static string BuildProbeBody(string model, bool isAnthropic, bool includeStreamOptions)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new Dictionary<string, object> { ["role"] = "user", ["content"] = "introduce yourself" }
            },
            // Anthropic 的 max_tokens 必填；推理模型需要足够预算才能给出可判定的输出
            ["max_tokens"] = MaxOutputTokens,
            ["stream"] = true
        };

        // 不传 temperature：推理类模型经常拒绝
        if (!isAnthropic && includeStreamOptions)
            payload["stream_options"] = new Dictionary<string, object> { ["include_usage"] = true };

        return JsonSerializer.Serialize(payload);
    }

    private static ProbeResultSnapshot ClassifyFailure(int status, string? errorBody)
    {
        var snapshot = new ProbeResultSnapshot
        {
            HttpStatus = status,
            LastError = Truncate(errorBody, 500)
        };

        switch (status)
        {
            case 429:
                // 限流不是模型的问题：保留上一次的 TTFT/TPS，只更新状态
                snapshot.Status = "throttled";
                snapshot.KeepPreviousMetrics = true;
                break;

            case 401:
            case 403:
            case 404:
                snapshot.Status = "misconfigured";
                snapshot.KeepPreviousMetrics = true;
                break;

            default:
                // 5xx 等：清空指标，让它沉到排名末尾，下次探测恢复
                snapshot.Status = "error";
                snapshot.KeepPreviousMetrics = false;
                break;
        }

        return snapshot;
    }

    private static async Task<string?> ReadBodySafeAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(token);
            return Truncate(text, 2000);
        }
        catch
        {
            return null;
        }
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        return text.Length <= max ? text : text[..max];
    }

    private sealed record ProbeAttempt(ProbeResultSnapshot Snapshot, string? ErrorBody);

    // ===== 后台：冷却到期后的恢复探测 =====

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _recoveryLoopCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
        _recoveryLoopTask = Task.Run(() => RecoveryLoopAsync(_recoveryLoopCts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // ① 先停恢复探测循环：它停了之后不会再有新一轮测速被它拉起来
        _recoveryLoopCts?.Cancel();

        if (_recoveryLoopTask != null)
        {
            try
            {
                await _recoveryLoopTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch
            {
                // 关闭超时/取消都忽略
            }
        }

        // ② 再取消并等待在飞的测速轮。这一步不能省：
        //    这一轮持有 _mutex，并在 finally 里调用 _mutex.Release() 和 cts.Dispose()。
        //    如果不等它，宿主接着 Dispose 掉 _mutex，Release() 就会抛
        //    ObjectDisposedException 逃到线程池 → FailFast（SIGABRT，产 core）。
        var cts = _cts;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 本轮刚好结束，忽略
        }

        var roundTask = _roundTask;
        if (roundTask != null)
        {
            try
            {
                await roundTask.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            catch
            {
                // 关闭超时/取消都忽略，不阻塞停机
            }
        }
    }

    /// <summary>
    /// 每 10 秒扫一次内存里的"冷却已到期"条目；没有就直接跳过，不读库也不发请求。
    /// 命中就对这几条做一轮探测：成功 → 按新结果回到排名；失败 → 继续冷却或转永久降级。
    /// </summary>
    private async Task RecoveryLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(RecoveryScanInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (_running)
                    continue;

                var due = _ranker.TakeExpiredRecoveries();
                if (due.Count == 0)
                    continue;

                var refs = due
                    .Select(x => new PoolItemRef { ProviderId = x.ProviderId, Model = x.Model })
                    .ToList();

                var started = Start(null, refs);
                if (started.Started)
                {
                    _logger.LogInformation("Recovery probe started for {Count} model(s)", due.Count);
                    continue;
                }

                // 抢锁失败（恰好有人开始测速）或目标已被移除：退回标记，下个周期再试
                foreach (var item in due)
                    _ranker.EndRecovery(item.ProviderId, item.Model);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Recovery probe loop failed");
        }
    }

    public void Dispose()
    {
        // 顺序很关键：先取消、再等在飞的任务退出，最后才释放它们还要用的对象。
        // 反过来的话（原先就是先 Dispose 再没人等），收尾里的 Release()/Token 访问
        // 会抛 ObjectDisposedException，从线程池逃出去就是 FailFast。
        _recoveryLoopCts?.Cancel();
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 本轮刚好结束，忽略
        }

        WaitQuietly(_recoveryLoopTask, TimeSpan.FromSeconds(2));
        WaitQuietly(_roundTask, TimeSpan.FromSeconds(10));

        _recoveryLoopCts?.Dispose();
        _mutex.Dispose();
        GC.SuppressFinalize(this);
    }

    private static void WaitQuietly(Task? task, TimeSpan timeout)
    {
        if (task == null)
            return;

        try
        {
            task.Wait(timeout);
        }
        catch
        {
            // 关闭期的超时/异常一律不再抛出
        }
    }
}
