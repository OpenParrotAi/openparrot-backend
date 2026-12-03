namespace OpenParrot.Route.Services.Tools.Contracts;

/// <summary>
/// An expected tool failure that is safe to summarize but must not be retried by
/// the model. Sensitive diagnostic details belong in the inner exception only.
/// </summary>
public sealed class ToolTerminalException : Exception
{
    public ToolTerminalException(
        string code,
        ToolExecutionFailureKind kind,
        string safeMessage,
        Exception? innerException = null)
        : base(safeMessage, innerException)
    {
        Code = code;
        Kind = kind;
        SafeMessage = safeMessage;
    }

    public string Code { get; }

    public ToolExecutionFailureKind Kind { get; }

    public string SafeMessage { get; }

    public ToolFailureInfo ToFailure() => new(
        Code,
        Kind,
        SafeMessage,
        IsModelCorrectable: false);
}
