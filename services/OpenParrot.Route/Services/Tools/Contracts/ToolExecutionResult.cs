namespace OpenParrot.Route.Services.Tools.Contracts;

public enum ToolExecutionFailureKind
{
    InvalidArguments,
    InvalidResource,
    Conflict,
    UnsupportedOperation,
    PolicyDenied,
    AuthenticationRequired,
    Configuration,
    Timeout,
    Transient,
    Upstream,
    Internal
}

public sealed record ToolFailureInfo(
    string Code,
    ToolExecutionFailureKind Kind,
    string SafeMessage,
    bool IsModelCorrectable,
    string? ArgumentPath = null,
    string? RecoveryHint = null);

public sealed record ToolExecutionResult(
    string ToolName,
    string ResultJson,
    bool Success,
    string? Error = null,
    ToolExecutionFailureKind? FailureKind = null,
    ToolFailureInfo? Failure = null)
{
    public ToolFailureInfo? EffectiveFailure => Failure ?? (Success
        ? null
        : new ToolFailureInfo(
            FailureKind == ToolExecutionFailureKind.InvalidArguments ? "invalid_arguments" : "tool_execution_failed",
            FailureKind ?? ToolExecutionFailureKind.Internal,
            FailureKind == ToolExecutionFailureKind.InvalidArguments
                ? "The tool arguments are invalid."
                : "The tool could not complete the requested operation.",
            FailureKind == ToolExecutionFailureKind.InvalidArguments));

    public string? SafeError => Success ? null : EffectiveFailure?.SafeMessage;
}
