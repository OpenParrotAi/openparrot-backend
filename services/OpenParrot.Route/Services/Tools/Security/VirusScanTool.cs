using System.Text.Json;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Security.Clamd;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Security;

/// <summary>
/// Owns the <c>virus_scan</c> tool implementation: enumerates workspace files,
/// enforces the configured size cap and target cap, sends each file to the
/// ClamAV daemon via <see cref="IClamdClient"/>, and aggregates the result.
/// Replaces <c>ExecuteVirusScanAsync</c> previously embedded in <c>ToolExecutor</c>.
/// </summary>
public interface IVirusScanTool
{
    Task<string> ScanAsync(string argumentsJson, CancellationToken cancellationToken);
}

public sealed class VirusScanTool : IVirusScanTool
{
    private const long DefaultMaxFileBytes = 100L * 1024 * 1024;
    private const long HardCapMaxFileBytes = 500L * 1024 * 1024;
    private const int MaxInfectedReport = 100;
    private const int MaxTargets = 50_000;

    private readonly IConfiguration _config;
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IClamdClient _clamdClient;

    public VirusScanTool(IConfiguration config, IWorkspacePathGuard workspaceGuard, IClamdClient clamdClient)
    {
        _config = config;
        _workspaceGuard = workspaceGuard;
        _clamdClient = clamdClient;
    }

    public async Task<string> ScanAsync(string argumentsJson, CancellationToken cancellationToken)
    {
        using var document = JsonArgs.Parse(argumentsJson);
        var root = document.RootElement;

        if (!root.TryGetProperty("path", out var pathElement) || pathElement.ValueKind != JsonValueKind.String)
        {
            throw InvalidPath("The 'path' argument is required.");
        }

        var requestedPath = pathElement.GetString();
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            throw InvalidPath("The 'path' argument must not be empty.");
        }

        var recursive = !root.TryGetProperty("recursive", out var recursiveElement)
            || recursiveElement.ValueKind != JsonValueKind.False;

        var maxFileBytes = root.TryGetProperty("maxFileBytes", out var maxFileBytesElement)
            && maxFileBytesElement.ValueKind == JsonValueKind.Number
            && maxFileBytesElement.TryGetInt64(out var parsedMax)
            && parsedMax > 0
            ? Math.Min(parsedMax, HardCapMaxFileBytes)
            : DefaultMaxFileBytes;

        var resolvedPath = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath, allowRoot: true);

        if (!string.Equals(bool.TrueString, _config["OpenParrot:VirusScan:Enabled"] ?? "false", StringComparison.OrdinalIgnoreCase))
        {
            return JsonSerializer.Serialize(new
            {
                status = "unavailable",
                reason = "virus_scan is disabled by configuration (OpenParrot:VirusScan:Enabled=false).",
                path = resolvedPath
            });
        }

        var host = _config["OpenParrot:VirusScan:ClamdHost"] ?? "openparrot-clamd";
        var portString = _config["OpenParrot:VirusScan:ClamdPort"];
        if (!int.TryParse(portString, out var port) || port <= 0 || port > 65535)
        {
            port = 3310;
        }
        var timeoutSeconds = int.TryParse(_config["OpenParrot:VirusScan:TimeoutSeconds"], out var parsedTimeout) && parsedTimeout > 0
            ? parsedTimeout
            : 60;
        var perFileTimeout = TimeSpan.FromSeconds(timeoutSeconds);

        using var workspace = _workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry(relativePath, out var targetEntry, allowRoot: true))
        {
            throw new ToolUsageException("scan_target_unavailable", ToolExecutionFailureKind.InvalidResource, "The scan target is unavailable.", "path", "Use folder_view or file_glob to discover an available path.");
        }

        var pingOk = await _clamdClient.PingAsync(host, port, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        if (!pingOk)
        {
            return JsonSerializer.Serialize(new
            {
                status = "unavailable",
                reason = $"clamd unreachable at {host}:{port}.",
                path = resolvedPath
            });
        }

        var targets = new List<OpenParrot.Shared.Filesystem.RootedEntry>();
        long skippedTooLarge = 0;
        long skippedSymlinks = 0;
        var truncatedTargets = false;

        if (targetEntry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.File)
        {
            if (targetEntry.Length > maxFileBytes)
            {
                skippedTooLarge++;
            }
            else
            {
                targets.Add(targetEntry);
            }
        }
        else
        {
            foreach (var candidate in workspace.Enumerate(relativePath, recursive).Where(entry => entry.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.File))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate.Length > maxFileBytes)
                {
                    skippedTooLarge++;
                    continue;
                }

                if (targets.Count >= MaxTargets)
                {
                    truncatedTargets = true;
                    break;
                }

                targets.Add(candidate);
            }
        }

        var infected = new List<object>();
        var errors = new List<object>();
        long cleanCount = 0;
        long infectedCount = 0;
        long erroredCount = 0;
        var truncatedInfected = false;

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClamdScanOutcome outcome;
            try
            {
                await using var input = workspace.OpenRead(target.RelativePath);
                outcome = await _clamdClient.ScanStreamAsync(host, port, input, perFileTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                erroredCount++;
                if (errors.Count < MaxInfectedReport)
                {
                    errors.Add(new { path = target.RelativePath, error = ex.Message });
                }
                continue;
            }

            switch (outcome.Kind)
            {
                case ClamdResultKind.Clean:
                    cleanCount++;
                    break;
                case ClamdResultKind.Infected:
                    infectedCount++;
                    if (infected.Count < MaxInfectedReport)
                    {
                        infected.Add(new { path = target.RelativePath, signature = outcome.Signature ?? "UNKNOWN" });
                    }
                    else
                    {
                        truncatedInfected = true;
                    }
                    break;
                case ClamdResultKind.Error:
                default:
                    erroredCount++;
                    if (errors.Count < MaxInfectedReport)
                    {
                        errors.Add(new { path = target.RelativePath, error = outcome.Signature ?? "ERROR" });
                    }
                    break;
            }
        }

        return JsonSerializer.Serialize(new
        {
            status = infectedCount == 0 ? "clean" : "infected",
            path = resolvedPath,
            scanned = targets.Count,
            clean = cleanCount,
            infected = infectedCount,
            errored = erroredCount,
            skippedTooLarge,
            skippedSymlinks,
            truncatedTargets,
            truncatedInfected,
            maxFileBytes,
            infectedDetails = infected,
            errorDetails = errors,
            backend = new { engine = "clamav", protocol = "zINSTREAM", host, port }
        });
    }

    private static ToolUsageException InvalidPath(string message) => new(
        "scan_path_invalid",
        ToolExecutionFailureKind.InvalidArguments,
        message,
        "path");
}
