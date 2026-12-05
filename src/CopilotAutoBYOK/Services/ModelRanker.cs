using System.Collections.Concurrent;
using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

/// <summary>
/// 候选池排名。结果缓存在内存中，池子或测速数据变化时通过 Invalidate 重建。
/// 冷却（429/5xx 后短暂排除）与“最近实际路由”属于运行时状态，不落库。
/// </summary>
public class ModelRanker : IModelRanker
{
    public const string SortByTtft = "ttft";
    public const string SortByTps = "tps";
    public const string SortByManual = "manual";

    /// <summary>
    /// 临时失败的冷却阶梯：1min → 2min → 5min → 10min（封顶）。
    /// 冷却到期会自动探测一次，所以没必要用几十秒的短冷却反复试探。
    /// </summary>
    private static readonly TimeSpan[] CooldownLadder =
    {
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10)
    };

    /// <summary>"恢复探测中"标记的残留保护期。</summary>
    private static readonly TimeSpan RecoveryLeakGuard = TimeSpan.FromMinutes(2);



    /// <summary>只有 6 小时内的样本参与中位数，避免跨天数据混算。</summary>
    private static readonly TimeSpan SampleWindow = TimeSpan.FromHours(6);

    private readonly IPoolService _poolService;

    private readonly object _lock = new();
    private readonly Dictionary<string, List<RankedModel>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sortByCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    // 永久降级（配置类失败）：只能靠重新测速复位，进程重启自然清空
    private readonly ConcurrentDictionary<string, byte> _demoted = new(StringComparer.Ordinal);
    // 正在做"冷却到期后的恢复探测"，期间不参与路由（值为开始时间，用于清理残留标记）
    private readonly ConcurrentDictionary<string, DateTime> _recovering = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RoutedInfo> _lastRouted = new(StringComparer.OrdinalIgnoreCase);

    public ModelRanker(IPoolService poolService)
    {
        _poolService = poolService;
    }

    public void Invalidate()
    {
        lock (_lock)
        {
            _cache.Clear();
            _sortByCache.Clear();
        }
    }

    public IReadOnlyList<RankedModel> GetRanking(string providerType)
    {
        var cached = GetCachedRanking(providerType);
        if (cached.Count == 0)
            return cached;

        if (_cooldowns.IsEmpty && _demoted.IsEmpty && _recovering.IsEmpty)
            return cached;

        var now = DateTime.UtcNow;
        var result = new List<RankedModel>(cached.Count);

        foreach (var item in cached)
        {
            var key = Key(item.ProviderId, item.Model);

            // 冷却中：完全不参与路由
            if (_cooldowns.TryGetValue(key, out var until) && until > now)
                continue;

            // 已降级（401/403/404）：不参与路由，只能靠测速复位
            if (_demoted.ContainsKey(key))
                continue;

            // 正在做恢复探测：先不让真实流量插进来
            if (_recovering.ContainsKey(key))
                continue;

            result.Add(item);
        }

        return result;
    }

    public string GetSortBy(string providerType)
    {
        lock (_lock)
        {
            if (_sortByCache.TryGetValue(providerType, out var cached))
                return cached;

            var key = IsAnthropic(providerType) ? PoolService.SortByKeyAnthropic : PoolService.SortByKeyOpenAi;
            var value = NormalizeSortBy(_poolService.GetSetting(key, SortByTtft));
            _sortByCache[providerType] = value;
            return value;
        }
    }

    public void SetSortBy(string providerType, string sortBy)
    {
        var normalized = NormalizeSortBy(sortBy);
        var key = IsAnthropic(providerType) ? PoolService.SortByKeyAnthropic : PoolService.SortByKeyOpenAi;
        _poolService.SetSetting(key, normalized);

        lock (_lock)
        {
            _sortByCache[providerType] = normalized;
            _cache.Remove(providerType);
        }
    }

    public void ReportFailure(string providerId, string model, ModelFailureKind kind)
    {
        var key = Key(providerId, model);

        // 配置类失败（key 失效 / 模型不存在）不会自己恢复：直接降级，没有冷却期，
        // 也就不会被恢复探测捞出来——只能靠用户重新测速复位。
        if (kind == ModelFailureKind.Configuration)
        {
            Demote(providerId, model);
            return;
        }

        var failures = _failures.AddOrUpdate(key, 1, (_, current) => current + 1);

        // 1min → 2min → 5min → 10min（封顶）。冷却到期后由恢复探测决定是否回到路由。
        var index = Math.Clamp(failures - 1, 0, CooldownLadder.Length - 1);
        _cooldowns[key] = DateTime.UtcNow.Add(CooldownLadder[index]);
        _recovering.TryRemove(key, out _);
    }

    public void ReportSuccess(string providerId, string model)
    {
        var key = Key(providerId, model);
        _failures.TryRemove(key, out _);
        _cooldowns.TryRemove(key, out _);
        // 注意：不解除 _demoted —— 永久降级只能由测速复位
    }

    public void Demote(string providerId, string model)
    {
        var key = Key(providerId, model);
        _demoted[key] = 0;
        _cooldowns.TryRemove(key, out _);
        _failures.TryRemove(key, out _);
        _recovering.TryRemove(key, out _);
    }

    public void ResetDemotion(string providerId, string model)
    {
        var key = Key(providerId, model);
        _demoted.TryRemove(key, out _);
        _failures.TryRemove(key, out _);
        _cooldowns.TryRemove(key, out _);
        _recovering.TryRemove(key, out _);
    }

    public bool IsDemoted(string providerId, string model)
        => _demoted.ContainsKey(Key(providerId, model));

    public bool IsRecovering(string providerId, string model)
        => _recovering.ContainsKey(Key(providerId, model));

    public List<(string ProviderId, string Model)> TakeExpiredRecoveries()
    {
        var now = DateTime.UtcNow;

        // 单次探测最多 30s，超过这个时间的"恢复中"标记一定是残留（例如条目已从池中移除）
        foreach (var pair in _recovering)
        {
            if (now - pair.Value > RecoveryLeakGuard)
                _recovering.TryRemove(pair.Key, out _);
        }

        var result = new List<(string, string)>();

        foreach (var pair in _cooldowns)
        {
            if (pair.Value > now)
                continue;

            if (_demoted.ContainsKey(pair.Key) || _recovering.ContainsKey(pair.Key))
                continue;

            var separator = pair.Key.IndexOf('\u0000');
            if (separator <= 0)
                continue;

            _recovering[pair.Key] = now;
            result.Add((pair.Key[..separator], pair.Key[(separator + 1)..]));
        }

        return result;
    }

    public void EndRecovery(string providerId, string model)
    {
        var key = Key(providerId, model);
        _recovering.TryRemove(key, out _);

        // 探测没有给出结论（被取消 / 抛异常）：给一个最小冷却，
        // 否则下一个扫描周期又会立刻把它捞出来重试，形成空转。
        if (_cooldowns.TryGetValue(key, out var until) && until <= DateTime.UtcNow && !_demoted.ContainsKey(key))
            _cooldowns[key] = DateTime.UtcNow.Add(CooldownLadder[0]);
    }

    public (string Message, TimeSpan? RetryAfter) DescribeUnavailable(string providerType)
    {
        var states = _poolService.GetProbeStates(providerType);

        if (states.Count == 0)
            return ("候选池为空，请先在「快速模型」页添加模型", null);

        var enabled = states.Where(x => x.Enabled).ToList();
        if (enabled.Count == 0)
            return ("候选池内的模型已全部禁用", null);

        if (enabled.All(x => string.Equals(x.Status, "misconfigured", StringComparison.OrdinalIgnoreCase)))
            return ("候选池内的模型均配置错误（认证失败或模型不存在）", null);

        var now = DateTime.UtcNow;
        var cooling = new List<DateTime>();
        var recovering = false;

        foreach (var state in enabled)
        {
            var key = Key(state.ProviderId, state.Model);

            // 已降级：不会自动恢复，不参与"还要等多久"的计算
            if (_demoted.ContainsKey(key))
                continue;

            if (_recovering.ContainsKey(key))
            {
                recovering = true;
                continue;
            }

            if (_cooldowns.TryGetValue(key, out var until))
            {
                cooling.Add(until > now ? until : now);
                continue;
            }

            cooling.Add(now);
        }

        if (cooling.Count == 0)
        {
            return recovering
                ? ("候选池内的模型正在测速恢复中，请稍候重试", TimeSpan.FromSeconds(10))
                : ("候选池内的模型均已降级，需要重新测速才能恢复", null);
        }

        var earliest = cooling.Min();
        var wait = earliest - now;
        if (wait <= TimeSpan.Zero)
            return ("候选池内的模型正在测速恢复中，请稍候重试", TimeSpan.FromSeconds(10));

        return ($"候选池内的模型暂不可用，{FormatWait(wait)}后自动重试", wait);
    }

    private static string FormatWait(TimeSpan wait)
    {
        var seconds = Math.Ceiling(wait.TotalSeconds);
        return seconds >= 60
            ? $"约 {Math.Ceiling(seconds / 60.0)} 分钟"
            : $"约 {seconds} 秒";
    }

    public void RecordRouted(string providerType, string providerId, string model)
    {
        _lastRouted[providerType] = new RoutedInfo
        {
            ProviderId = providerId,
            Model = model,
            At = DateTime.UtcNow
        };
    }

    public RoutedInfo? GetLastRouted(string providerType)
        => _lastRouted.TryGetValue(providerType, out var info) ? info : null;

    // ===== 内部 =====

    private List<RankedModel> GetCachedRanking(string providerType)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(providerType, out var cached))
                return cached;

            var built = Build(providerType);
            _cache[providerType] = built;
            return built;
        }
    }

    private List<RankedModel> Build(string providerType)
    {
        var sortBy = GetSortBy(providerType);
        var list = new List<RankedModel>();

        foreach (var state in _poolService.GetProbeStates(providerType))
        {
            if (!state.Enabled)
                continue;

            // 配置错误（key 失效 / 模型不存在）不参与路由，避免每次请求都白跑一次
            if (string.Equals(state.Status, "misconfigured", StringComparison.OrdinalIgnoreCase))
                continue;

            var (ttft, tps) = EffectiveMetrics(state);
            list.Add(new RankedModel
            {
                ProviderId = state.ProviderId,
                Model = state.Model,
                ProviderType = state.ProviderType,
                ManualOrder = state.ManualOrder,
                TtftMs = ttft,
                Tps = tps,
                Status = state.Status,
                LastProbeAt = state.LastProbeAt,
                AddedAt = state.AddedAt
            });
        }

        if (sortBy == SortByManual)
        {
            // 手动排序：按用户调整后的序号升序，未设置的按加入顺序
            list.Sort((a, b) =>
            {
                var cmp = a.ManualOrder.CompareTo(b.ManualOrder);
                return cmp != 0 ? cmp : a.AddedAt.CompareTo(b.AddedAt);
            });
        }
        else if (sortBy == SortByTps)
        {
            // TPS 降序；无有效 TPS 的排最后，同分/无数据按加入顺序
            list.Sort((a, b) =>
            {
                if (a.Tps.HasValue != b.Tps.HasValue)
                    return a.Tps.HasValue ? -1 : 1;
                if (a.Tps.HasValue)
                {
                    var cmp = b.Tps!.Value.CompareTo(a.Tps!.Value);
                    if (cmp != 0) return cmp;
                }
                return a.AddedAt.CompareTo(b.AddedAt);
            });
        }
        else
        {
            // TTFT 升序；未测速的排最后，按加入顺序（用户既然放进池子就先照用）
            list.Sort((a, b) =>
            {
                if (a.TtftMs.HasValue != b.TtftMs.HasValue)
                    return a.TtftMs.HasValue ? -1 : 1;
                if (a.TtftMs.HasValue)
                {
                    var cmp = a.TtftMs!.Value.CompareTo(b.TtftMs!.Value);
                    if (cmp != 0) return cmp;
                }
                return a.AddedAt.CompareTo(b.AddedAt);
            });
        }

        return list;
    }

    /// <summary>
    /// 6 小时内有 ≥2 个有效样本时取中位数，否则退回最近一次的值。
    /// </summary>
    private static (int? ttft, double? tps) EffectiveMetrics(PoolProbeState state)
    {
        var cutoff = DateTime.UtcNow - SampleWindow;

        var ttfts = state.Samples
            .Where(s => s.T > cutoff && s.Ttft.HasValue)
            .Select(s => s.Ttft!.Value)
            .ToList();

        var tpss = state.Samples
            .Where(s => s.T > cutoff && s.Tps.HasValue)
            .Select(s => s.Tps!.Value)
            .ToList();

        int? ttft = ttfts.Count switch
        {
            0 => state.TtftMs,
            1 => ttfts[0],
            _ => MedianInt(ttfts)
        };

        double? tps = tpss.Count switch
        {
            0 => state.Tps,
            1 => tpss[0],
            _ => Math.Round(Median(tpss), 2)
        };

        return (ttft, tps);
    }

    private static int MedianInt(List<int> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        if (values.Count % 2 == 1)
            return values[mid];
        return (int)Math.Round((values[mid - 1] + values[mid]) / 2.0);
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        if (values.Count % 2 == 1)
            return values[mid];
        return (values[mid - 1] + values[mid]) / 2.0;
    }

    private static bool IsAnthropic(string providerType)
        => string.Equals(providerType, "anthropic", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeSortBy(string? sortBy)
    {
        if (string.Equals(sortBy, SortByTps, StringComparison.OrdinalIgnoreCase))
            return SortByTps;
        if (string.Equals(sortBy, SortByManual, StringComparison.OrdinalIgnoreCase))
            return SortByManual;
        return SortByTtft;
    }

    private static string Key(string providerId, string model) => $"{providerId}\u0000{model}";
}
