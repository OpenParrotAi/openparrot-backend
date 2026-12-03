namespace OpenParrot.Route.Services.Tools.Contracts;

/// <summary>
/// A deterministic tool-usage failure that is safe to describe to the model.
/// Never put argument values, resolved paths, upstream response bodies, or secrets
/// in the safe message or recovery hint.
/// </summary>
public sealed class ToolUsageException : Exception
{
    public ToolUsageException(
        string code,
        ToolExecutionFailureKind kind,
        string safeMessage,
        string? argumentPath = null,
        string? recoveryHint = null,
        Exception? innerException = null)
        : base(safeMessage, innerException)
    {
        Code = code;
        Kind = kind;
        SafeMessage = safeMessage;
        ArgumentPath = argumentPath;
        RecoveryHint = recoveryHint;
    }

    public string Code { get; }

    public ToolExecutionFailureKind Kind { get; }

    public string SafeMessage { get; }

    public string? ArgumentPath { get; }

    public string? RecoveryHint { get; }

    public ToolFailureInfo ToFailure() => new(
        Code,
        Kind,
        SafeMessage,
        IsModelCorrectable: true,
        ArgumentPath,
        RecoveryHint);
}
