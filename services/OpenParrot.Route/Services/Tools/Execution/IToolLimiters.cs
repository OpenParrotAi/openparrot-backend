using OpenParrot.Route.Services.Tools.Contracts;

namespace OpenParrot.Route.Services.Tools.Execution;

public readonly record struct ToolLeaseResult(bool Success, string? Error, IDisposable? Lease)
{
    public static ToolLeaseResult Failed(string error) => new(false, error, null);
    public static ToolLeaseResult Acquired(IDisposable lease) => new(true, null, lease);
}

/// <summary>
/// Per-scope (agent+tool or channel+tool) concurrency limiter.
/// Replaces the static <c>ActiveExecutionCounts</c> dictionary previously embedded in <c>ToolExecutor</c>.
/// </summary>
public interface IToolConcurrencyLimiter
{
    ToolLeaseResult TryAcquire(ToolExecutionRequest request);
}

public interface IToolRateLimiter
{
    string? TryReserve(ToolExecutionRequest request);
}
