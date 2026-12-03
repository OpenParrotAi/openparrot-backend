using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Contracts;

public sealed record McpToolBinding(string ServerId, string ToolName, string Revision);
public sealed record McpToolRecord(string Name, string ModelName, string Description, string InputSchema,
    string Revision, bool Approved = false, string RiskLevel = "high")
{
    public ToolDefinition ToDefinition(string serverId) => new(ModelName, Description, InputSchema,
        "mcp", 15000, RiskLevel: RiskLevel, Mcp: new(serverId, Name, Revision));
}
public sealed record McpToolApproval(string Name, string Revision, bool Approved, string RiskLevel);
public sealed record McpRuntimeConnection(string ServerId, bool Enabled, string Transport, string? Url,
    IReadOnlyList<McpToolRecord> Tools, bool HasUnsupportedConfiguration);
public sealed record McpDiscoverRequest(string ServerId);
public sealed record McpDiscoverResponse(IReadOnlyList<McpToolRecord> Tools, EgressFailure? Failure = null);
public sealed record McpCallRequest(McpToolBinding Binding, string ArgumentsJson, string RiskLevel);
public sealed record McpCallResponse(string? ResultJson, bool IsError = false, EgressFailure? Failure = null);

public static class McpJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web)
    { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
}
