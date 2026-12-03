using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public sealed class LlmProviderTimeoutException(
    LlmProviderKind provider,
    string model,
    TimeSpan timeout,
    Exception innerException)
    : LlmProviderCallException(
        provider,
        model,
        LlmProviderFailureKind.Availability,
        $"LLM provider {provider} timed out after {timeout.TotalSeconds:0} seconds while completing model '{model}'. " +
        $"Increase OpenParrot:Llm:{provider}:TimeoutSeconds (or OpenParrot:Llm:HttpTimeoutSeconds) if this model normally needs longer.",
        innerException: innerException)
{
    public TimeSpan Timeout { get; } = timeout;
}

public static class LlmHttpClientPolicy
{
    public const int DefaultRemoteTimeoutSeconds = 300;
    public const int DefaultOllamaTimeoutSeconds = 180;
    private const int MinimumTimeoutSeconds = 1;
    private const int MaximumTimeoutSeconds = 3600;

    public static TimeSpan ResolveTimeout(IConfiguration? config, LlmProviderKind provider)
    {
        var providerSeconds = config?.GetValue<int?>($"OpenParrot:Llm:{provider}:TimeoutSeconds");
        var globalSeconds = config?.GetValue<int?>("OpenParrot:Llm:HttpTimeoutSeconds");
        var defaultSeconds = provider == LlmProviderKind.Ollama
            ? DefaultOllamaTimeoutSeconds
            : DefaultRemoteTimeoutSeconds;
        var seconds = providerSeconds ?? globalSeconds ?? defaultSeconds;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, MinimumTimeoutSeconds, MaximumTimeoutSeconds));
    }

    public static LlmProviderTimeoutException CreateTimeoutException(
        LlmProviderKind provider,
        string model,
        IConfiguration? config,
        Exception innerException)
        => new(provider, model, ResolveTimeout(config, provider), innerException);
}
