using Microsoft.AspNetCore.Mvc;
using copilot_auto_byok.Services;

namespace copilot_auto_byok.Controllers;

[ApiController]
[Route("api/metrics")]
public class MetricsController : ControllerBase
{
    private readonly IMetricsService _metricsService;
    private readonly IRequestLogCache _requestLogCache;

    public MetricsController(IMetricsService metricsService, IRequestLogCache requestLogCache)
    {
        _metricsService = metricsService;
        _requestLogCache = requestLogCache;
    }

    [HttpGet("requests")]
    public async Task<IActionResult> GetRequests(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? model = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null)
    {
        var requests = await _metricsService.GetRequestsAsync(page, pageSize, model, from, to);
        var total = await _metricsService.GetTotalCountAsync(model, from, to);

        // 只有仍在内存缓存中的记录才显示“详情”图标；重启或滚动淘汰后自动为 false。
        foreach (var request in requests)
            request.HasCachedBody = _requestLogCache.Contains(request.RequestId);

        return Ok(new
        {
            data = requests,
            pagination = new
            {
                page,
                pageSize,
                total,
                totalPages = (int)Math.Ceiling((double)total / pageSize)
            }
        });
    }

    /// <summary>按请求 ID 读取内存缓存中的请求/响应正文。</summary>
    [HttpGet("requests/{id}/body")]
    public IActionResult GetRequestBody(string id)
    {
        var entry = _requestLogCache.Get(id);
        if (entry == null)
            return NotFound(new { error = "内容已过期或服务已重启，未保留该请求详情" });

        return Ok(new
        {
            id = entry.Id,
            timestamp = entry.Timestamp,
            request = entry.RequestBody,
            response = entry.ResponseBody,
            requestTruncated = entry.RequestTruncated,
            responseTruncated = entry.ResponseTruncated,
            isStreaming = entry.IsStreaming,
            statusCode = entry.StatusCode,
            isSuccess = entry.IsSuccess
        });
    }

    [HttpGet("summary")]
    public async Task<IActionResult> GetSummary([FromQuery] string period = "24h")
    {
        var summary = await _metricsService.GetSummaryAsync(period);
        return Ok(summary);
    }

    [HttpGet("realtime")]
    public async Task<IActionResult> GetRealtime()
    {
        var stats = await _metricsService.GetRealtimeStatsAsync();
        return Ok(stats);
    }

    [HttpGet("hourly")]
    public async Task<IActionResult> GetHourlyMetrics([FromQuery] string period = "24h")
    {
        var data = await _metricsService.GetHourlyMetricsAsync(period);
        return Ok(data);
    }

    [HttpGet("models")]
    public async Task<IActionResult> GetDistinctModels()
    {
        var models = await _metricsService.GetDistinctModelsAsync();
        return Ok(models);
    }

    [HttpGet("export")]
    public async Task<IActionResult> ExportCsv([FromQuery] DateTime? from, [FromQuery] DateTime? to)
    {
        var csv = await _metricsService.ExportCsvAsync(from, to);
        var fileName = $"metrics-export-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv";
        return File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv", fileName);
    }
}
