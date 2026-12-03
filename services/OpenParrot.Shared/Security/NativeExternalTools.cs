namespace OpenParrot.Shared.Security;

/// <summary>Release boundary, deliberately independent of operator configuration.</summary>
public static class NativeExternalTools
{
    public static bool IsAvailable => false;
    public const string ErrorCode = "external_tools_disabled";
    public const string Message = "Native external tools are unavailable in version 1.0. Use MCP tools instead.";

    public static void RequireAvailable()
    {
        if (!IsAvailable)
            throw new InvalidOperationException(ErrorCode + ": " + Message);
    }
}
