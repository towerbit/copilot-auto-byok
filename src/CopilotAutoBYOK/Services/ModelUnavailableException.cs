namespace copilot_auto_byok.Services;

/// <summary>
/// fast-copilot 在没有任何可用候选时抛出。
/// 与 auto-copilot 不同，fast-copilot 不做隐式回退，直接让调用方知道"现在不可用"。
/// </summary>
public sealed class ModelUnavailableException : Exception
{
    public ModelUnavailableException(string message, TimeSpan? retryAfter = null)
        : base(message)
    {
        RetryAfter = retryAfter;
    }

    /// <summary>全部候选都在冷却时，最早解冻还需要多久。</summary>
    public TimeSpan? RetryAfter { get; }
}
