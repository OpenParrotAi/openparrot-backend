using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.ToolRunner;

internal sealed partial class ToolWorkerExecutionEngine
{
    private const string DefaultPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    private readonly IConfiguration _configuration;
    private readonly ILogger<ToolWorkerExecutionEngine> _logger;
    private readonly WorkerPathPolicy _paths;
    private readonly SignedToolBundle _signedTools;
    private readonly SemaphoreSlim _concurrency;
    private readonly OpenParrotToolRunnerPolicyOptions _policy;
    private readonly ISandboxLauncherClient _sandboxLauncher;

    public ToolWorkerExecutionEngine(
        IConfiguration configuration,
        ILogger<ToolWorkerExecutionEngine> logger,
        SignedToolBundle? signedTools = null,
        OpenParrotToolRunnerPolicyOptions? policy = null,
        ISandboxLauncherClient? sandboxLauncher = null)
    {
        _configuration = configuration;
        _logger = logger;
        _paths = new WorkerPathPolicy(configuration);
        _signedTools = signedTools ?? SignedToolBundle.DevelopmentEmpty;
        _policy = policy ?? new OpenParrotToolRunnerPolicyOptions(configuration);
        _sandboxLauncher = sandboxLauncher ?? new GVisorSandboxLauncherClient(configuration, _policy);
        _concurrency = new SemaphoreSlim(_policy.MaximumConcurrency);
    }

    public async Task<ToolRunnerExecutionResponse> ExecuteAsync(
        ToolWorkerExecutionRequest request,
        CancellationToken cancellationToken)
    {
        if (!await _concurrency.WaitAsync(0, cancellationToken))
        {
            return Failure(request, "tool_worker_busy", "The external tool worker is busy.", transient: true);
        }

        string? stagedInputRoot = null;
        try
        {
            // Reject an invalid signed envelope before touching any staging path.
            // This also prevents path availability from becoming an oracle for
            // unauthenticated or altered tool definitions.
            ValidateBundle(request);
            var remaining = ResolveExecutionTimeout(request, DateTimeOffset.UtcNow);
            if (remaining <= TimeSpan.Zero)
            {
                return Failure(request, "tool_timeout", "The external tool execution timed out.");
            }

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadlineCts.CancelAfter(remaining);
            stagedInputRoot = BoundedToolInputArchive.Extract(request, _paths.WorkspaceRoot, _policy);
            return await ExecuteCoreAsync(request, stagedInputRoot, DateTimeOffset.UtcNow.Add(remaining), deadlineCts.Token);
        }
        catch (OperationCanceledException)
        {
            return Failure(request, "tool_timeout", "The external tool execution timed out.");
        }
        catch (WorkerPolicyException ex)
        {
            return Failure(request, ex.Code, ex.SafeMessage);
        }
        catch (OutputLimitExceededException)
        {
            return Failure(request, "tool_output_limit_exceeded",
                "The external tool exceeded its output limit.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "External tool execution {ExecutionId} failed unexpectedly.", request.Execution.ExecutionId);
            return Failure(request, "external_tool_failed", "The external tool failed unexpectedly.");
        }
        finally
        {
            BoundedToolInputArchive.Cleanup(stagedInputRoot);
            _concurrency.Release();
        }
    }

    internal static TimeSpan ResolveExecutionTimeout(
        ToolWorkerExecutionRequest request,
        DateTimeOffset now)
    {
        if (request.Bundle?.Definition is null || request.Bundle.Definition.TimeoutMs <= 0)
        {
            throw new WorkerPolicyException("tool_not_configured", "The external tool timeout is invalid.");
        }

        var definitionTimeout = TimeSpan.FromMilliseconds(Math.Clamp(
            request.Bundle.Definition.TimeoutMs,
            1,
            600_000));
        var remaining = request.Execution.Deadline - now;
        return remaining < definitionTimeout ? remaining : definitionTimeout;
    }

    private async Task<ToolRunnerExecutionResponse> ExecuteCoreAsync(
        ToolWorkerExecutionRequest request,
        string? stagedInputRoot,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        var definition = request.Bundle.Definition;
        var command = definition.Command!;
        var constraints = _signedTools.GetConstraints(request.Execution.ToolName);
        SignedToolBundle.ValidateConstraints(definition, constraints);
        var runner = NormalizeRunner(command.Runner);
        EnsureRunnerAllowed(runner);
        if (command.ReadOnlyDirectories is { Count: > 0 } || !string.IsNullOrWhiteSpace(command.WorkingDirectory))
            throw new WorkerPolicyException("tool_not_permitted", "External tools may mount only their signed bundle, bounded input, and private output.");
        var writableDirectory = _paths.ResolveWritableDirectory(request.Execution, command);
        string? environmentPath = null;
        try
        {
        var effectiveWorkingDirectory = writableDirectory;
        var expandedArguments = ExpandArguments(command.Arguments, request.Execution.ArgumentsJson);
        EnsureArgumentsBounded(expandedArguments);
        var environment = BuildEnvironment(request, effectiveWorkingDirectory, writableDirectory, stagedInputRoot);
        environmentPath = SandboxLaunchEnvironment.Write(_paths.WorkspaceRoot, request.Execution.ExecutionId, environment);
        var maxRetainedBytes = Math.Clamp(
            Math.Min(command.MaxOutputBytes ?? _policy.DefaultRetainedOutputBytes,
                constraints?.MaxOutputBytes ?? int.MaxValue), 1, _policy.MaximumRetainedOutputBytes);
        var effectiveDeadline = constraints?.TimeoutMs is { } constrainedTimeout
            ? new[] { deadline, DateTimeOffset.UtcNow.AddMilliseconds(constrainedTimeout) }.Min()
            : deadline;
        var sandboxImage = _configuration["OpenParrot:ToolRunner:Sandbox:Image"]
            ?? throw new WorkerPolicyException("sandbox_unavailable", "The pinned sandbox image is not configured.");
        var imageDelimiter = sandboxImage.LastIndexOf("@sha256:", StringComparison.Ordinal);
        if (imageDelimiter < 0)
            throw new WorkerPolicyException("sandbox_unavailable", "The pinned sandbox image is invalid.");
        var launch = await _sandboxLauncher.ExecuteAsync(new SandboxLaunchRequest(
            request.Execution.ExecutionId,
            request.Execution.ToolName,
            request.Execution.DefinitionDigest,
            command.Path,
            _signedTools.GetFileDigest(request.Execution.ToolName, command.Path),
            sandboxImage[(imageDelimiter + 8)..],
            runner,
            expandedArguments,
            constraints?.NetworkAccess ?? command.NetworkAccess,
            effectiveDeadline,
            maxRetainedBytes,
            command.PassArgumentsJsonOnStdin ? request.Execution.ArgumentsJson : null,
            stagedInputRoot is not null,
            request.Bundle.PackageRevision), cancellationToken);
        if (!launch.Success)
            return Failure(request,
                launch.FailureCode ?? "external_tool_failed",
                launch.SafeMessage ?? "The external tool failed.",
                transient: launch.FailureCode == "sandbox_unavailable");

            var resultJson = JsonSerializer.Serialize(new
            {
                commandPath = command.Path,
                runner,
                arguments = expandedArguments,
                sandboxed = true,
                sandboxRuntime = "gvisor",
                networkAccess = command.NetworkAccess,
                exitCode = launch.ExitCode,
                stdout = launch.StandardOutput,
                stdoutTruncated = launch.StandardOutputTruncated,
                stderrTruncated = launch.StandardErrorTruncated
            });
            var outputArchive = BoundedToolOutputArchive.Create(writableDirectory, _policy);
            return new ToolRunnerExecutionResponse(
                request.Execution.ExecutionId,
                request.Execution.ToolName,
                resultJson,
                true,
                OutputArchiveBase64: outputArchive?.Base64,
                OutputArchiveSha256: outputArchive?.Sha256);
        }
        finally
        {
            SandboxLaunchEnvironment.Cleanup(environmentPath);
            BoundedToolOutputArchive.Cleanup(writableDirectory);
        }
    }

    private void ValidateBundle(ToolWorkerExecutionRequest request)
    {
        try
        {
            _signedTools.VerifyDefinition(request.Bundle.Definition, request.Execution.DefinitionDigest);
        }
        catch (InvalidOperationException)
        {
            throw new WorkerPolicyException("tool_signature_invalid", "The external tool bundle could not be verified.");
        }
        if (!string.Equals(request.Execution.ToolName, request.Bundle.ToolName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(request.Execution.DefinitionDigest, request.Bundle.DefinitionDigest, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                ToolRunnerDefinitionDigest.Compute(request.Bundle.Definition),
                request.Execution.DefinitionDigest,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkerPolicyException("tool_definition_changed",
                "The external tool definition changed before execution.");
        }
        if (!string.Equals(_signedTools.GetManagedRevision(request.Execution.ToolName),
                request.Bundle.PackageRevision, StringComparison.OrdinalIgnoreCase))
            throw new WorkerPolicyException("tool_definition_changed", "The signed package revision changed.");

        var definition = request.Bundle.Definition;
        if (!definition.IsExternal() || definition.Command is null)
        {
            throw new WorkerPolicyException("tool_not_configured", "The external tool is not configured for execution.");
        }
        if (definition.Command.InheritEnvironment)
        {
            throw new WorkerPolicyException("tool_not_permitted",
                "External tools cannot inherit the ToolRunner service environment.");
        }
        if (definition.Command.Sandbox != ExternalToolSandboxMode.GVisor)
        {
            throw new WorkerPolicyException("sandbox_required",
                "External tools must use the gVisor sandbox.");
        }
        if (!Enum.IsDefined(definition.Command.NetworkAccess))
        {
            throw new WorkerPolicyException("tool_not_permitted",
                "The external tool network policy is invalid.");
        }
        if (definition.AllowedAgents is { Count: > 0 }
            && !definition.AllowedAgents.Contains(request.Execution.Context.AgentId, StringComparer.OrdinalIgnoreCase))
        {
            throw new WorkerPolicyException("tool_not_permitted",
                "The external tool is not permitted for this agent.");
        }
        if (definition.AllowedChannels is { Count: > 0 }
            && !definition.AllowedChannels.Contains(request.Execution.Context.Channel))
        {
            throw new WorkerPolicyException("tool_not_permitted",
                "The external tool is not permitted for this channel.");
        }
        var constraints = _signedTools.GetConstraints(definition.Name);
        SignedToolBundle.ValidateConstraints(definition, constraints);
        if (constraints?.AllowedAgents is { } agents
            && !agents.Contains(request.Execution.Context.AgentId, StringComparer.OrdinalIgnoreCase))
            throw new WorkerPolicyException("tool_not_permitted", "The operator has not allowed this agent.");
        if (constraints?.AllowedChannels is { } channels
            && !channels.Contains(request.Execution.Context.Channel))
            throw new WorkerPolicyException("tool_not_permitted", "The operator has not allowed this channel.");
        ValidateRuntimeEnvironment(definition, request.Bundle.EnvironmentVariables);
        if (!WorkerArgumentValidator.IsValid(definition, request.Execution.ArgumentsJson))
        {
            throw new WorkerPolicyException("invalid_arguments", "The external tool arguments are invalid.");
        }
    }

    private static void ValidateRuntimeEnvironment(
        ToolDefinition definition,
        IReadOnlyDictionary<string, string> runtimeEnvironment)
    {
        var fields = definition.RuntimeConfigSchema ?? [];
        var fieldsByTarget = new Dictionary<string, ExternalToolRuntimeConfigField>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!EnvironmentNameRegex().IsMatch(field.TargetEnvironmentVariable)
                || IsReservedEnvironmentName(field.TargetEnvironmentVariable)
                || !fieldsByTarget.TryAdd(field.TargetEnvironmentVariable, field)
                || !Enum.IsDefined(field.Type)
                || field.Type == ExternalToolRuntimeConfigFieldType.Select
                    && (field.Options is null || field.Options.Count == 0)
                || field.Type == ExternalToolRuntimeConfigFieldType.Secret
                    && !string.IsNullOrWhiteSpace(field.DefaultValue))
            {
                throw new WorkerPolicyException("tool_environment_invalid",
                    "The external tool runtime environment schema is invalid.");
            }
        }

        foreach (var variable in runtimeEnvironment)
        {
            if (!fieldsByTarget.TryGetValue(variable.Key, out var field)
                || !IsRuntimeValueValid(field, variable.Value))
            {
                throw new WorkerPolicyException("tool_environment_invalid",
                    "The external tool runtime environment does not match its current schema.");
            }
        }

        foreach (var field in fields.Where(field => field.Required))
        {
            if (!runtimeEnvironment.TryGetValue(field.TargetEnvironmentVariable, out var value)
                || string.IsNullOrWhiteSpace(value))
            {
                throw new WorkerPolicyException("tool_not_configured",
                    "The external tool runtime environment is incomplete.");
            }
        }
    }

    private static bool IsRuntimeValueValid(ExternalToolRuntimeConfigField field, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
        {
            return false;
        }

        return field.Type switch
        {
            ExternalToolRuntimeConfigFieldType.String or ExternalToolRuntimeConfigFieldType.Secret => true,
            ExternalToolRuntimeConfigFieldType.Number => double.TryParse(
                value,
                NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture,
                out _),
            ExternalToolRuntimeConfigFieldType.Boolean => bool.TryParse(value, out _),
            ExternalToolRuntimeConfigFieldType.Select => field.Options?.Any(option =>
                string.Equals(option.Value, value, StringComparison.OrdinalIgnoreCase)) == true,
            _ => false
        };
    }

    private IReadOnlyDictionary<string, string> BuildEnvironment(
        ToolWorkerExecutionRequest request,
        string workingDirectory,
        string writableDirectory,
        string? inputDirectory)
    {
        var execution = request.Execution;
        var command = request.Bundle.Definition.Command!;
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = DefaultPath,
            ["HOME"] = writableDirectory,
            ["TMPDIR"] = writableDirectory,
            ["OPENPARROT_AGENT_ID"] = execution.Context.AgentId,
            ["OPENPARROT_TOOL_NAME"] = execution.ToolName,
            ["OPENPARROT_RUN_ID"] = execution.Context.RunId,
            ["OPENPARROT_TOOL_CALL_ID"] = execution.Context.ToolCallId,
            ["OPENPARROT_CHANNEL"] = execution.Context.Channel.ToString(),
            ["OPENPARROT_TOOL_NETWORK"] = command.NetworkAccess.ToString(),
            ["OPENPARROT_TOOL_WORKSPACE_ROOT"] = _paths.WorkspaceRoot,
            ["OPENPARROT_TOOL_WORKING_DIR"] = workingDirectory,
            ["OPENPARROT_TOOL_WRITABLE_DIR"] = writableDirectory
        };

        AddOptional(environment, "OPENPARROT_USER_ID", execution.Context.UserId);
        AddOptional(environment, "OPENPARROT_WORKFLOW_PLAN_ID", execution.Context.WorkflowPlanId);
        AddOptional(environment, "OPENPARROT_WORKFLOW_NODE_ID", execution.Context.WorkflowNodeId);
        AddOptional(environment, "OPENPARROT_WORKFLOW_ARTIFACT_PLAN_ID", execution.Context.WorkflowArtifactPlanId);
        AddOptional(environment, "OPENPARROT_WORKFLOW_ARTIFACT_NODE_ID", execution.Context.WorkflowArtifactNodeId);
        AddOptional(environment, "OPENPARROT_TOOL_INPUT_DIR", inputDirectory);

        var artifactPlanId = execution.Context.WorkflowArtifactPlanId ?? execution.Context.WorkflowPlanId;
        var artifactNodeId = execution.Context.WorkflowArtifactNodeId ?? execution.Context.WorkflowNodeId;
        if (!string.IsNullOrWhiteSpace(artifactPlanId) && !string.IsNullOrWhiteSpace(artifactNodeId))
        {
            environment["OPENPARROT_WORKFLOW_OUTPUT_DIR"] = writableDirectory;
            environment["OPENPARROT_WORKFLOW_OUTPUT_RESULT_FILE"] = Path.Combine(writableDirectory, "result.json");
            if (inputDirectory is not null)
                environment["OPENPARROT_WORKFLOW_INPUT_MANIFEST"] = Path.Combine(inputDirectory, ".openparrot-input-manifest.json");
        }

        AddConfiguredEnvironment(environment, command.EnvironmentVariables);
        if (command.ArgumentEnvironmentVariables is not null)
        {
            using var arguments = JsonDocument.Parse(execution.ArgumentsJson);
            foreach (var variable in command.ArgumentEnvironmentVariables)
            {
                AddConfiguredEnvironmentVariable(
                    environment,
                    variable.Key,
                    ResolvePlaceholder(arguments.RootElement, variable.Value));
            }
        }
        AddConfiguredEnvironment(environment, request.Bundle.EnvironmentVariables);

        var totalBytes = environment.Sum(pair => Encoding.UTF8.GetByteCount(pair.Key) + Encoding.UTF8.GetByteCount(pair.Value));
        if (totalBytes > _policy.MaximumEnvironmentBytes)
        {
            throw new WorkerPolicyException("tool_environment_too_large",
                "The external tool runtime environment exceeds the maximum size.");
        }

        return environment;
    }

    private static void AddConfiguredEnvironment(
        IDictionary<string, string> target,
        IReadOnlyDictionary<string, string>? values)
    {
        if (values is null)
        {
            return;
        }

        foreach (var variable in values)
        {
            AddConfiguredEnvironmentVariable(target, variable.Key, variable.Value);
        }
    }

    private static void AddConfiguredEnvironmentVariable(
        IDictionary<string, string> target,
        string name,
        string value)
    {
        if (!EnvironmentNameRegex().IsMatch(name)
            || IsReservedEnvironmentName(name))
        {
            throw new WorkerPolicyException("tool_environment_invalid",
                "The external tool environment contains a reserved or invalid variable name.");
        }
        if (value.Contains('\0') || Encoding.UTF8.GetByteCount(value) > 128 * 1024)
        {
            throw new WorkerPolicyException("tool_environment_invalid",
                "The external tool environment contains an invalid value.");
        }

        target[name] = value;
    }

    private static bool IsReservedEnvironmentName(string name)
        => name is "PATH" or "HOME" or "TMPDIR"
           || name.StartsWith("OPENPARROT_", StringComparison.OrdinalIgnoreCase);

    private static void AddOptional(IDictionary<string, string> environment, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            environment[key] = value;
        }
    }

    private static string NormalizeRunner(string? runner)
    {
        if (string.IsNullOrWhiteSpace(runner) || string.Equals(runner, "exec", StringComparison.OrdinalIgnoreCase))
        {
            return "exec";
        }
        if (string.Equals(runner, "sh", StringComparison.OrdinalIgnoreCase))
        {
            return "sh";
        }

        throw new WorkerPolicyException("runner_not_allowed", "The external tool runner is not allowed.");
    }

    private void EnsureRunnerAllowed(string runner)
    {
        var configured = _configuration["OpenParrot:Tools:AllowedRunners"];
        var allowed = string.IsNullOrWhiteSpace(configured)
            ? new HashSet<string>(["exec", "sh"], StringComparer.OrdinalIgnoreCase)
            : configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!allowed.Contains(runner))
        {
            throw new WorkerPolicyException("runner_not_allowed", "The external tool runner is not allowed.");
        }
    }

    private static string[] ExpandArguments(IReadOnlyList<string>? templates, string argumentsJson)
    {
        if (templates is null || templates.Count == 0)
        {
            return [];
        }

        using var document = JsonDocument.Parse(argumentsJson);
        return templates.Select(template => PlaceholderRegex().Replace(
            template,
            match => ResolvePlaceholder(document.RootElement, match.Groups[1].Value))).ToArray();
    }

    private static string ResolvePlaceholder(JsonElement root, string placeholder)
    {
        var current = root;
        foreach (var segment in placeholder.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                throw new WorkerPolicyException("invalid_arguments",
                    "The external tool arguments do not satisfy the command template.");
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString() ?? string.Empty,
            JsonValueKind.Object or JsonValueKind.Array => current.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => current.ToString()
        };
    }

    private void EnsureArgumentsBounded(IReadOnlyList<string> arguments)
    {
        if (arguments.Count > _policy.MaximumArgumentCount
            || arguments.Sum(Encoding.UTF8.GetByteCount) > _policy.MaximumArgumentBytes
            || arguments.Any(argument => argument.Contains('\0')))
        {
            throw new WorkerPolicyException("invalid_arguments", "The external tool arguments exceed the execution limits.");
        }
    }

    private static async Task<StreamCapture> ReadStreamAsync(
        Stream stream,
        int maxRetainedBytes,
        Action<int> accountOutput,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            accountOutput(read);
            if (buffer.Length < maxRetainedBytes)
            {
                var retained = Math.Min(read, maxRetainedBytes - (int)buffer.Length);
                await buffer.WriteAsync(chunk.AsMemory(0, retained), cancellationToken);
            }
        }

        return new StreamCapture(Encoding.UTF8.GetString(buffer.ToArray()), total > maxRetainedBytes);
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private static ToolRunnerExecutionResponse Failure(
        ToolWorkerExecutionRequest request,
        string code,
        string safeMessage,
        bool transient = false) => new(
            request.Execution.ExecutionId,
            request.Execution.ToolName,
            "{}",
            false,
            code,
            safeMessage,
            transient);

    private sealed record StreamCapture(string Text, bool Truncated);
    private sealed class OutputLimitExceededException : Exception;

    [GeneratedRegex("\\{\\{([A-Za-z0-9_.]+)\\}\\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentNameRegex();
}
