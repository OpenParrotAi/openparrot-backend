using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Tools.External;

/// <summary>
/// Dispatches external-tool work to the isolated ToolRunner controller. Route
/// never receives the tool's runtime environment and has no local subprocess
/// fallback when ToolRunner is unavailable.
/// </summary>
public interface IExternalToolRunner
{
    Task<ToolExecutionResult> RunAsync(ToolExecutionRequest request, ToolDefinition tool, CancellationToken cancellationToken);
}

public sealed class ExternalToolRunner : IExternalToolRunner
{
    public const string HttpClientName = "openparrot-tool-runner";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ExternalToolRunner> _logger;
    private readonly ToolRunnerWorkflowArchives? _archives;
    private OpenParrotToolRunnerPolicyOptions? _policy;
    private OpenParrotToolRunnerPolicyOptions Policy =>
        _policy ?? throw new InvalidOperationException("ToolRunner policy was not validated before dispatch.");

    public ExternalToolRunner(
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<ExternalToolRunner> logger)
        : this(config, httpClientFactory, logger, null, null)
    {
    }

    public ExternalToolRunner(
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<ExternalToolRunner> logger,
        ToolRunnerWorkflowArchives? archives)
        : this(config, httpClientFactory, logger, archives, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public ExternalToolRunner(
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<ExternalToolRunner> logger,
        ToolRunnerWorkflowArchives? archives,
        OpenParrotToolRunnerPolicyOptions? policy)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _archives = archives;
        _policy = policy;
    }

    public async Task<ToolExecutionResult> RunAsync(
        ToolExecutionRequest request,
        ToolDefinition tool,
        CancellationToken cancellationToken)
    {
        if (!NativeExternalTools.IsAvailable)
            return Failure(tool.Name, NativeExternalTools.ErrorCode, ToolExecutionFailureKind.PolicyDenied,
                NativeExternalTools.Message);

        if (!tool.IsExternal())
        {
            return Failure(tool.Name, "external_tool_required", ToolExecutionFailureKind.Configuration,
                "The configured tool is not an external tool.");
        }
        _policy ??= new OpenParrotToolRunnerPolicyOptions(_config);

        var normalizedRequest = request with
        {
            WorkflowArtifactPlanId = string.IsNullOrWhiteSpace(request.WorkflowArtifactPlanId)
                ? request.WorkflowPlanId
                : request.WorkflowArtifactPlanId,
            WorkflowArtifactNodeId = string.IsNullOrWhiteSpace(request.WorkflowArtifactNodeId)
                ? request.WorkflowNodeId
                : request.WorkflowArtifactNodeId
        };
        var timeoutMs = Math.Clamp(tool.TimeoutMs, 1, 600_000);
        var executionId = CreateExecutionId(normalizedRequest, tool.Name);
        var payload = new ToolRunnerExecutionRequest(
            executionId,
            tool.Name,
            ToolRunnerDefinitionDigest.Compute(tool),
            string.IsNullOrWhiteSpace(normalizedRequest.ArgumentsJson) ? "{}" : normalizedRequest.ArgumentsJson,
            new ToolRunnerExecutionContext(
                normalizedRequest.AgentId,
                normalizedRequest.Channel,
                normalizedRequest.RunId,
                normalizedRequest.ToolCallId,
                normalizedRequest.UserId,
                normalizedRequest.WorkflowPlanId,
                normalizedRequest.WorkflowNodeId,
                normalizedRequest.CorrelationId,
                normalizedRequest.JobId,
                normalizedRequest.DelegationOwnerAgentId,
                normalizedRequest.WorkflowArtifactPlanId,
                normalizedRequest.WorkflowArtifactNodeId),
            DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs));

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var message = new HttpRequestMessage(
                HttpMethod.Post,
                BuildEndpoint("/api/tool-runner/executions"));
            var form = new MultipartFormDataContent($"openparrot-{Guid.NewGuid():N}");
            form.Add(new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json"), "envelope");
            var inputArchive = _archives?.CreateInputArchive(normalizedRequest.WorkflowArtifactPlanId, normalizedRequest.WorkflowArtifactNodeId);
            if (inputArchive is not null)
            {
                form.Add(new ByteArrayContent(inputArchive) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tar") } }, "inputArchive", "inputs.tar");
            }
            message.Content = form;
            using var response = await client.SendAsync(
                message,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "ToolRunner rejected execution {ExecutionId} with status {StatusCode}.",
                    executionId,
                    (int)response.StatusCode);
                return Failure(tool.Name, "tool_runner_unavailable", ToolExecutionFailureKind.Transient,
                    "The external tool runner is unavailable.");
            }

            if (response.Content.Headers.ContentLength > Policy.ResponseEnvelopeBytes)
            {
                return Failure(tool.Name, "tool_runner_invalid_response", ToolExecutionFailureKind.Upstream,
                    "The external tool runner returned an invalid response.");
            }

            var multipartResult = await ReadMultipartResultAsync(response.Content, cancellationToken);
            if (multipartResult?.Result is null)
            {
                return Failure(tool.Name, "tool_runner_invalid_response", ToolExecutionFailureKind.Upstream,
                    "The external tool runner returned an invalid response.");
            }

            var result = JsonSerializer.Deserialize<ToolRunnerExecutionResponse>(multipartResult.Result, JsonOptions);
            if (result is null
                || !string.Equals(result.ExecutionId, executionId, StringComparison.Ordinal)
                || !string.Equals(result.ToolName, tool.Name, StringComparison.OrdinalIgnoreCase))
            {
                return Failure(tool.Name, "tool_runner_invalid_response", ToolExecutionFailureKind.Upstream,
                    "The external tool runner returned an invalid response.");
            }

            if (result.Success)
            {
                if (multipartResult.OutputArchive is not null)
                {
                    if (_archives is null
                        || string.IsNullOrWhiteSpace(normalizedRequest.WorkflowArtifactPlanId)
                        || string.IsNullOrWhiteSpace(normalizedRequest.WorkflowArtifactNodeId)
                        || string.IsNullOrWhiteSpace(multipartResult.OutputArchiveSha256))
                        return Failure(tool.Name, "tool_runner_invalid_response", ToolExecutionFailureKind.Upstream, "The external tool runner returned an unexpected output archive.");
                    _archives.ExtractOutputArchive(
                        normalizedRequest.WorkflowArtifactPlanId,
                        normalizedRequest.WorkflowArtifactNodeId,
                        multipartResult.OutputArchive,
                        multipartResult.OutputArchiveSha256,
                        executionId);
                }
                return new ToolExecutionResult(tool.Name, result.ResultJson, true);
            }

            var failureKind = MapFailureKind(result.FailureCode, result.IsTransient);
            return Failure(
                tool.Name,
                string.IsNullOrWhiteSpace(result.FailureCode) ? "external_tool_failed" : result.FailureCode,
                failureKind,
                string.IsNullOrWhiteSpace(result.SafeMessage)
                    ? "The external tool could not complete the request."
                    : result.SafeMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "ToolRunner transport failed for execution {ExecutionId}.", executionId);
            return Failure(tool.Name, "tool_runner_unavailable", ToolExecutionFailureKind.Transient,
                "The external tool runner is unavailable.");
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "ToolRunner returned malformed JSON for execution {ExecutionId}.", executionId);
            return Failure(tool.Name, "tool_runner_invalid_response", ToolExecutionFailureKind.Upstream,
                "The external tool runner returned an invalid response.");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "ToolRunner is not configured for execution {ExecutionId}.", executionId);
            return Failure(tool.Name, "tool_runner_not_configured", ToolExecutionFailureKind.Configuration,
                "The external tool runner is not configured.");
        }
    }

    private async Task<byte[]?> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var destination = new MemoryStream();
        var buffer = new byte[Policy.ArchiveBufferBytes];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return destination.ToArray();
            }

            if (destination.Length + read > Policy.ResponseEnvelopeBytes)
            {
                return null;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private async Task<MultipartToolRunnerResponse?> ReadMultipartResultAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var contentType = content.Headers.ContentType;
        if (contentType is null || !string.Equals(contentType.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase)) return null;
        var boundary = HeaderUtilities.RemoveQuotes(contentType.Parameters.FirstOrDefault(x => string.Equals(x.Name, "boundary", StringComparison.OrdinalIgnoreCase))?.Value).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 128) return null;
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var reader = new MultipartReader(boundary, stream) { BodyLengthLimit = Policy.ResponseEnvelopeBytes };
        byte[]? result = null;
        byte[]? outputArchive = null;
        string? outputDigest = null;
        while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)) continue;
            var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
            var limit = string.Equals(name, "outputArchive", StringComparison.Ordinal)
                ? Policy.OutputArchiveBytes
                : Policy.ResultJsonBytes;
            using var output = new MemoryStream();
            var buffer = new byte[Policy.ArchiveBufferBytes];
            while (true)
            {
                var read = await section.Body.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (output.Length + read > limit) return null;
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            if (string.Equals(name, "result", StringComparison.Ordinal)) result = output.ToArray();
            else if (string.Equals(name, "outputArchive", StringComparison.Ordinal))
            {
                outputArchive = output.ToArray();
                outputDigest = section.Headers?.TryGetValue("X-OpenParrot-SHA256", out var values) == true ? values.ToString() : null;
            }
        }
        return result is null ? null : new MultipartToolRunnerResponse(result, outputArchive, outputDigest);
    }

    private sealed record MultipartToolRunnerResponse(byte[] Result, byte[]? OutputArchive, string? OutputArchiveSha256);

    private string BuildEndpoint(string path)
    {
        var baseUrl = (_config["OpenParrot:ToolRunnerBaseUrl"]
            ?? throw new InvalidOperationException("OpenParrot:ToolRunnerBaseUrl is required."))
            .TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("OpenParrot:ToolRunnerBaseUrl must be an absolute HTTP(S) URL.");
        }

        return $"{baseUrl}{path}";
    }

    private static string CreateExecutionId(ToolExecutionRequest request, string toolName)
    {
        var identity = string.Join('\n', request.AgentId, request.RunId, request.ToolCallId, toolName);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"tool-{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    private static ToolExecutionFailureKind MapFailureKind(string? code, bool transient)
    {
        if (transient)
        {
            return ToolExecutionFailureKind.Transient;
        }

        return code?.ToLowerInvariant() switch
        {
            "invalid_arguments" => ToolExecutionFailureKind.InvalidArguments,
            "tool_definition_changed" or "tool_execution_conflict" => ToolExecutionFailureKind.Conflict,
            "tool_timeout" => ToolExecutionFailureKind.Timeout,
            "tool_not_configured" or "sandbox_unavailable" => ToolExecutionFailureKind.Configuration,
            "tool_not_permitted" or "sandbox_required" => ToolExecutionFailureKind.PolicyDenied,
            "external_tool_failed" or "tool_output_limit_exceeded" => ToolExecutionFailureKind.Upstream,
            _ => ToolExecutionFailureKind.Internal
        };
    }

    private static ToolExecutionResult Failure(
        string toolName,
        string code,
        ToolExecutionFailureKind kind,
        string safeMessage) => new(
            toolName,
            "{}",
            false,
            safeMessage,
            kind,
            new ToolFailureInfo(code, kind, safeMessage, IsModelCorrectable: kind == ToolExecutionFailureKind.InvalidArguments));

}
