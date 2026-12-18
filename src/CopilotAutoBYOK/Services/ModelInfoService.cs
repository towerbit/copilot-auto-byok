using System.Text;
using System.Text.Json;
using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

/// <summary>
/// 通过本服务的 /v1/chat/completions 代理管线（模型 auto-copilot）批量补全模型元数据。
/// 一次请求提交一批模型名，让上游返回 JSON 数组，避免逐个模型调用。
/// </summary>
public class ModelInfoService : IModelInfoService
{
    private const int MaxModelsPerRequest = 50;
    private const int MaxOutputTokens = 4096;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(100);

    private readonly IProxyService _proxyService;
    private readonly IModelCatalogService _catalogService;
    private readonly ILogger<ModelInfoService> _logger;

    public ModelInfoService(
        IProxyService proxyService,
        IModelCatalogService catalogService,
        ILogger<ModelInfoService> logger)
    {
        _proxyService = proxyService;
        _catalogService = catalogService;
        _logger = logger;
    }

    public async Task<ModelInfoQueryResult> QueryAsync(
        IReadOnlyList<string> models,
        CancellationToken cancellationToken = default)
    {
        var requested = NormalizeRequested(models);
        var result = new ModelInfoQueryResult();

        if (requested.Count == 0)
            return result;

        if (requested.Count > MaxModelsPerRequest)
        {
            result.Error = $"一次最多查询 {MaxModelsPerRequest} 个模型";
            return result;
        }

        try
        {
            var (content, error) = await CallAutoCopilotAsync(requested, strict: false, cancellationToken);
            if (error != null)
            {
                result.Error = error;
                return result;
            }

            var parsed = Parse(content!, requested);
            if (parsed.Count == 0)
            {
                _logger.LogWarning(
                    "Model info response could not be parsed, retrying once. Content: {Content}",
                    Truncate(content, 500));

                (content, error) = await CallAutoCopilotAsync(requested, strict: true, cancellationToken);
                if (error != null)
                {
                    result.Error = error;
                    return result;
                }

                parsed = Parse(content!, requested);
            }

            if (parsed.Count == 0)
            {
                result.Error = "auto-copilot 返回的内容无法解析为模型信息，请稍后重试";
                return result;
            }

            // 返回合并后的最终值：新值为“未知”时库里保留旧值，界面也应显示旧值。
            var saved = _catalogService.Upsert(parsed);

            result.Models = saved;
            var found = new HashSet<string>(saved.Select(m => m.Model), StringComparer.OrdinalIgnoreCase);
            result.Missing = requested.Where(m => !found.Contains(m)).ToList();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.Error = "查询已取消";
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Error = "auto-copilot 查询超时，请减少模型数量后重试";
            return result;
        }
        catch (InvalidOperationException ex)
        {
            result.Error = ex.Message.Contains("AutoCopilot", StringComparison.OrdinalIgnoreCase)
                ? "请先在自动路由中配置 auto-copilot 的 OpenAI 模型"
                : ex.Message;
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query model info");
            result.Error = $"查询模型信息失败: {ex.Message}";
            return result;
        }
    }

    private async Task<(string? Content, string? Error)> CallAutoCopilotAsync(
        IReadOnlyList<string> models,
        bool strict,
        CancellationToken cancellationToken)
    {
        var body = BuildRequestBody(models, strict);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(QueryTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        using var response = await _proxyService.ForwardAsync(
            request,
            "/v1/chat/completions",
            body,
            "openai",
            "auto-copilot",
            isStreaming: false,
            timeoutCts.Token);

        var responseText = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            var message = ExtractErrorMessage(responseText) ?? Truncate(responseText, 300);
            return (null, $"auto-copilot 返回 {(int)response.StatusCode}: {message}");
        }

        var content = ExtractAssistantContent(responseText);
        if (string.IsNullOrWhiteSpace(content))
            return (null, "auto-copilot 未返回文本内容");

        return (content, null);
    }

    private static string BuildRequestBody(IReadOnlyList<string> models, bool strict)
    {
        var systemPrompt = """
            你是模型元数据补全助手。请根据模型名称填写：类型、参数规模、备注。
            只输出一个 JSON 数组，不要 Markdown 代码块，不要任何解释。
            数组每个元素格式：
            {"name":"原始模型名","type":"对话","paramSize":"未知","notes":"简短备注"}
            要求：
            1. name 必须与输入完全一致，输入中的每个模型都要输出一次，顺序一致。
            2. type 只能取：对话、推理、多模态、嵌入、图像、语音、重排序、代码、未知。
            3. paramSize 使用 7B、32B、70B、405B、MoE 等写法；不知道填 "未知"。
            4. notes 用简体中文，不超过 40 字，说明厂商、能力或适用场景；不确定就填 "未知"，禁止编造。
            5. 不要输出输入列表之外的模型。
            """;

        if (strict)
            systemPrompt += "\n上一次输出无法解析。请只输出合法 JSON 数组，不要代码块，不要解释。";

        var payload = new
        {
            model = "auto-copilot",
            stream = false,
            temperature = 0,
            max_tokens = MaxOutputTokens,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = "输入模型名（JSON 数组）：\n" + JsonSerializer.Serialize(models) }
            }
        };

        return JsonSerializer.Serialize(payload);
    }

    private static string? ExtractAssistantContent(string responseText)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return null;
            }

            var choice = choices[0];
            if (choice.TryGetProperty("message", out var message) &&
                message.TryGetProperty("content", out var content))
            {
                var text = ReadContent(content);
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }

            // 兼容少数返回 choices[0].text 的网关
            if (choice.TryGetProperty("text", out var textProp) &&
                textProp.ValueKind == JsonValueKind.String)
            {
                return textProp.GetString();
            }
        }
        catch (JsonException)
        {
            // 交给上层返回“未返回文本内容”
        }

        return null;
    }

    private static string? ReadContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString();

        if (content.ValueKind != JsonValueKind.Array)
            return null;

        var parts = new List<string>();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String)
            {
                parts.Add(part.GetString() ?? "");
            }
            else if (part.ValueKind == JsonValueKind.Object)
            {
                if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    parts.Add(text.GetString() ?? "");
                else if (part.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.String)
                    parts.Add(inner.GetString() ?? "");
            }
        }

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    private static string? ExtractErrorMessage(string responseText)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (!doc.RootElement.TryGetProperty("error", out var error))
                return null;

            if (error.ValueKind == JsonValueKind.String)
                return error.GetString();

            if (error.TryGetProperty("message", out var message))
                return message.GetString();
        }
        catch (JsonException)
        {
            // 不是 JSON，交给调用方截断原文
        }

        return null;
    }

    private static List<ModelInfo> Parse(string content, IReadOnlyList<string> requested)
    {
        var json = ExtractJson(content);
        if (json == null)
            return new();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array)
            {
                array = root;
            }
            else if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                array = models;
            }
            else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                array = data;
            }
            else
            {
                return new();
            }

            var result = new List<ModelInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var name = GetString(item, "name", "model", "id");
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var matched = MatchRequested(name.Trim(), requested);
                if (matched == null || !seen.Add(matched))
                    continue;

                result.Add(new ModelInfo
                {
                    Model = matched,
                    Type = TrimOrNull(GetString(item, "type", "category", "modelType", "model_type")),
                    ParamSize = TrimOrNull(GetString(
                        item,
                        "paramSize",
                        "param_size",
                        "parameterSize",
                        "parameter_size",
                        "size")),
                    Notes = TrimOrNull(GetString(
                        item,
                        "notes",
                        "note",
                        "remark",
                        "remarks",
                        "description")),
                    UpdatedAt = DateTime.UtcNow
                });
            }

            return result;
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private static string? ExtractJson(string content)
    {
        content = content.Trim();

        if (content.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = content.IndexOf('\n');
            if (firstNewline >= 0)
                content = content[(firstNewline + 1)..];

            var lastFence = content.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0)
                content = content[..lastFence];

            content = content.Trim();
        }

        var arrayStart = content.IndexOf('[');
        var arrayEnd = content.LastIndexOf(']');
        if (arrayStart >= 0 && arrayEnd > arrayStart)
            return content[arrayStart..(arrayEnd + 1)];

        var objectStart = content.IndexOf('{');
        var objectEnd = content.LastIndexOf('}');
        if (objectStart >= 0 && objectEnd > objectStart)
            return content[objectStart..(objectEnd + 1)];

        return null;
    }

    private static string? GetString(JsonElement obj, params string[] names)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                continue;

            foreach (var name in names)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value.GetString();
            }
        }

        return null;
    }

    private static string? MatchRequested(string candidate, IReadOnlyList<string> requested)
    {
        var exact = requested.FirstOrDefault(
            r => string.Equals(r, candidate, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
            return exact;

        var normalized = NormalizeName(candidate);
        return requested.FirstOrDefault(
            r => string.Equals(NormalizeName(r), normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>兼容 :free / provider/model 等写法，尽量把模型返回的名字对回输入清单。</summary>
    private static string NormalizeName(string name)
    {
        name = name.Trim();

        foreach (var suffix in new[] { ":free", "/free" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suffix.Length];
                break;
            }
        }

        var slash = name.LastIndexOf('/');
        if (slash >= 0 && slash < name.Length - 1)
            name = name[(slash + 1)..];

        return name;
    }

    private static List<string> NormalizeRequested(IReadOnlyList<string> models)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model))
                continue;

            var trimmed = model.Trim();
            if (trimmed.Length > 200)
                trimmed = trimmed[..200];

            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        return result;
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
