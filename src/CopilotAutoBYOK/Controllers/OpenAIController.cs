using copilot_auto_byok.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using System.Text.Json;

namespace copilot_auto_byok.Controllers;

[ApiController]
[Route("v1")]
public class OpenAIController : ControllerBase
{
    private readonly IProxyService _proxyService;
    private readonly IConfigService _configService;
    private readonly IModelRanker _ranker;
    private readonly IPoolService _poolService;
    private readonly ILogger<OpenAIController> _logger;

    public OpenAIController(IProxyService proxyService, 
                            IConfigService configService, 
                            IModelRanker ranker,
                            IPoolService poolService,
                            ILogger<OpenAIController> logger)
    {
        _proxyService = proxyService;
        _configService = configService;
        _ranker = ranker;
        _poolService = poolService;
        _logger = logger;
    }

    [HttpPost("responses")]
    [Consumes("application/json")]
    public async Task ProxyResponses(
        [FromHeader(Name = "Authorization")] string? authorization,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JsonElement? body)
    {
        // Expose Authorization header in Swagger UI as a Bearer token.
        if (!string.IsNullOrWhiteSpace(authorization))
        { 
            if(!authorization.StartsWith("Bearer "))
                authorization = "Bearer " + authorization;
            Request.Headers["Authorization"] = authorization;
        }

        try
        {
            string bodyText = string.Empty;
            string model = "gpt-3.5-turbo";
            bool isStreaming = false;

            if (body is JsonElement jsonBody)
            {
                bodyText = jsonBody.GetRawText();

                try
                {
                    if (jsonBody.ValueKind == JsonValueKind.Object)
                    {
                        if (jsonBody.TryGetProperty("model", out var modelProp))
                            model = modelProp.GetString() ?? model;
                        if (jsonBody.TryGetProperty("stream", out var streamProp))
                            isStreaming = streamProp.GetBoolean();
                    }
                }
                catch { /* ignore parse errors, use defaults */ }
            }

            var requestMessage = new HttpRequestMessage(HttpMethod.Post, Request.Path + Request.QueryString)
            {
                Content = new StringContent(bodyText, System.Text.Encoding.UTF8, "application/json")
            };

            foreach (var header in Request.Headers)
            {
                if (!requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                {
                    requestMessage.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
                }
            }

            var response = await _proxyService.ForwardAsync(requestMessage, Request.Path + Request.QueryString, bodyText, "openai", model, isStreaming, HttpContext.RequestAborted);

            Response.StatusCode = (int)response.StatusCode;
            Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";

            foreach (var header in response.Headers)
            {
                if (!Response.Headers.ContainsKey(header.Key) &&
                    !header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    Response.Headers[header.Key] = header.Value.ToArray();
                }
            }

            if (!isStreaming)
            {
                var responseContent = await response.Content.ReadAsStringAsync(HttpContext.RequestAborted);
                await Response.WriteAsync(responseContent, HttpContext.RequestAborted);
                await Response.Body.FlushAsync(HttpContext.RequestAborted);
                return;
            }

            Response.Headers.Remove("Content-Length");
            var stream = await response.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
            try
            {
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), HttpContext.RequestAborted)) > 0)
                {
                    await Response.Body.WriteAsync(buffer.AsMemory(0, read), HttpContext.RequestAborted);
                    await Response.Body.FlushAsync(HttpContext.RequestAborted);
                }
            }
            finally
            {
                // 必须对 stream 调用 DisposeAsync：
                // HttpContent.DisposeAsync() 的基类实现只同步调用 Dispose(true)，
                // 不会把 DisposeAsync 传播到内层流，MetricsCollectingStream 就拿不到 await 的机会。
                await stream.DisposeAsync();
                // 兜底清理，此时内层流已被 _disposed 标记为已释放，为空操作
                response.Content.Dispose();
            }
        }
        catch (ModelUnavailableException ex)
        {
            _logger.LogWarning("fast-copilot unavailable: {Message}", ex.Message);
            await WriteModelUnavailableAsync(ex);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // 客户端已断开，不需要也无法再写响应
            _logger.LogDebug("Client canceled OpenAI responses request");
        }
        catch (IOException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // 连接被重置时 Kestrel 可能抛 IOException / ConnectionAbortedException
            _logger.LogDebug("Client connection closed during OpenAI responses streaming");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in OpenAI responses proxy");
            if (!Response.HasStarted)
            {
                Response.StatusCode = 500;
                Response.ContentType = "application/json";
                await Response.WriteAsync(JsonSerializer.Serialize(new { 
                        error = new { 
                            message = ex.Message, 
                            type = "proxy_error" }}));
            }
        }
    }

    [HttpPost("chat/completions")]
    [Consumes("application/json")]
    public async Task ProxyChatCompletions(
        [FromHeader(Name = "Authorization")] string? authorization,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JsonElement? body)
    {
        if (!string.IsNullOrWhiteSpace(authorization))
        {
            if (!authorization.StartsWith("Bearer "))
                authorization = "Bearer " + authorization;
            Request.Headers["Authorization"] = authorization;
        }

        try
        {
            string bodyText = string.Empty;
            string model = "gpt-3.5-turbo";
            bool isStreaming = false;

            if (body is JsonElement jsonBody)
            {
                bodyText = jsonBody.GetRawText();

                try
                {
                    if (jsonBody.ValueKind == JsonValueKind.Object)
                    {
                        if (jsonBody.TryGetProperty("model", out var modelProp))
                            model = modelProp.GetString() ?? model;
                        if (jsonBody.TryGetProperty("stream", out var streamProp))
                            isStreaming = streamProp.GetBoolean();
                    }
                }
                catch { /* ignore parse errors, use defaults */ }
            }

            // Rebuild the original request message for full passthrough
            var requestMessage = new HttpRequestMessage(HttpMethod.Post, Request.Path + Request.QueryString)
            {
                Content = new StringContent(bodyText, System.Text.Encoding.UTF8, "application/json")
            };

            // Copy all headers
            foreach (var header in Request.Headers)
            {
                if (!requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                {
                    requestMessage.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
                }
            }

            var response = await _proxyService.ForwardAsync(requestMessage, Request.Path + Request.QueryString, bodyText, "openai", model, isStreaming, HttpContext.RequestAborted);

            // Stream response back
            Response.StatusCode = (int)response.StatusCode;
            Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";

            // Forward response headers (excluding those managed by ASP.NET Core)
            foreach (var header in response.Headers)
            {
                if (!Response.Headers.ContainsKey(header.Key) &&
                    !header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    Response.Headers[header.Key] = header.Value.ToArray();
                }
            }

            // For non-streaming, read full content and write it
            if (!isStreaming)
            {
                var responseContent = await response.Content.ReadAsStringAsync(HttpContext.RequestAborted);
                await Response.WriteAsync(responseContent, HttpContext.RequestAborted);
                await Response.Body.FlushAsync(HttpContext.RequestAborted);
                return;
            }

            // For streaming (SSE), copy the stream directly without buffering
            Response.Headers.Remove("Content-Length");
            var stream = await response.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
            try
            {
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), HttpContext.RequestAborted)) > 0)
                {
                    await Response.Body.WriteAsync(buffer.AsMemory(0, read), HttpContext.RequestAborted);
                    await Response.Body.FlushAsync(HttpContext.RequestAborted);
                }
            }
            finally
            {
                // 必须对 stream 调用 DisposeAsync：
                // HttpContent.DisposeAsync() 的基类实现只同步调用 Dispose(true)，
                // 不会把 DisposeAsync 传播到内层流，MetricsCollectingStream 就拿不到 await 的机会。
                await stream.DisposeAsync();
                // 兜底清理，此时内层流已被 _disposed 标记为已释放，为空操作
                response.Content.Dispose();
            }
        }
        catch (ModelUnavailableException ex)
        {
            _logger.LogWarning("fast-copilot unavailable: {Message}", ex.Message);
            await WriteModelUnavailableAsync(ex);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // 客户端已断开，不需要也无法再写响应
            _logger.LogDebug("Client canceled OpenAI proxy request");
        }
        catch (IOException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // 连接被重置时 Kestrel 可能抛 IOException / ConnectionAbortedException
            _logger.LogDebug("Client connection closed during OpenAI proxy streaming");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in OpenAI proxy");
            if (!Response.HasStarted)
            {
                Response.StatusCode = 500;
                Response.ContentType = "application/json";
                await Response.WriteAsync(JsonSerializer.Serialize(new { 
                    error = new { 
                        message = ex.Message, 
                        type = "proxy_error" }}));
            }
        }
    }

    [HttpGet("models")]
    public IActionResult GetModels()
    {
        var config = _configService.GetConfiguration();
        var models = new List<Dictionary<string, object>>();
        var autoCopilotSupportedEndpointTypes = new List<string>();

        if (!string.IsNullOrWhiteSpace(config.AutoCopilot.OpenAICurrentModel) &&
            !string.IsNullOrWhiteSpace(config.AutoCopilot.OpenAICurrentProviderId))
        {
            autoCopilotSupportedEndpointTypes.Add("openai");
        }

        if (!string.IsNullOrWhiteSpace(config.AutoCopilot.AnthropicCurrentModel) &&
            !string.IsNullOrWhiteSpace(config.AutoCopilot.AnthropicCurrentProviderId))
        {
            autoCopilotSupportedEndpointTypes.Add("anthropic");
        }

        models.Add(new Dictionary<string, object>
        {
            ["id"] = "auto-copilot",
            ["object"] = "model",
            ["owned_by"] = "autocopilot",
            ["supported_endpoint_types"] = autoCopilotSupportedEndpointTypes,
            ["openai_current_model"] = config.AutoCopilot.OpenAICurrentModel,
            ["openai_current_provider_id"] = config.AutoCopilot.OpenAICurrentProviderId,
            ["anthropic_current_model"] = config.AutoCopilot.AnthropicCurrentModel,
            ["anthropic_current_provider_id"] = config.AutoCopilot.AnthropicCurrentProviderId
        });

        // fast-copilot：按候选池排名路由，且不再回退 auto-copilot。
        // 因此只有在池中存在启用且未配置错误的条目时，才对外暴露这个模型。
        var poolItems = _poolService.GetItems();
        var fastSupportedEndpointTypes = new List<string>();
        var fastCurrent = new Dictionary<string, string>();

        foreach (var type in new[] { "openai", "anthropic" })
        {
            var hasUsableEntry = poolItems.Any(i =>
                string.Equals(i.ProviderType, type, StringComparison.OrdinalIgnoreCase) &&
                i.Enabled &&
                i.Status is not ("misconfigured" or "orphaned"));

            if (!hasUsableEntry)
                continue;

            fastSupportedEndpointTypes.Add(type);
            fastCurrent[$"{type}_current_model"] = DescribeFastCurrent(type);
        }

        if (fastSupportedEndpointTypes.Count > 0)
        {
            var fastModel = new Dictionary<string, object>
            {
                ["id"] = "fast-copilot",
                ["object"] = "model",
                ["owned_by"] = "autocopilot",
                ["supported_endpoint_types"] = fastSupportedEndpointTypes
            };
            foreach (var pair in fastCurrent)
                fastModel[pair.Key] = pair.Value;

            models.Add(fastModel);
        }

        foreach (var provider in config.Providers)
        {
            var supportedEndpointTypes = string.IsNullOrWhiteSpace(provider.Type)
                ? new List<string>()
                : new List<string> { provider.Type };

            foreach (var modelName in provider.Models)
            {
                models.Add(new Dictionary<string, object>
                {
                    ["id"] = $"{provider.Name},{modelName}",
                    ["object"] = "model",
                    ["owned_by"] = provider.Name,
                    ["supported_endpoint_types"] = supportedEndpointTypes
                });
            }
        }

        return Ok(new { data = models, @object = "list" });
    }

    /// <summary>fast-copilot 当前会路由到哪个模型；没有可用候选时如实告知（不再回退 auto-copilot）。</summary>
    private string DescribeFastCurrent(string type)
    {
        var top = _ranker.GetRanking(type).FirstOrDefault();
        if (top == null)
            return "无可用模型";

        var provider = _configService.GetProvider(top.ProviderId);
        return provider == null ? top.Model : $"{provider.Name},{top.Model}";
    }

    /// <summary>503 + Retry-After，让客户端知道是"暂时不可用"而不是请求写错了。</summary>
    private async Task WriteModelUnavailableAsync(ModelUnavailableException ex)
    {
        if (Response.HasStarted)
            return;

        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        Response.ContentType = "application/json";

        if (ex.RetryAfter.HasValue)
            Response.Headers["Retry-After"] = Math.Ceiling(ex.RetryAfter.Value.TotalSeconds).ToString("0");

        await Response.WriteAsync(JsonSerializer.Serialize(new
        {
            error = new
            {
                message = ex.Message,
                type = "model_unavailable"
            }
        }));
    }
}
