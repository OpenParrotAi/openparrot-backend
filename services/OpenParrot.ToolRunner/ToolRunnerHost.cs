using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.ToolRunner;

internal enum ToolRunnerProcessRole
{
    Controller,
    Worker,
    Launcher
}

internal static class ToolRunnerRole
{
    public static ToolRunnerProcessRole Resolve(IConfiguration configuration, IReadOnlyList<string> args)
    {
        var value = configuration["OpenParrot:ToolRunner:Role"];
        for (var index = 0; index < args.Count; index++)
        {
            if (args[index].StartsWith("--role=", StringComparison.OrdinalIgnoreCase))
            {
                value = args[index]["--role=".Length..];
            }
            else if (string.Equals(args[index], "--role", StringComparison.OrdinalIgnoreCase)
                     && index + 1 < args.Count)
            {
                value = args[++index];
            }
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return ToolRunnerProcessRole.Controller;
        }

        return Enum.TryParse<ToolRunnerProcessRole>(value, ignoreCase: true, out var role)
            ? role
            : throw new InvalidOperationException("OpenParrot:ToolRunner:Role must be 'controller', 'worker', or 'launcher'.");
    }
}

internal static class ToolRunnerLauncherSocket
{
    public const string DefaultPath = "/run/openparrot-tool-launcher/launcher.sock";

    public static string Resolve(IConfiguration configuration) => ResolveSocketPath(
        configuration["OpenParrot:ToolRunner:LauncherSocketPath"],
        DefaultPath,
        "launcher");

    public static string ResolveAndPrepare(IConfiguration configuration)
        => Prepare(Resolve(configuration));

    internal static string ResolveSocketPath(string? configured, string defaultPath, string label)
    {
        var requestedPath = string.IsNullOrWhiteSpace(configured) ? defaultPath : configured;
        if (!Path.IsPathRooted(requestedPath))
            throw new InvalidOperationException($"The ToolRunner {label} socket path must be absolute.");
        var socketPath = Path.GetFullPath(requestedPath);
        if (string.IsNullOrWhiteSpace(Path.GetFileName(socketPath))
            || !string.Equals(Path.GetExtension(socketPath), ".sock", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetDirectoryName(socketPath), Path.GetPathRoot(socketPath), StringComparison.Ordinal))
            throw new InvalidOperationException($"The ToolRunner {label} socket must be an absolute .sock path beneath a dedicated directory.");
        return socketPath;
    }

    internal static string Prepare(string socketPath)
    {
        var directory = Path.GetDirectoryName(socketPath)!;
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        if (File.Exists(socketPath)) File.Delete(socketPath);
        return socketPath;
    }
}

internal static class ToolRunnerSocket
{
    public const string DefaultPath = "/run/openparrot-tool-runner/worker.sock";

    public static string Resolve(IConfiguration configuration)
    {
        var configured = configuration["OpenParrot:ToolRunner:WorkerSocketPath"];
        var requestedPath = string.IsNullOrWhiteSpace(configured) ? DefaultPath : configured;
        if (!Path.IsPathRooted(requestedPath))
        {
            throw new InvalidOperationException("The ToolRunner worker socket path must be absolute.");
        }

        var socketPath = Path.GetFullPath(requestedPath);
        if (string.IsNullOrWhiteSpace(Path.GetFileName(socketPath))
            || !string.Equals(Path.GetExtension(socketPath), ".sock", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetDirectoryName(socketPath), Path.GetPathRoot(socketPath), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The ToolRunner worker socket must be an absolute .sock path beneath a dedicated directory.");
        }

        return socketPath;
    }

    public static string ResolveAndPrepare(IConfiguration configuration)
    {
        var socketPath = Resolve(configuration);
        var directory = Path.GetDirectoryName(socketPath)!;
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        }

        if (File.Exists(socketPath))
        {
            File.Delete(socketPath);
        }

        return socketPath;
    }
}

internal sealed class ToolRunnerSocketPermissionService(
    IConfiguration configuration,
    IHostApplicationLifetime lifetime,
    ILogger<ToolRunnerSocketPermissionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(stoppingToken);

        var role = ToolRunnerRole.Resolve(configuration, []);
        var socketPath = role == ToolRunnerProcessRole.Launcher
            ? ToolRunnerLauncherSocket.Resolve(configuration)
            : ToolRunnerSocket.Resolve(configuration);
        for (var attempt = 0; attempt < 50 && !stoppingToken.IsCancellationRequested; attempt++)
        {
            if (File.Exists(socketPath))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(
                        socketPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite
                        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
                }

                logger.LogInformation("ToolRunner {Role} is listening on its protected Unix socket.", role);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken);
        }

        throw new InvalidOperationException($"ToolRunner {role} socket was not created during startup.");
    }
}

internal static partial class ToolRunnerRequestValidator
{
    private const int MaxArgumentsBytes = 4 * 1024 * 1024;

    public static string? Validate(ToolRunnerExecutionRequest? request)
    {
        if (request is null)
        {
            return "The execution request is required.";
        }

        if (string.IsNullOrWhiteSpace(request.ExecutionId)
            || request.ExecutionId.Length > 128
            || !SafeIdentifierRegex().IsMatch(request.ExecutionId))
        {
            return "The execution id is invalid.";
        }

        if (string.IsNullOrWhiteSpace(request.ToolName)
            || request.ToolName.Length > 128
            || !SafeIdentifierRegex().IsMatch(request.ToolName))
        {
            return "The tool name is invalid.";
        }

        if (string.IsNullOrWhiteSpace(request.DefinitionDigest)
            || request.DefinitionDigest.Length != 64
            || !request.DefinitionDigest.All(Uri.IsHexDigit))
        {
            return "The tool definition digest is invalid.";
        }

        if (request.Context is null
            || !IsValidContextValue(request.Context.AgentId, required: true)
            || !IsValidContextValue(request.Context.RunId, required: true)
            || !IsValidContextValue(request.Context.ToolCallId, required: true)
            || !Enum.IsDefined(request.Context.Channel)
            || !IsValidContextValue(request.Context.UserId)
            || !IsValidContextValue(request.Context.WorkflowPlanId)
            || !IsValidContextValue(request.Context.WorkflowNodeId)
            || !IsValidContextValue(request.Context.CorrelationId)
            || !IsValidContextValue(request.Context.JobId)
            || !IsValidContextValue(request.Context.DelegationOwnerAgentId)
            || !IsValidContextValue(request.Context.WorkflowArtifactPlanId)
            || !IsValidContextValue(request.Context.WorkflowArtifactNodeId))
        {
            return "The execution context is invalid.";
        }

        if (string.IsNullOrWhiteSpace(request.ArgumentsJson)
            || Encoding.UTF8.GetByteCount(request.ArgumentsJson) > MaxArgumentsBytes)
        {
            return "The external tool arguments are invalid or exceed the maximum size.";
        }

        try
        {
            using var document = JsonDocument.Parse(request.ArgumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "The external tool arguments must be a JSON object.";
            }
        }
        catch (JsonException)
        {
            return "The external tool arguments are invalid JSON.";
        }

        var now = DateTimeOffset.UtcNow;
        if (request.Deadline <= now.AddSeconds(-5)
            || request.Deadline > now.AddSeconds(600))
        {
            return "The execution deadline is invalid.";
        }

        return null;
    }

    private static bool IsValidContextValue(string? value, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return !required;
        }

        return value.Length <= 256 && !value.Any(char.IsControl);
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierRegex();
}
