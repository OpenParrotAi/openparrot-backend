using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.ToolRunner;

internal sealed class ToolRunnerExecutionCoordinator(
    IToolRunnerSettingsClient settingsClient,
    IToolWorkerClient workerClient,
    ToolRunnerExecutionStateStore stateStore,
    ILogger<ToolRunnerExecutionCoordinator> logger,
    OpenParrotToolRunnerPolicyOptions policy)
{
    private readonly ConcurrentDictionary<string, ExecutionEntry> _executions = new(StringComparer.Ordinal);

    public async Task<ToolRunnerExecutionResponse> ExecuteAsync(
        ToolRunnerExecutionRequest request,
        CancellationToken cancellationToken)
        => await ExecuteAsync(request, null, cancellationToken);

    public async Task<ToolRunnerExecutionResponse> ExecuteAsync(
        ToolRunnerExecutionRequest request,
        byte[]? inputArchive,
        CancellationToken cancellationToken)
    {
        PruneCompletedEntries();
        var archiveDigest = inputArchive is null ? null : Convert.ToHexString(SHA256.HashData(inputArchive)).ToLowerInvariant();
        var fingerprint = ComputeFingerprint(request, archiveDigest);
        while (true)
        {
            if (_executions.TryGetValue(request.ExecutionId, out var existing))
            {
                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(existing.Fingerprint),
                        Encoding.UTF8.GetBytes(fingerprint)))
                {
                    return Failure(request, "tool_execution_conflict",
                        "The execution id is already associated with different tool inputs.");
                }

                return await existing.Execution.Value.WaitAsync(cancellationToken);
            }

            var entry = new ExecutionEntry(
                fingerprint,
                new Lazy<Task<ToolRunnerExecutionResponse>>(
                    () => ExecuteDurablyAsync(request, fingerprint, inputArchive, archiveDigest),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                DateTimeOffset.UtcNow);
            if (_executions.TryAdd(request.ExecutionId, entry))
            {
                return await entry.Execution.Value.WaitAsync(cancellationToken);
            }
        }
    }

    private async Task<ToolRunnerExecutionResponse> ExecuteDurablyAsync(
        ToolRunnerExecutionRequest request,
        string fingerprint,
        byte[]? inputArchive,
        string? archiveDigest)
    {
        var state = stateStore.Acquire(request.ExecutionId, fingerprint);
        if (state.Kind == ToolRunnerExecutionStateKind.Conflict)
        {
            return Failure(request, "tool_execution_conflict",
                "The execution id is already associated with different tool inputs.");
        }

        if (state.Kind == ToolRunnerExecutionStateKind.Completed)
        {
            return Failure(request, "tool_execution_result_unavailable",
                "The external tool execution already completed and its result is no longer available.");
        }

        if (state.Kind != ToolRunnerExecutionStateKind.Acquired)
        {
            return Failure(request, "tool_execution_uncertain",
                "The external tool execution outcome is uncertain and the command was not replayed.");
        }

        var response = NormalizeResponse(request, await ExecuteCoreAsync(request, inputArchive, archiveDigest), policy);
        if (!stateStore.MarkCompleted(request.ExecutionId, fingerprint))
        {
            logger.LogWarning(
                "ToolRunner could not durably mark an execution complete; future duplicate attempts will fail closed.");
        }

        return response;
    }

    private async Task<ToolRunnerExecutionResponse> ExecuteCoreAsync(ToolRunnerExecutionRequest request, byte[]? inputArchive, string? archiveDigest)
    {
        var remaining = request.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return Failure(request, "tool_timeout", "The external tool execution timed out.");
        }

        using var deadlineCts = new CancellationTokenSource(remaining);
        try
        {
            var bundleResult = await settingsClient.ResolveBundleAsync(request, deadlineCts.Token);
            if (bundleResult.Failure is not null)
            {
                return bundleResult.Failure;
            }

            var bundle = bundleResult.Bundle!;
            if (!string.Equals(bundle.ToolName, request.ToolName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(bundle.DefinitionDigest, request.DefinitionDigest, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(ToolRunnerDefinitionDigest.Compute(bundle.Definition), request.DefinitionDigest, StringComparison.OrdinalIgnoreCase))
            {
                return Failure(request, "tool_definition_changed",
                    "The external tool definition changed before execution.");
            }

            if (!bundle.Definition.IsExternal() || bundle.Definition.Command is null)
            {
                return Failure(request, "tool_not_configured", "The external tool is not configured for execution.");
            }

            if (bundle.Definition.Command.InheritEnvironment)
            {
                return Failure(request, "tool_not_permitted",
                    "External tools cannot inherit the ToolRunner service environment.");
            }

            return await workerClient.ExecuteAsync(
                new ToolWorkerExecutionRequest(
                    request,
                    bundle,
                    inputArchive is null ? null : Convert.ToBase64String(inputArchive),
                    archiveDigest),
                deadlineCts.Token);
        }
        catch (OperationCanceledException) when (deadlineCts.IsCancellationRequested)
        {
            return Failure(request, "tool_timeout", "The external tool execution timed out.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "ToolRunner dependency failed for execution {ExecutionId}.", request.ExecutionId);
            return Failure(request, "tool_runner_unavailable", "The external tool runner is unavailable.", transient: true);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "ToolRunner dependency returned invalid JSON for execution {ExecutionId}.", request.ExecutionId);
            return Failure(request, "tool_runner_invalid_response", "The external tool runner returned an invalid response.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ToolRunner failed execution {ExecutionId}.", request.ExecutionId);
            return Failure(request, "tool_runner_internal_error", "The external tool runner failed unexpectedly.");
        }
    }

    private void PruneCompletedEntries()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-15);
        foreach (var pair in _executions)
        {
            if (pair.Value.CreatedAt < cutoff && pair.Value.Execution.IsValueCreated && pair.Value.Execution.Value.IsCompleted)
            {
                _executions.TryRemove(pair.Key, out _);
            }
        }
    }

    internal static string ComputeFingerprint(ToolRunnerExecutionRequest request)
        => ComputeFingerprint(request, null);

    internal static string ComputeFingerprint(ToolRunnerExecutionRequest request, string? inputArchiveSha256)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            request.ToolName,
            request.DefinitionDigest,
            request.ArgumentsJson,
            request.Context,
            InputArchiveSha256 = inputArchiveSha256
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    internal static ToolRunnerExecutionResponse NormalizeResponse(
        ToolRunnerExecutionRequest request,
        ToolRunnerExecutionResponse? response,
        OpenParrotToolRunnerPolicyOptions policy)
    {
        if (response is null
            || !string.Equals(response.ExecutionId, request.ExecutionId, StringComparison.Ordinal)
            || !string.Equals(response.ToolName, request.ToolName, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(response.ResultJson)
            || Encoding.UTF8.GetByteCount(response.ResultJson) > policy.ResultJsonBytes
            || !IsValidResultJson(response.ResultJson)
            || (response.Success && (response.FailureCode is not null
                                     || response.SafeMessage is not null
                                     || response.IsTransient))
            || !IsValidOutputArchive(response, policy)
            || (!response.Success && (!IsSafeFailureCode(response.FailureCode, policy)
                                      || !IsSafeMessage(response.SafeMessage, policy))))
        {
            return Failure(request, "tool_runner_invalid_response",
                "The external tool worker returned an invalid response.");
        }

        return response;
    }

    private static bool IsValidOutputArchive(ToolRunnerExecutionResponse response, OpenParrotToolRunnerPolicyOptions policy)
    {
        if (response.OutputArchiveBase64 is null && response.OutputArchiveSha256 is null) return true;
        if (!response.Success || string.IsNullOrWhiteSpace(response.OutputArchiveBase64) || response.OutputArchiveSha256?.Length != 64) return false;
        try
        {
            var bytes = Convert.FromBase64String(response.OutputArchiveBase64);
            if (bytes.Length <= 0 || bytes.Length > policy.OutputArchiveBytes) return false;
            var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digest), Encoding.ASCII.GetBytes(response.OutputArchiveSha256.ToLowerInvariant()));
        }
        catch (FormatException) { return false; }
    }

    private static bool IsValidResultJson(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsSafeFailureCode(string? value, OpenParrotToolRunnerPolicyOptions policy) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= policy.FailureCodeCharacters
        && value.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    private static bool IsSafeMessage(string? value, OpenParrotToolRunnerPolicyOptions policy) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= policy.SafeMessageCharacters
        && !value.Any(char.IsControl);

    internal static ToolRunnerExecutionResponse Failure(
        ToolRunnerExecutionRequest request,
        string code,
        string safeMessage,
        bool transient = false) => new(
            request.ExecutionId,
            request.ToolName,
            "{}",
            false,
            code,
            safeMessage,
            transient);

    private sealed record ExecutionEntry(
        string Fingerprint,
        Lazy<Task<ToolRunnerExecutionResponse>> Execution,
        DateTimeOffset CreatedAt);
}

internal sealed record ToolRunnerBundleResolution(
    ToolRunnerExecutionBundle? Bundle,
    ToolRunnerExecutionResponse? Failure);

internal interface IToolRunnerSettingsClient
{
    Task<ToolRunnerBundleResolution> ResolveBundleAsync(
        ToolRunnerExecutionRequest request,
        CancellationToken cancellationToken);
}

internal sealed class ToolRunnerSettingsClient(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    ILogger<ToolRunnerSettingsClient> logger) : IToolRunnerSettingsClient
{
    private static readonly JsonSerializerOptions BundleJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<ToolRunnerBundleResolution> ResolveBundleAsync(
        ToolRunnerExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        using var response = await client.PostAsJsonAsync(
            BuildEndpoint(),
            new ToolRunnerExecutionBundleRequest(request.ToolName, request.DefinitionDigest),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new(null, ToolRunnerExecutionCoordinator.Failure(
                request, "tool_not_configured", "The external tool is not configured for execution."));
        }
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return new(null, ToolRunnerExecutionCoordinator.Failure(
                request, "tool_definition_changed", "The external tool definition changed before execution."));
        }
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Settings rejected ToolRunner execution bundle {ExecutionId} with status {StatusCode}.",
                request.ExecutionId,
                (int)response.StatusCode);
            return new(null, ToolRunnerExecutionCoordinator.Failure(
                request, "tool_runner_settings_unavailable", "The external tool configuration is unavailable.", transient: true));
        }

        var bundle = await response.Content.ReadFromJsonAsync<ToolRunnerExecutionBundle>(BundleJsonOptions, cancellationToken);
        return bundle is null
            ? new(null, ToolRunnerExecutionCoordinator.Failure(
                request, "tool_runner_invalid_response", "The external tool configuration is invalid."))
            : new(bundle, null);
    }

    private string BuildEndpoint()
    {
        var baseUrl = (configuration["OpenParrot:SettingsBaseUrl"]
            ?? throw new InvalidOperationException("OpenParrot:SettingsBaseUrl is required for the ToolRunner controller."))
            .TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("OpenParrot:SettingsBaseUrl must be an absolute HTTP(S) URL.");
        }

        return $"{baseUrl}/api/settings/runtime/tools/execution-bundle";
    }
}

internal interface IToolWorkerClient
{
    Task<ToolRunnerExecutionResponse> ExecuteAsync(
        ToolWorkerExecutionRequest request,
        CancellationToken cancellationToken);
}

internal sealed class ToolWorkerClient : IToolWorkerClient, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _client;
    private readonly OpenParrotToolRunnerPolicyOptions _policy;

    public ToolWorkerClient(IConfiguration configuration, OpenParrotToolRunnerPolicyOptions policy)
    {
        _policy = policy;
        var socketPath = ToolRunnerSocket.Resolve(configuration);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        _client = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri("http://tool-worker"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<ToolRunnerExecutionResponse> ExecuteAsync(
        ToolWorkerExecutionRequest request,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/worker/executions")
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        };
        using var response = await _client.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return ToolRunnerExecutionCoordinator.Failure(
                request.Execution,
                "tool_runner_worker_unavailable",
                "The external tool worker is unavailable.",
                transient: true);
        }

        if (response.Content.Headers.ContentLength > _policy.ResponseEnvelopeBytes)
        {
            return ToolRunnerExecutionCoordinator.Failure(
                request.Execution,
                "tool_runner_invalid_response",
                "The external tool worker returned an invalid response.");
        }

        var payload = await ReadBoundedAsync(response.Content, cancellationToken);
        if (payload is null)
        {
            return ToolRunnerExecutionCoordinator.Failure(
                request.Execution,
                "tool_runner_invalid_response",
                "The external tool worker returned an invalid response.");
        }

        var result = JsonSerializer.Deserialize<ToolRunnerExecutionResponse>(payload, JsonOptions);
        return result ?? ToolRunnerExecutionCoordinator.Failure(
            request.Execution,
            "tool_runner_invalid_response",
            "The external tool worker returned an invalid response.");
    }

    private async Task<byte[]?> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var destination = new MemoryStream();
        var buffer = new byte[_policy.ArchiveBufferBytes];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return destination.ToArray();
            }

            if (destination.Length + read > _policy.ResponseEnvelopeBytes)
            {
                return null;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    public void Dispose() => _client.Dispose();
}
