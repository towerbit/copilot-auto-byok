using copilot_auto_byok.Models;
using copilot_auto_byok.Services;
using Microsoft.AspNetCore.Mvc;

namespace copilot_auto_byok.Controllers;

/// <summary>
/// “快速模型”页面的后端：候选池管理、手动测速、排序设置。
/// 注意：/api/* 目前不参与 API Key 鉴权（与其它管理端点一致）。
/// </summary>
[ApiController]
[Route("api/pool")]
public class PoolController : ControllerBase
{
    private static readonly string[] SupportedTypes = { "openai", "anthropic" };

    private readonly IPoolService _poolService;
    private readonly IModelRanker _ranker;
    private readonly IModelProbeService _probeService;
    private readonly IConfigService _configService;
    private readonly ILogger<PoolController> _logger;

    public PoolController(
        IPoolService poolService,
        IModelRanker ranker,
        IModelProbeService probeService,
        IConfigService configService,
        ILogger<PoolController> logger)
    {
        _poolService = poolService;
        _ranker = ranker;
        _probeService = probeService;
        _configService = configService;
        _logger = logger;
    }

    /// <summary>池列表 + 排序设置 + 当前映射 + 测速进度。前端 1s 轮询这一个端点。</summary>
    [HttpGet]
    public IActionResult GetPool()
    {
        // 降级是运行时状态，由 ranker 提供，回填到条目上供页面显示
        var items = _poolService.GetItems();
        foreach (var item in items)
            item.Demoted = _ranker.IsDemoted(item.ProviderId, item.Model);

        var current = new Dictionary<string, object?>();
        var lastRouted = new Dictionary<string, object?>();
        var rankings = new Dictionary<string, object?>();
        foreach (var type in SupportedTypes)
        {
            current[type] = BuildCurrent(type);

            // 排名顺序由服务端算（含中位数/冷却），前端只负责按此顺序渲染
            rankings[type] = _ranker.GetRanking(type)
                .Select(r => new
                {
                    providerId = r.ProviderId,
                    model = r.Model,
                    ttftMs = r.TtftMs,
                    tps = r.Tps,
                    status = r.Status,
                    lastProbeAt = r.LastProbeAt
                })
                .ToList();

            var routed = _ranker.GetLastRouted(type);
            lastRouted[type] = routed == null
                ? null
                : new
                {
                    providerId = routed.ProviderId,
                    model = routed.Model,
                    qualified = Qualify(routed.ProviderId, routed.Model) ?? routed.Model,
                    at = routed.At
                };
        }

        return Ok(new
        {
            items,
            settings = new
            {
                openai = new { sortBy = _ranker.GetSortBy("openai") },
                anthropic = new { sortBy = _ranker.GetSortBy("anthropic") }
            },
            current,
            rankings,
            lastRouted,
            probe = _probeService.GetProgress()
        });
    }

    /// <summary>左列数据源：该 type 下提供商的可见模型。</summary>
    [HttpGet("candidates")]
    public IActionResult GetCandidates([FromQuery] string type = "openai")
    {
        if (!IsSupportedType(type))
            return BadRequest(new { error = new { message = $"type 必须是 {string.Join(" / ", SupportedTypes)}" } });

        return Ok(_poolService.GetCandidates(type));
    }

    [HttpPost("items")]
    public IActionResult AddItems([FromBody] PoolItemsRequest request)
    {
        var locked = CheckLock(request.Items);
        if (locked != null)
            return locked;

        var result = _poolService.AddItems(request.Items);
        _ranker.Invalidate();
        return Ok(result);
    }

    [HttpPost("items/remove")]
    public IActionResult RemoveItems([FromBody] PoolItemsRequest request)
    {
        var locked = CheckLock(request.Items);
        if (locked != null)
            return locked;

        var result = _poolService.RemoveItems(request.Items);
        _ranker.Invalidate();
        return Ok(result);
    }

    [HttpPatch("items/enabled")]
    public IActionResult SetEnabled([FromBody] PoolEnabledRequest request)
    {
        var locked = CheckLock(new[] { new PoolItemRef { ProviderId = request.ProviderId, Model = request.Model } });
        if (locked != null)
            return locked;

        var updated = _poolService.SetEnabled(request.ProviderId, request.Model, request.Enabled);
        if (!updated)
            return NotFound(new { error = new { message = "池中不存在该模型" } });

        _ranker.Invalidate();
        return Ok(new { message = request.Enabled ? "已启用" : "已禁用" });
    }

    [HttpPut("settings")]
    public IActionResult UpdateSettings([FromBody] PoolSortRequest request)
    {
        if (!IsSupportedType(request.Type))
            return BadRequest(new { error = new { message = $"type 必须是 {string.Join(" / ", SupportedTypes)}" } });

        var sortBy = request.SortBy?.Trim().ToLowerInvariant();
        if (sortBy is not ("ttft" or "tps" or "manual"))
            return BadRequest(new { error = new { message = "sortBy 必须是 ttft、tps 或 manual" } });

        _ranker.SetSortBy(request.Type, sortBy);
        return Ok(new { type = request.Type, sortBy = _ranker.GetSortBy(request.Type) });
    }

    /// <summary>手动调整顺序：按提交的完整顺序写入 ManualOrder，并自动切换为手动排序。</summary>
    [HttpPost("items/reorder")]
    public IActionResult ReorderItems([FromBody] PoolReorderRequest request)
    {
        if (!IsSupportedType(request.Type))
            return BadRequest(new { error = new { message = $"type 必须是 {string.Join(" / ", SupportedTypes)}" } });

        var locked = CheckLock(request.Items);
        if (locked != null)
            return locked;

        var type = request.Type.Trim().ToLowerInvariant();
        if (!_poolService.ReorderItems(type, request.Items))
            return NotFound(new { error = new { message = "候选池为空" } });

        // 手动调整后自动切换为手动排序
        _ranker.SetSortBy(type, ModelRanker.SortByManual);
        return Ok(new { type, sortBy = ModelRanker.SortByManual });
    }

    /// <summary>手动发起测速。type 为空表示测全部；同一时刻只允许一轮。</summary>
    [HttpPost("probe")]
    public IActionResult StartProbe([FromBody] ProbeRequest? request)
    {
        var type = request?.Type?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(type) && !IsSupportedType(type))
            return BadRequest(new { error = new { message = $"type 必须是 {string.Join(" / ", SupportedTypes)}" } });

        var result = _probeService.Start(string.IsNullOrEmpty(type) ? null : type, request?.Items);
        if (!result.Started)
            return Conflict(new { error = new { message = result.Reason, type = "probe_rejected" } });

        return Ok(new { started = true, total = result.Total });
    }

    /// <summary>取消本轮测速。幂等：未在运行时返回 cancelled=false，不报错。</summary>
    [HttpPost("probe/cancel")]
    public IActionResult CancelProbe()
    {
        var cancelled = _probeService.Cancel();
        var progress = _probeService.GetProgress();

        return Ok(new
        {
            cancelled,
            done = progress.Done,
            total = progress.Total,
            message = cancelled ? "正在取消" : "当前没有正在进行的测速"
        });
    }

    // ===== 内部 =====

    /// <summary>
    /// 测速期间禁止增删（按 type 锁定）。提供商已不存在时放行，方便清理孤儿条目。
    /// </summary>
    private IActionResult? CheckLock(IEnumerable<PoolItemRef> items)
    {
        if (!_probeService.GetProgress().Running)
            return null;

        foreach (var item in items)
        {
            var provider = _configService.GetProvider(item.ProviderId);
            if (provider == null)
                continue;

            if (_probeService.IsLocked(provider.Type))
            {
                return Conflict(new
                {
                    error = new
                    {
                        message = "测速进行中，暂不支持修改候选池",
                        type = "pool_locked"
                    }
                });
            }
        }

        return null;
    }

    private object? BuildCurrent(string type)
    {
        var top = _ranker.GetRanking(type).FirstOrDefault();
        if (top != null)
        {
            return new
            {
                source = "pool",
                providerId = top.ProviderId,
                model = top.Model,
                qualified = Qualify(top.ProviderId, top.Model) ?? top.Model,
                ttftMs = top.TtftMs,
                tps = top.Tps,
                status = top.Status,
                lastProbeAt = top.LastProbeAt
            };
        }

        // fast-copilot 不再回退 auto-copilot：没有可用候选时直接展示"不可用"及原因
        var (reason, _) = _ranker.DescribeUnavailable(type);
        return new
        {
            source = "unavailable",
            providerId = (string?)null,
            model = (string?)null,
            qualified = (string?)null,
            ttftMs = (int?)null,
            tps = (double?)null,
            status = "unavailable",
            lastProbeAt = (DateTime?)null,
            reason
        };
    }

    private string? Qualify(string providerId, string model)
    {
        var provider = _configService.GetProvider(providerId);
        return provider == null ? null : $"{provider.Name},{model}";
    }

    private static bool IsSupportedType(string? type)
        => !string.IsNullOrWhiteSpace(type) &&
           SupportedTypes.Contains(type.Trim().ToLowerInvariant(), StringComparer.Ordinal);
}
