using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

/// <summary>
/// 把请求里的 model 字段解析成真实的 provider + model。
/// 支持三种写法：auto-copilot（固定绑定）、fast-copilot（候选池排名）、providerName,modelName（显式绑定）。
/// </summary>
public class ModelResolver : IModelResolver
{
    public const string AutoCopilotModel = "auto-copilot";
    public const string FastCopilotModel = "fast-copilot";

    /// <summary>单次请求最多尝试的候选数，避免极端情况下无限重试。</summary>
    private const int MaxFastCandidates = 3;

    private readonly IModelRanker _ranker;
    private readonly ILogger<ModelResolver> _logger;

    public ModelResolver(IModelRanker ranker, ILogger<ModelResolver> logger)
    {
        _ranker = ranker;
        _logger = logger;
    }

    public ModelResolution Resolve(string requestedModel, string protocol, AppConfiguration config)
    {
        if (requestedModel.Equals(FastCopilotModel, StringComparison.OrdinalIgnoreCase))
            return ResolveFastCopilot(protocol);

        if (requestedModel.Equals(AutoCopilotModel, StringComparison.OrdinalIgnoreCase))
        {
            return new ModelResolution
            {
                RequestedModel = requestedModel,
                Targets = { ResolveAutoCopilot(protocol, config) }
            };
        }

        return ResolveExplicit(requestedModel, config);
    }

    private ModelResolution ResolveFastCopilot(string protocol)
    {
        var providerType = NormalizeProtocol(protocol);
        var resolution = new ModelResolution
        {
            RequestedModel = FastCopilotModel,
            IsFastCopilot = true
        };

        foreach (var ranked in _ranker.GetRanking(providerType).Take(MaxFastCandidates))
        {
            resolution.Targets.Add(new ResolvedTarget
            {
                ProviderId = ranked.ProviderId,
                Model = ranked.Model
            });
        }

        if (resolution.Targets.Count > 0)
        {
            _logger.LogInformation(
                "fast-copilot resolved: protocol={Protocol}, candidates={Candidates}",
                providerType,
                string.Join(" > ", resolution.Targets.Select(t => $"{t.ProviderId},{t.Model}")));
            return resolution;
        }

        // fast-copilot 不做隐式回退：池空 / 全禁用 / 全配置错误 / 全冷却 都直接报不可用，
        // 否则用户会误以为请求仍在候选池内路由。
        var (message, retryAfter) = _ranker.DescribeUnavailable(providerType);
        _logger.LogWarning("fast-copilot unavailable ({Protocol}): {Message}", providerType, message);
        throw new ModelUnavailableException($"fast-copilot 不可用（{providerType}）：{message}", retryAfter);
    }

    private ResolvedTarget ResolveAutoCopilot(string protocol, AppConfiguration config)
    {
        var isAnthropic = string.Equals(protocol, "anthropic", StringComparison.OrdinalIgnoreCase);
        var binding = config.AutoCopilot;

        var raw = isAnthropic ? binding.AnthropicCurrentModel : binding.OpenAICurrentModel;
        var providerId = isAnthropic ? binding.AnthropicCurrentProviderId : binding.OpenAICurrentProviderId;

        if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrWhiteSpace(providerId))
            throw new InvalidOperationException($"AutoCopilot binding is not configured for protocol '{protocol}'.");

        var model = ExtractModelName(raw);
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException($"AutoCopilot binding for protocol '{protocol}' is malformed: '{raw}'.");

        return new ResolvedTarget { ProviderId = providerId, Model = model };
    }

    private ModelResolution ResolveExplicit(string requestedModel, AppConfiguration config)
    {
        var commaIndex = requestedModel.IndexOf(',');
        if (commaIndex <= 0 || commaIndex == requestedModel.Length - 1)
            throw new InvalidOperationException("Model name must use 'provider,model' format, or 'auto-copilot' / 'fast-copilot'.");

        var providerName = requestedModel[..commaIndex].Trim();
        var model = requestedModel[(commaIndex + 1)..].Trim();

        if (string.IsNullOrEmpty(providerName) || string.IsNullOrEmpty(model))
            throw new InvalidOperationException("Model name must use 'providerName,modelName' format, or 'auto-copilot' / 'fast-copilot'.");

        var provider = config.Providers.FirstOrDefault(p =>
            string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));

        if (provider == null)
            throw new InvalidOperationException($"Provider '{providerName}' not found for model '{requestedModel}'.");

        if (!provider.Models.Contains(model, StringComparer.Ordinal))
            throw new InvalidOperationException($"Model '{model}' is not configured under provider '{provider.Name}'.");

        return new ModelResolution
        {
            RequestedModel = requestedModel,
            Targets = { new ResolvedTarget { ProviderId = provider.Id, Model = model } }
        };
    }

    /// <summary>绑定值形如 "providerName,modelName"，取逗号后的模型名（兼容只有模型名的历史数据）。</summary>
    private static string ExtractModelName(string qualified)
    {
        var commaIndex = qualified.IndexOf(',');
        return commaIndex >= 0 ? qualified[(commaIndex + 1)..].Trim() : qualified.Trim();
    }

    private static string NormalizeProtocol(string protocol)
        => string.Equals(protocol, "anthropic", StringComparison.OrdinalIgnoreCase) ? "anthropic" : "openai";
}
