using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Llm;

public enum ExternalToolSandboxMode
{
    None,
    GVisor
}

public enum ExternalToolNetworkAccess
{
    Allow,
    Loopback,
    None
}

public enum ExternalToolRuntimeConfigFieldType
{
    String,
    Secret,
    Number,
    Boolean,
    Select
}

public sealed record ExternalToolRuntimeConfigOption(
    string Value,
    string Label
);

public sealed record ExternalToolRuntimeConfigField(
    string Key,
    string Label,
    string TargetEnvironmentVariable,
    ExternalToolRuntimeConfigFieldType Type = ExternalToolRuntimeConfigFieldType.String,
    string? Description = null,
    bool Required = false,
    IReadOnlyList<ExternalToolRuntimeConfigOption>? Options = null,
    string? DefaultValue = null
);

public sealed record ExternalToolCommand(
    string Path,
    string ParametersSchema,
    IReadOnlyList<string>? Arguments = null,
    string? Runner = null,
    bool PassArgumentsJsonOnStdin = true,
    int? MaxOutputBytes = null,
    string? WorkingDirectory = null,
    ExternalToolSandboxMode Sandbox = ExternalToolSandboxMode.None,
    ExternalToolNetworkAccess NetworkAccess = ExternalToolNetworkAccess.None,
    string? WritableDirectory = null,
    IReadOnlyList<string>? ReadOnlyDirectories = null,
    bool InheritEnvironment = false,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    IReadOnlyDictionary<string, string>? ArgumentEnvironmentVariables = null
);

public enum LlmMessageRole
{
    System,
    User,
    Assistant,
    Tool
}

public sealed record LlmToolCall(
    string ToolCallId,
    string ToolName,
    string ArgumentsJson,
    string? ThoughtSignature = null
);

public sealed record LlmMessage(
    LlmMessageRole Role,
    string Content,
    string? ToolCallId = null,
    string? Name = null,
    IReadOnlyList<LlmToolCall>? ToolCalls = null,
    IReadOnlyList<MessageAttachment>? Attachments = null,
    string? ProviderContinuationJson = null
);

public sealed record ToolDefinition(
    string Name,
    string Description,
    string? JsonSchema,
    string ExecutionKind,
    int TimeoutMs,
    IReadOnlyList<string>? AllowedAgents = null,
    string? RiskLevel = null,
    IReadOnlyList<ChannelKind>? AllowedChannels = null,
    ExternalToolCommand? Command = null,
    IReadOnlyList<ExternalToolRuntimeConfigField>? RuntimeConfigSchema = null,
    OpenParrot.Shared.Contracts.McpToolBinding? Mcp = null)
{
    public bool IsExternal()
    {
        return string.Equals(ExecutionKind, "external", StringComparison.OrdinalIgnoreCase);
    }

    public string GetRequiredParametersSchema()
    {
        var schema = !string.IsNullOrWhiteSpace(JsonSchema)
            ? JsonSchema
            : Command?.ParametersSchema;

        if (string.IsNullOrWhiteSpace(schema))
        {
            throw new InvalidOperationException($"Tool '{Name}' does not define a parameters schema.");
        }

        return schema;
    }
};

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(TextOutput), "text")]
[JsonDerivedType(typeof(ToolCallOutput), "tool_call")]
public abstract record LlmOutputItem;

public sealed record TextOutput(string Text) : LlmOutputItem;

public sealed record ToolCallOutput(
    string ToolCallId,
    string ToolName,
    string ArgumentsJson,
    string? ThoughtSignature = null
) : LlmOutputItem;

public sealed record LlmTurnRequest(
    string AgentId,
    LlmProviderKind Provider,
    string Model,
    string SystemPrompt,
    IReadOnlyList<LlmMessage> Messages,
    IReadOnlyList<ToolDefinition> Tools,
    int MaxToolIterations,
    int? MaxOutputTokens = null
);

public sealed record LlmTurnResult(
    string Provider,
    string Model,
    IReadOnlyList<LlmOutputItem> Output,
    bool IsFinal,
    int? InputTokens,
    int? OutputTokens,
    bool IsFallback = false,
    string? ProviderContinuationJson = null
);
