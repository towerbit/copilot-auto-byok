using copilot_auto_byok.Models;

namespace copilot_auto_byok.Services;

public class ResolvedTarget
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
}

public class ModelResolution
{
    public string RequestedModel { get; set; } = "";

    /// <summary>按优先级排列的候选，普通模型只有一个。</summary>
    public List<ResolvedTarget> Targets { get; set; } = new();

    public bool IsFastCopilot { get; set; }
}

public interface IModelResolver
{
    ModelResolution Resolve(string requestedModel, string protocol, AppConfiguration config);
}
