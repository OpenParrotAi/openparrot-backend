using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.External;
using OpenParrot.Route.Services.Tools.Execution;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Route.Services;

public sealed class ToolExecutor(
    IToolRegistry toolRegistry,
    IToolArgumentValidator toolArgumentValidator,
    AgentRuntimeConfigResolver agentRuntimeConfigResolver,
    IToolPolicyService toolPolicyService,
    IExternalToolRunner externalToolRunner,
    IToolConcurrencyLimiter concurrencyLimiter,
    IToolRateLimiter rateLimiter,
    IBuiltinToolDispatcher builtinToolDispatcher,
    OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints serviceEndpoints,
    ILogger<ToolExecutor> logger,
    IMcpToolRunner? mcpToolRunner = null, ProjectRuntime? projectRuntime = null) : IToolExecutor
{
    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken cancellationToken)
    {
        request = request with
        {
            WorkflowArtifactPlanId = string.IsNullOrWhiteSpace(request.WorkflowArtifactPlanId)
                ? request.WorkflowPlanId
                : request.WorkflowArtifactPlanId,
            WorkflowArtifactNodeId = string.IsNullOrWhiteSpace(request.WorkflowArtifactNodeId)
                ? request.WorkflowNodeId
                : request.WorkflowArtifactNodeId
        };

        var tool = toolRegistry.GetTool(request.AgentId, request.ToolName);
        if (tool is null)
        {
            return TerminalFailure(
                request.ToolName,
                "Tool is not registered or not allowed for the agent.",
                "tool_unavailable",
                ToolExecutionFailureKind.PolicyDenied,
                "The requested tool is unavailable for this run.");
        }

        if (tool.IsExternal() && !NativeExternalTools.IsAvailable)
            return TerminalFailure(tool.Name, NativeExternalTools.Message, NativeExternalTools.ErrorCode,
                ToolExecutionFailureKind.PolicyDenied, NativeExternalTools.Message);

        var agentConfig = agentRuntimeConfigResolver.Resolve(request.AgentId);
        var blocked = toolPolicyService.EvaluateTool(request.AgentId, request.Channel, agentConfig, tool);
        if (blocked is not null)
        {
            return TerminalFailure(
                tool.Name,
                blocked.Reason,
                "tool_not_permitted",
                ToolExecutionFailureKind.PolicyDenied,
                "The requested tool is not permitted for this run.");
        }

        if (PersonalVaultStoragePolicy.RequiresPersonalVault(request)
            && PersonalVaultStoragePolicy.IsGenericTextWriteTool(tool.Name))
        {
            const string message = "User-owned files must be stored in the current user's personal vault, not the internal agent workspace.";
            return new ToolExecutionResult(
                tool.Name,
                "{}",
                false,
                message,
                ToolExecutionFailureKind.PolicyDenied,
                new ToolFailureInfo(
                    "personal_vault_required",
                    ToolExecutionFailureKind.PolicyDenied,
                    message,
                    IsModelCorrectable: true,
                    RecoveryHint: "Use vault_write_file for supported UTF-8 files or vault_create_note/vault_append_note for Markdown notes. If the personal vault is unavailable or read-only, explain that no file was created."));
        }

        if (PersonalVaultStoragePolicy.IsWorkflowArtifactNode(request)
            && PersonalVaultStoragePolicy.IsPersonalVaultTool(tool.Name))
        {
            const string message = "Personal vault tools are unavailable inside workflow-node runs.";
            return new ToolExecutionResult(
                tool.Name,
                "{}",
                false,
                message,
                ToolExecutionFailureKind.PolicyDenied,
                new ToolFailureInfo(
                    "workflow_node_vault_unavailable",
                    ToolExecutionFailureKind.PolicyDenied,
                    message,
                    IsModelCorrectable: true,
                    RecoveryHint: "Use the supplied workflow inputs and predecessor artifacts, and write the deliverable beneath the current node output directory with the appropriate file tool."));
        }

        var projectRun = projectRuntime is null ? null : await projectRuntime.RunAsync(request.RunId, cancellationToken);
        if (projectRun is not null && (tool.Name is "settings_memory_read" or "settings_memory_write" or "settings_read" or "settings_write"))
            return TerminalFailure(tool.Name, "Global memory is unavailable in project chats.", "project_memory_isolated", ToolExecutionFailureKind.PolicyDenied, "Use project knowledge instead.");
        if (tool.Name.StartsWith("project_", StringComparison.Ordinal) && (projectRun is null || PersonalVaultStoragePolicy.IsWorkflowArtifactNode(request)))
            return TerminalFailure(tool.Name, "Project tools are unavailable here.", "project_unavailable", ToolExecutionFailureKind.PolicyDenied, "No project vault access is available for this run.");
        var validation = toolArgumentValidator.Validate(tool, request.ArgumentsJson);
        if (!validation.IsValid)
        {
            return new ToolExecutionResult(
                tool.Name,
                "{}",
                false,
                validation.Error ?? "Tool arguments are invalid.",
                ToolExecutionFailureKind.InvalidArguments,
                new ToolFailureInfo(
                    validation.ErrorCode ?? "invalid_arguments",
                    ToolExecutionFailureKind.InvalidArguments,
                    validation.Error ?? "Tool arguments are invalid.",
                    IsModelCorrectable: true,
                    validation.ArgumentPath,
                    string.Equals(tool.Name, "folder_view", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(validation.ArgumentPath, "path", StringComparison.OrdinalIgnoreCase)
                            ? "Provide a non-blank workspace directory path. Use '.' to inspect the workspace root."
                            : validation.RecoveryHint));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, tool.TimeoutMs)));

        var concurrencyLease = concurrencyLimiter.TryAcquire(request);
        if (!concurrencyLease.Success)
        {
            return TerminalFailure(
                tool.Name,
                concurrencyLease.Error,
                "tool_concurrency_limited",
                ToolExecutionFailureKind.Transient,
                "The tool cannot run because its execution limit is currently reached.");
        }

        try
        {
            var rateLimitError = rateLimiter.TryReserve(request);
            if (rateLimitError is not null)
            {
                return TerminalFailure(
                    tool.Name,
                    rateLimitError,
                    "tool_rate_limited",
                    ToolExecutionFailureKind.Transient,
                    "The tool is currently rate-limited.");
            }

            if (string.Equals(tool.ExecutionKind, "mcp", StringComparison.OrdinalIgnoreCase))
            {
                if (mcpToolRunner is null || tool.Mcp is null)
                    return TerminalFailure(tool.Name, "MCP execution is unavailable.", "mcp_unavailable",
                        ToolExecutionFailureKind.PolicyDenied, "MCP execution is unavailable.");
                return await mcpToolRunner.RunAsync(request, tool, timeoutCts.Token);
            }

            if (tool.IsExternal())
            {
                return await externalToolRunner.RunAsync(request, tool, timeoutCts.Token);
            }

            var context = new ToolContext(
                request.AgentId,
                request.UserId,
                request.Channel,
                request.RunId,
                request.ToolCallId,
                agentConfig,
                tool,
                request.ArgumentsJson,
                serviceEndpoints.SessionBaseUrl,
                serviceEndpoints.ConnectBaseUrl,
                request.WorkflowPlanId,
                request.WorkflowNodeId,
                request.CorrelationId,
                request.JobId,
                request.DelegationOwnerAgentId,
                request.RequestMessage,
                request.SuppressUserVisibleOutput,
                request.LoadConversationHistory,
                request.WorkflowArtifactPlanId,
                request.WorkflowArtifactNodeId, ChatSessionId: request.ChatSessionId);

            var result = await builtinToolDispatcher.DispatchAsync(context, timeoutCts.Token);
            if (projectRun is not null && tool.Name.StartsWith("vault_", StringComparison.Ordinal))
                result = await projectRuntime!.BudgetVaultAsync(request.RunId, tool.Name, result, timeoutCts.Token);
            return new ToolExecutionResult(tool.Name, result, true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TerminalFailure(
                tool.Name,
                "Tool execution timed out.",
                "tool_timeout",
                ToolExecutionFailureKind.Timeout,
                "The tool execution timed out.");
        }
        catch (ToolUsageException ex)
        {
            return new ToolExecutionResult(
                tool.Name,
                "{}",
                false,
                ex.Message,
                ex.Kind,
                ex.ToFailure());
        }
        catch (ToolTerminalException ex)
        {
            return new ToolExecutionResult(
                tool.Name,
                "{}",
                false,
                ex.Message,
                ex.Kind,
                ex.ToFailure());
        }
        catch (RootedFileSystemException ex)
        {
            var (code, kind, message, correctable) = ex.Failure switch
            {
                RootedFileSystemFailure.InvalidPath => ("filesystem_path_invalid", ToolExecutionFailureKind.InvalidArguments, "The requested path is not a normalized relative path.", true),
                RootedFileSystemFailure.PolicyDenied => ("filesystem_policy_denied", ToolExecutionFailureKind.PolicyDenied, "The requested filesystem operation was denied by security policy.", false),
                RootedFileSystemFailure.NotFound => ("filesystem_entry_unavailable", ToolExecutionFailureKind.InvalidResource, "The requested filesystem entry is unavailable.", true),
                RootedFileSystemFailure.Conflict => ("filesystem_entry_conflict", ToolExecutionFailureKind.Conflict, "The filesystem destination conflicts with an existing entry.", true),
                RootedFileSystemFailure.UnsupportedPlatform => ("secure_filesystem_unavailable", ToolExecutionFailureKind.Configuration, "Secure workspace filesystem access is unavailable on this platform.", false),
                _ => ("secure_filesystem_failed", ToolExecutionFailureKind.Internal, "The secure filesystem operation failed.", false)
            };
            logger.LogWarning("Rooted filesystem rejected tool {ToolName} with failure {Failure}.", tool.Name, ex.Failure);
            return new ToolExecutionResult(
                tool.Name,
                "{}",
                false,
                message,
                kind,
                new ToolFailureInfo(code, kind, message, IsModelCorrectable: correctable));
        }
        // Run-control signals from user_question must reach the orchestrator;
        // every other tool failure stays a failed tool result.
        catch (Exception ex) when (ex is not Tools.Question.RunSuspendedForUserInputException
            and not Tools.Question.RunCancelledByUserException
            and not Tools.Delegation.RunSuspendedForDelegationException)
        {
            logger.LogError(
                ex,
                "Tool {ToolName} failed unexpectedly in run {RunId} for agent {AgentId}.",
                tool.Name,
                request.RunId,
                request.AgentId);
            return new ToolExecutionResult(
                tool.Name,
                "{}",
                false,
                ex.Message,
                ToolExecutionFailureKind.Internal,
                new ToolFailureInfo(
                    "tool_internal_error",
                    ToolExecutionFailureKind.Internal,
                    "The tool failed unexpectedly.",
                    IsModelCorrectable: false));
        }
        finally
        {
            concurrencyLease.Lease?.Dispose();
        }
    }

    // Convenience factory for the legacy 7-arg test shape: keeps the older
    // tests' call sites readable while routing through the new constructor.
    // Accepts an optional list of tools to register with the dispatcher; pass
    // an empty list (the default) to use an empty registry.
    public static ToolExecutor CreateForTesting(
        IToolRegistry toolRegistry,
        IToolArgumentValidator toolArgumentValidator,
        AgentRuntimeConfigResolver agentRuntimeConfigResolver,
        IToolPolicyService toolPolicyService,
        IDelegationStatusResolver delegationStatusResolver,
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        IEnumerable<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>? builtinTools = null,
        IMcpToolRunner? mcpToolRunner = null, ProjectRuntime? projectRuntime = null)
    {
        _ = delegationStatusResolver;
        var registry = new OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolRegistry();
        if (builtinTools is not null)
        {
            foreach (var tool in builtinTools)
            {
                registry.Register(tool);
            }
        }
        return new ToolExecutor(
            toolRegistry,
            toolArgumentValidator,
            agentRuntimeConfigResolver,
            toolPolicyService,
            new OpenParrot.Route.Services.Tools.External.ExternalToolRunner(
                config,
                httpClientFactory,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenParrot.Route.Services.Tools.External.ExternalToolRunner>.Instance),
            new OpenParrot.Route.Services.Tools.Execution.ToolConcurrencyLimiter(config),
            new OpenParrot.Route.Services.Tools.Execution.ToolRateLimiter(config),
            new OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolDispatcher(
                registry,
                toolRegistry,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolDispatcher>.Instance),
            new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolExecutor>.Instance,
            mcpToolRunner, projectRuntime);
    }

    private static ToolExecutionResult TerminalFailure(
        string toolName,
        string? diagnosticError,
        string code,
        ToolExecutionFailureKind kind,
        string safeMessage) => new(
            toolName,
            "{}",
            false,
            diagnosticError,
            kind,
            new ToolFailureInfo(code, kind, safeMessage, IsModelCorrectable: false));

}
