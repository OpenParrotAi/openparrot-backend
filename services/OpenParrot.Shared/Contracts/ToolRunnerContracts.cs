using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Shared.Contracts;

/// <summary>
/// Bounded transport limits shared by Route, the ToolRunner controller, and
/// the worker. The envelope ceiling accounts for worst-case JSON escaping of
/// the retained 1 MiB process output and bounded expanded arguments.
/// </summary>
/// <summary>
/// Secret-free execution request sent by Route to the ToolRunner controller.
/// The controller resolves the matching definition and runtime environment from
/// Settings immediately before dispatching the request to the isolated worker.
/// </summary>
public sealed record ToolRunnerExecutionRequest(
    string ExecutionId,
    string ToolName,
    string DefinitionDigest,
    string ArgumentsJson,
    ToolRunnerExecutionContext Context,
    DateTimeOffset Deadline);

public sealed record ToolRunnerExecutionContext(
    string AgentId,
    ChannelKind Channel,
    string RunId,
    string ToolCallId,
    string? UserId = null,
    string? WorkflowPlanId = null,
    string? WorkflowNodeId = null,
    string? CorrelationId = null,
    string? JobId = null,
    string? DelegationOwnerAgentId = null,
    string? WorkflowArtifactPlanId = null,
    string? WorkflowArtifactNodeId = null);

public sealed record ToolRunnerExecutionBundleRequest(
    string ToolName,
    string DefinitionDigest);

/// <summary>
/// Atomic Settings projection consumed only by ToolRunner. This is the sole
/// contract which combines a tool definition with decrypted runtime values.
/// </summary>
public sealed record ToolRunnerExecutionBundle(
    string ToolName,
    string DefinitionDigest,
    ToolDefinition Definition,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    DateTimeOffset DefinitionUpdatedAt,
    DateTimeOffset? RuntimeConfigUpdatedAt,
    SignedToolBundle.ToolOperatorConstraints? Constraints = null,
    string? PackageRevision = null);

/// <summary>
/// Controller-to-worker payload. It is carried only over the protected Unix
/// socket and must never be accepted on a TCP listener.
/// </summary>
public sealed record ToolWorkerExecutionRequest(
    ToolRunnerExecutionRequest Execution,
    ToolRunnerExecutionBundle Bundle,
    string? InputArchiveBase64 = null,
    string? InputArchiveSha256 = null);

public sealed record ToolRunnerExecutionResponse(
    string ExecutionId,
    string ToolName,
    string ResultJson,
    bool Success,
    string? FailureCode = null,
    string? SafeMessage = null,
    bool IsTransient = false,
    string? OutputArchiveBase64 = null,
    string? OutputArchiveSha256 = null);

/// <summary>
/// Produces the stable digest used to prevent a Route-cached definition from
/// being paired with a newer Settings definition at execution time.
/// </summary>
public static class ToolRunnerDefinitionDigest
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Compute(ToolDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var json = JsonSerializer.Serialize(definition, JsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }
}
