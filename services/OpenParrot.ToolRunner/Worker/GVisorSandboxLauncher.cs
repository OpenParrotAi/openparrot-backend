using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.ToolRunner;

internal sealed record SandboxLaunchRequest(
    string ExecutionId,
    string ToolName,
    string DefinitionDigest,
    string Entrypoint,
    string EntrypointSha256,
    string SandboxImageSha256,
    string Runner,
    IReadOnlyList<string> Arguments,
    ExternalToolNetworkAccess NetworkAccess,
    DateTimeOffset Deadline,
    int MaxRetainedOutputBytes,
    string? StandardInput,
    bool HasInput,
    string? PackageRevision = null);

internal sealed record SandboxLaunchResponse(
    bool Success,
    int? ExitCode,
    string StandardOutput,
    bool StandardOutputTruncated,
    bool StandardErrorTruncated,
    string? FailureCode = null,
    string? SafeMessage = null);

internal interface ISandboxLauncherClient
{
    Task<SandboxLaunchResponse> ExecuteAsync(SandboxLaunchRequest request, CancellationToken cancellationToken);
}

internal sealed class GVisorSandboxOptions
{
    private static readonly Regex DigestImage = new(
        "^[a-zA-Z0-9./:_-]+@sha256:[a-f0-9]{64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public GVisorSandboxOptions(IConfiguration configuration)
    {
        DockerExecutable = Path.GetFullPath(
            configuration["OpenParrot:ToolRunner:Sandbox:DockerExecutablePath"] ?? "/usr/bin/docker");
        DockerHost = configuration["OpenParrot:ToolRunner:Sandbox:DockerHost"]
            ?? "unix:///run/openparrot-sandbox/docker.sock";
        Image = configuration["OpenParrot:ToolRunner:Sandbox:Image"]
            ?? throw new InvalidOperationException("OpenParrot:ToolRunner:Sandbox:Image is required.");
        SharedRoot = Path.GetFullPath(
            configuration["OpenParrot:ToolRunner:WorkspaceRoot"] ?? "/var/lib/openparrot-tool-stage");
        AllowNetwork = configuration["OpenParrot:ToolRunner:Sandbox:AllowNetwork"]
            ?? "openparrot-tool-sandbox-egress";
        PidsLimit = Math.Clamp(configuration.GetValue("OpenParrot:ToolRunner:Sandbox:PidsLimit", 64), 8, 512);
        MemoryBytes = Math.Clamp(configuration.GetValue<long>("OpenParrot:ToolRunner:Sandbox:MemoryBytes", 268_435_456), 33_554_432, 2_147_483_648);
        NanoCpus = Math.Clamp(configuration.GetValue<long>("OpenParrot:ToolRunner:Sandbox:NanoCpus", 1_000_000_000), 100_000_000, 4_000_000_000);

        if (!DockerHost.StartsWith("unix://", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(DockerHost[7..])
            || DockerHost[7..] != Path.GetFullPath(DockerHost[7..])
            || Path.GetFullPath(DockerHost[7..]) is "/var/run/docker.sock" or "/run/docker.sock")
            throw new InvalidOperationException("The sandbox launcher requires a dedicated rootless Docker Unix socket.");
        var hostDirectory = configuration["OpenParrot:ToolRunner:Sandbox:HostSocketDirectory"];
        var hostSocket = configuration["OpenParrot:ToolRunner:Sandbox:HostSocketPath"];
        if (hostDirectory is not null || hostSocket is not null)
        {
            if (hostDirectory is null || hostSocket is null || !Path.IsPathFullyQualified(hostDirectory)
                || hostDirectory != Path.GetFullPath(hostDirectory) || hostDirectory.EndsWith('/')
                || !Regex.IsMatch(hostDirectory, "^/run/user/10002/[A-Za-z0-9_-]+$")
                || hostSocket != hostDirectory + "/docker.sock")
                throw new InvalidOperationException("The dedicated host socket directory and path must agree beneath /run/user/10002.");
        }
        ResolverConfigPath = configuration["OpenParrot:ToolRunner:Sandbox:ResolverConfigPath"];
        if (string.IsNullOrWhiteSpace(ResolverConfigPath)) ResolverConfigPath = null;
        if (ResolverConfigPath is not null && (hostDirectory is null
            || ResolverConfigPath != hostDirectory + "/resolv.conf"))
            throw new InvalidOperationException("The sandbox resolver must be the administrator-provisioned resolv.conf in the dedicated socket directory.");
        if (!DigestImage.IsMatch(Image))
            throw new InvalidOperationException("The sandbox image must be pinned by sha256 digest.");
        ImageSha256 = Image[(Image.LastIndexOf("@sha256:", StringComparison.Ordinal) + 8)..];
        if (AllowNetwork is "host" or "default" or "bridge" or "none"
            || AllowNetwork.Contains("openparrotai-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The sandbox allow network must be a dedicated non-service network.");
    }

    public string DockerExecutable { get; }
    public string DockerHost { get; }
    public string Image { get; }
    public string ImageSha256 { get; }
    public string SharedRoot { get; }
    public string AllowNetwork { get; }
    public string? ResolverConfigPath { get; }
    public int PidsLimit { get; }
    public long MemoryBytes { get; }
    public long NanoCpus { get; }
}

internal sealed record WorkerLaunchPlan(
    string ContainerName,
    string ProcessFileName,
    IReadOnlyList<string> ProcessArguments,
    IReadOnlyDictionary<string, string> ProcessEnvironment,
    string WorkingDirectory,
    string Runner,
    IReadOnlyList<string> ExpandedArguments,
    ExternalToolNetworkAccess NetworkAccess,
    int MaxRetainedOutputBytes);

internal sealed record SandboxExecutionLayout(
    string CommandPath,
    string WorkingDirectory,
    string WritableDirectory,
    IReadOnlyList<string> ReadOnlyDirectories,
    IReadOnlyDictionary<string, string> Environment);

internal static partial class WorkerSandboxPlanner
{
    private static readonly Regex SafeIdentifier = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex EnvironmentName = new("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex Sha256 = new("^[a-f0-9]{64}$", RegexOptions.Compiled);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public static WorkerLaunchPlan Create(
        GVisorSandboxOptions options,
        SandboxLaunchRequest request,
        SandboxExecutionLayout layout)
    {
        Validate(options, request, layout);
        var containerName = $"openparrot-{request.ExecutionId.ToLowerInvariant()}";
        var arguments = new List<string>
        {
            "run", "--rm", "--pull", "never", "--runtime", "runsc",
            "--name", containerName,
            "--read-only",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges:true",
            "--pids-limit", options.PidsLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--memory", options.MemoryBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--cpus", (options.NanoCpus / 1_000_000_000d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "--network", request.NetworkAccess == ExternalToolNetworkAccess.Allow ? options.AllowNetwork : "none",
            "--tmpfs", "/tmp:rw,noexec,nosuid,nodev,size=32m,mode=0700",
            // Rootless Docker maps the launcher's host group 10001 to guest group 0.
            // The sandbox UID remains non-root; only derived execution mounts are exposed.
            "--user", "10001:0",
            "--workdir", layout.WorkingDirectory,
            "--interactive"
        };

        var readOnlyMounts = layout.ReadOnlyDirectories
            .Append(layout.CommandPath)
            .Distinct(StringComparer.Ordinal)
            .Where(path => !layout.ReadOnlyDirectories.Any(directory =>
                !string.Equals(directory, path, PathComparison) && IsSameOrInside(path, directory)))
            .ToArray();
        EnsureReadOnlyMountsDoNotOverlapWritableDirectory(readOnlyMounts, layout.WritableDirectory);
        foreach (var path in readOnlyMounts)
            arguments.AddRange(["--mount", $"type=bind,src={path},dst={path},readonly"]);
        arguments.AddRange(["--mount", $"type=bind,src={layout.WritableDirectory},dst={layout.WritableDirectory}"]);
        if (request.NetworkAccess == ExternalToolNetworkAccess.Allow && options.ResolverConfigPath is not null)
            arguments.AddRange(["--mount", $"type=bind,src={options.ResolverConfigPath},dst=/etc/resolv.conf,readonly"]);
        foreach (var variable in layout.Environment.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            arguments.AddRange(["--env", $"{variable.Key}={variable.Value}"]);

        arguments.Add(options.Image);
        arguments.Add(request.Runner == "sh" ? "/bin/sh" : layout.CommandPath);
        if (request.Runner == "sh") arguments.Add(layout.CommandPath);
        arguments.AddRange(request.Arguments);
        return new WorkerLaunchPlan(
            containerName,
            options.DockerExecutable,
            arguments,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["DOCKER_HOST"] = options.DockerHost },
            layout.WritableDirectory,
            request.Runner,
            request.Arguments,
            request.NetworkAccess,
            request.MaxRetainedOutputBytes);
    }

    internal static void Validate(
        GVisorSandboxOptions options,
        SandboxLaunchRequest request,
        SandboxExecutionLayout layout)
    {
        if (!SafeIdentifier.IsMatch(request.ExecutionId))
            throw new WorkerPolicyException("sandbox_request_invalid", "The sandbox execution id is invalid.");
        if (string.IsNullOrWhiteSpace(request.ToolName)
            || !Sha256.IsMatch(request.DefinitionDigest)
            || !Sha256.IsMatch(request.EntrypointSha256)
            || !Sha256.IsMatch(request.SandboxImageSha256)
            || !string.Equals(request.SandboxImageSha256, options.ImageSha256, StringComparison.Ordinal)
            || Path.IsPathRooted(request.Entrypoint)
            || request.Entrypoint.Replace('\\', '/').Split('/').Any(static segment => segment is "" or "." or ".."))
            throw new WorkerPolicyException("sandbox_request_invalid", "The sandbox provenance contract is invalid.");
        if (request.Runner is not ("exec" or "sh") || !Enum.IsDefined(request.NetworkAccess))
            throw new WorkerPolicyException("sandbox_request_invalid", "The sandbox command policy is invalid.");
        var paths = layout.ReadOnlyDirectories
            .Append(layout.CommandPath)
            .Append(layout.WorkingDirectory)
            .Append(layout.WritableDirectory)
            .ToArray();
        if (paths.Any(path => !Path.IsPathRooted(path) || !IsSameOrInside(Path.GetFullPath(path), options.SharedRoot)))
            throw new WorkerPolicyException("sandbox_path_invalid", "The sandbox request contains a path outside its shared root.");
        if (!File.Exists(layout.CommandPath)
            || !Directory.Exists(layout.WorkingDirectory)
            || !Directory.Exists(layout.WritableDirectory)
            || layout.ReadOnlyDirectories.Any(path => !Directory.Exists(path) && !File.Exists(path)))
            throw new WorkerPolicyException("sandbox_path_invalid", "The sandbox request contains an unavailable path.");
        if (layout.Environment.Any(pair => !EnvironmentName.IsMatch(pair.Key) || pair.Value.Contains('\0')))
            throw new WorkerPolicyException("sandbox_environment_invalid", "The sandbox environment is invalid.");
        if (request.StandardInput?.Contains('\0') == true)
            throw new WorkerPolicyException("sandbox_request_invalid", "The sandbox standard input is invalid.");
    }

    private static void EnsureReadOnlyMountsDoNotOverlapWritableDirectory(
        IEnumerable<string> readOnlyPaths,
        string writableDirectory)
    {
        foreach (var path in readOnlyPaths)
        {
            if (IsSameOrInside(path, writableDirectory) || IsSameOrInside(writableDirectory, path))
                throw new WorkerPolicyException("mount_path_overlap", "The external tool writable directory must not overlap a read-only mount.");
        }
    }

    private static bool IsSameOrInside(string candidate, string root)
    {
        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return string.Equals(normalizedCandidate, normalizedRoot, PathComparison)
            || normalizedCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, PathComparison);
    }
}

internal static class SandboxLaunchEnvironment
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Write(string sharedRoot, string executionId, IReadOnlyDictionary<string, string> environment)
    {
        var directory = Path.Combine(Path.GetFullPath(sharedRoot), ".tool-launch-requests");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var path = Resolve(sharedRoot, executionId);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, environment, JsonOptions);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        return path;
    }

    public static string Resolve(string sharedRoot, string executionId)
        => Path.Combine(Path.GetFullPath(sharedRoot), ".tool-launch-requests", WorkerPathPolicy.ScratchSegment(executionId) + ".json");

    public static void Cleanup(string? path)
    {
        try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); }
        catch { }
    }
}

internal sealed class GVisorSandboxLauncher(
    IConfiguration configuration,
    OpenParrotToolRunnerPolicyOptions policy,
    SignedToolBundle signedTools,
    ILogger<GVisorSandboxLauncher> logger) : ISandboxLauncherClient
{
    private readonly GVisorSandboxOptions options = new(configuration);
    private int lastReadiness = -1;

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        var ready = await new SandboxRuntimeProbe(options).IsReadyAsync(cancellationToken);
        if (Interlocked.Exchange(ref lastReadiness, ready ? 1 : 0) != (ready ? 1 : 0))
            logger.LogInformation("Dedicated gVisor sandbox readiness changed to {Ready}.", ready);
        return ready;
    }

    public async Task<SandboxLaunchResponse> ExecuteAsync(SandboxLaunchRequest request, CancellationToken cancellationToken)
    {
        var requestFailure = ValidateRequestBounds(request);
        if (requestFailure is not null) return requestFailure;
        if (!await IsReadyAsync(cancellationToken))
            return Failure("sandbox_unavailable", "The gVisor sandbox is not ready.");
        string? stagedToolRoot = null;
        string? environmentPath = null;
        WorkerLaunchPlan plan;
        try
        {
            if (request.NetworkAccess == ExternalToolNetworkAccess.Allow && options.ResolverConfigPath is not null)
                ValidateResolverConfiguration("/run/openparrot-sandbox-daemon/resolv.conf");
            var definition = signedTools.Find(request.ToolName)
                ?? throw new WorkerPolicyException("tool_signature_invalid", "The signed tool definition is unavailable.");
            signedTools.VerifyDefinition(definition, request.DefinitionDigest);
            if (!string.Equals(signedTools.GetManagedRevision(request.ToolName), request.PackageRevision,
                    StringComparison.OrdinalIgnoreCase))
                throw new WorkerPolicyException("tool_definition_changed", "The signed package revision changed.");
            var command = definition.Command
                ?? throw new WorkerPolicyException("tool_signature_invalid", "The signed tool command is unavailable.");
            var constraints = signedTools.GetConstraints(request.ToolName);
            SignedToolBundle.ValidateConstraints(definition, constraints);
            var normalizedRunner = string.IsNullOrWhiteSpace(command.Runner) ? "exec" : command.Runner.ToLowerInvariant();
            if (!string.Equals(command.Path.Replace('\\', '/'), request.Entrypoint.Replace('\\', '/'), StringComparison.Ordinal)
                || !string.Equals(signedTools.GetFileDigest(request.ToolName, command.Path), request.EntrypointSha256, StringComparison.Ordinal)
                || normalizedRunner != request.Runner
                || (constraints?.NetworkAccess ?? command.NetworkAccess) != request.NetworkAccess
                || constraints?.MaxOutputBytes is { } outputLimit && request.MaxRetainedOutputBytes > outputLimit
                || command.ReadOnlyDirectories is { Count: > 0 }
                || !string.IsNullOrWhiteSpace(command.WorkingDirectory))
                throw new WorkerPolicyException("sandbox_provenance_invalid", "The sandbox request does not match the signed tool policy.");
            stagedToolRoot = signedTools.StageVerifiedFiles(options.SharedRoot, request.ToolName)
                ?? throw new WorkerPolicyException("tool_signature_invalid", "The signed tool bundle is unavailable.");
            EnsureLinkFreePath(options.SharedRoot, stagedToolRoot);
            var commandPath = ResolveRelative(stagedToolRoot, request.Entrypoint);
            EnsureLinkFreePath(options.SharedRoot, commandPath);
            var writableDirectory = Path.Combine(options.SharedRoot, ".tool-outputs", WorkerPathPolicy.ScratchSegment(request.ExecutionId));
            if (!Directory.Exists(writableDirectory))
                throw new WorkerPolicyException("sandbox_path_invalid", "The execution output directory is unavailable.");
            EnsureLinkFreePath(options.SharedRoot, writableDirectory);
            var readOnly = new List<string> { stagedToolRoot };
            if (request.HasInput)
            {
                var input = Path.Combine(options.SharedRoot, "inputs", request.ExecutionId);
                if (!Directory.Exists(input))
                    throw new WorkerPolicyException("sandbox_path_invalid", "The execution input directory is unavailable.");
                EnsureLinkFreePath(options.SharedRoot, input);
                readOnly.Add(input);
            }
            environmentPath = SandboxLaunchEnvironment.Resolve(options.SharedRoot, request.ExecutionId);
            EnsureLinkFreePath(options.SharedRoot, environmentPath);
            var environment = ReadAndValidateEnvironment(environmentPath, definition);
            SandboxLaunchEnvironment.Cleanup(environmentPath);
            environmentPath = null;
            plan = WorkerSandboxPlanner.Create(options, request, new(
                commandPath, writableDirectory, writableDirectory, readOnly, environment));
        }
        catch (WorkerPolicyException ex)
        {
            SandboxLaunchEnvironment.Cleanup(environmentPath);
            SignedToolBundle.CleanupStage(stagedToolRoot);
            return new(false, null, "", false, false, ex.Code, ex.SafeMessage);
        }
        catch (InvalidOperationException)
        {
            SandboxLaunchEnvironment.Cleanup(environmentPath);
            SignedToolBundle.CleanupStage(stagedToolRoot);
            return Failure("sandbox_provenance_invalid", "The sandbox provenance check failed.");
        }

        using var process = CreateProcess(plan);
        try
        {
            if (!process.Start())
            {
                SignedToolBundle.CleanupStage(stagedToolRoot);
                return Failure("sandbox_start_failed", "The gVisor sandbox could not be started.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            SignedToolBundle.CleanupStage(stagedToolRoot);
            return Failure("sandbox_unavailable", "The gVisor sandbox is unavailable.");
        }

        var total = 0;
        var exceeded = 0;
        void Account(int count)
        {
            if (Interlocked.Add(ref total, count) <= policy.MaximumEmittedOutputBytes || Interlocked.Exchange(ref exceeded, 1) != 0) return;
            TryKill(process);
        }
        var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, plan.MaxRetainedOutputBytes, Account, cancellationToken);
        var stderr = ReadBoundedAsync(process.StandardError.BaseStream, plan.MaxRetainedOutputBytes, Account, cancellationToken);
        try
        {
            if (request.StandardInput is not null)
                await process.StandardInput.WriteAsync(request.StandardInput.AsMemory(), cancellationToken);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);
            var streams = await Task.WhenAll(stdout, stderr);
            if (Volatile.Read(ref exceeded) != 0)
            {
                await ForceRemoveAsync(plan.ContainerName);
                return Failure("tool_output_limit_exceeded", "The external tool exceeded its output limit.");
            }
            return new(
                process.ExitCode == 0,
                process.ExitCode,
                streams[0].Text,
                streams[0].Truncated,
                streams[1].Truncated,
                process.ExitCode == 0 ? null : "external_tool_failed",
                process.ExitCode == 0 ? null : "The external tool exited unsuccessfully.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await ForceRemoveAsync(plan.ContainerName);
            throw;
        }
        finally
        {
            if (process.HasExited && process.ExitCode != 0)
                logger.LogWarning("gVisor execution {ExecutionId} exited with code {ExitCode}.", request.ExecutionId, process.ExitCode);
            SandboxLaunchEnvironment.Cleanup(environmentPath);
            SignedToolBundle.CleanupStage(stagedToolRoot);
        }
    }

    internal static void ValidateResolverConfiguration(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException();
            if (new FileInfo(path).Length is <= 0 or > 1024) throw new IOException();
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path)
                & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new IOException();
            using var stream = File.OpenRead(path);
            var buffer = new byte[1025];
            var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (count > 1024) throw new IOException();
            var text = new UTF8Encoding(false, true).GetString(buffer, 0, count);
            var servers = 0;
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2 || parts[0] != "nameserver" || ++servers > 3
                    || !IPAddress.TryParse(parts[1], out var address)) throw new IOException();
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                var bytes = address.GetAddressBytes();
                if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any)
                    || address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast || address.IsIPv6LinkLocal
                    || (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
                    || (address.AddressFamily == AddressFamily.InterNetwork
                        && (bytes[0] == 0 || bytes[0] >= 224 || (bytes[0] == 169 && bytes[1] == 254))))
                    throw new IOException();
            }
            if (servers == 0) throw new IOException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new WorkerPolicyException("sandbox_dns_invalid", "The administrator-provisioned sandbox resolver configuration is unavailable or invalid.");
        }
    }

    private IReadOnlyDictionary<string, string> ReadAndValidateEnvironment(string path, ToolDefinition definition)
    {
        var info = new FileInfo(path);
        if (!info.Exists
            || info.LinkTarget is not null
            || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || info.Length <= 0
            || info.Length > policy.MaximumEnvironmentBytes + 64 * 1024)
            throw new WorkerPolicyException("sandbox_environment_invalid", "The sandbox environment stage is unavailable.");
        var environment = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new WorkerPolicyException("sandbox_environment_invalid", "The sandbox environment stage is invalid.");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "PATH", "HOME", "TMPDIR", "OPENPARROT_AGENT_ID", "OPENPARROT_TOOL_NAME", "OPENPARROT_RUN_ID",
            "OPENPARROT_TOOL_CALL_ID", "OPENPARROT_CHANNEL", "OPENPARROT_TOOL_NETWORK", "OPENPARROT_TOOL_WORKSPACE_ROOT",
            "OPENPARROT_TOOL_WORKING_DIR", "OPENPARROT_TOOL_WRITABLE_DIR", "OPENPARROT_USER_ID", "OPENPARROT_WORKFLOW_PLAN_ID",
            "OPENPARROT_WORKFLOW_NODE_ID", "OPENPARROT_WORKFLOW_ARTIFACT_PLAN_ID", "OPENPARROT_WORKFLOW_ARTIFACT_NODE_ID",
            "OPENPARROT_TOOL_INPUT_DIR", "OPENPARROT_WORKFLOW_OUTPUT_DIR", "OPENPARROT_WORKFLOW_OUTPUT_RESULT_FILE",
            "OPENPARROT_WORKFLOW_INPUT_MANIFEST"
        };
        foreach (var name in definition.Command?.EnvironmentVariables?.Keys ?? []) allowed.Add(name);
        foreach (var name in definition.Command?.ArgumentEnvironmentVariables?.Keys ?? []) allowed.Add(name);
        foreach (var field in definition.RuntimeConfigSchema ?? []) allowed.Add(field.TargetEnvironmentVariable);
        if (environment.Count > policy.MaximumArgumentCount
            || environment.Any(pair => pair.Value is null || !allowed.Contains(pair.Key) || pair.Value.Contains('\0'))
            || environment.Sum(pair => Encoding.UTF8.GetByteCount(pair.Key) + Encoding.UTF8.GetByteCount(pair.Value))
                > policy.MaximumEnvironmentBytes)
            throw new WorkerPolicyException("sandbox_environment_invalid", "The sandbox environment is not allowed by the signed tool policy.");
        return environment;
    }

    private static string ResolveRelative(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || !File.Exists(path))
            throw new WorkerPolicyException("sandbox_path_invalid", "The sandbox entrypoint is unavailable.");
        return path;
    }

    internal static void EnsureLinkFreePath(string root, string candidate)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var normalizedCandidate = Path.GetFullPath(candidate);
        if (!normalizedCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new WorkerPolicyException("sandbox_path_invalid", "The sandbox path escaped its shared root.");
        var relative = Path.GetRelativePath(normalizedRoot, normalizedCandidate);
        var current = normalizedRoot;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new WorkerPolicyException("sandbox_path_invalid", "The sandbox path contains an unavailable or linked component.");
        }
    }

    private SandboxLaunchResponse? ValidateRequestBounds(SandboxLaunchRequest request)
    {
        if (request.ExecutionId is null || request.ToolName is null || request.DefinitionDigest is null
            || request.Entrypoint is null || request.EntrypointSha256 is null || request.SandboxImageSha256 is null
            || request.Runner is null || request.Arguments is null)
            return Failure("sandbox_request_invalid", "The sandbox request is incomplete.");
        if (request.Arguments.Count > policy.MaximumArgumentCount
            || request.Arguments.Any(static value => value is null || value.Contains('\0'))
            || request.Arguments.Sum(Encoding.UTF8.GetByteCount) > policy.MaximumArgumentBytes)
            return Failure("sandbox_request_invalid", "The sandbox arguments exceed their policy limit.");
        var now = DateTimeOffset.UtcNow;
        if (request.Deadline <= now || request.Deadline > now.AddMinutes(10)
            || request.StandardInput is not null && Encoding.UTF8.GetByteCount(request.StandardInput) > policy.InputArchiveBytes
            || request.MaxRetainedOutputBytes is <= 0 || request.MaxRetainedOutputBytes > policy.MaximumRetainedOutputBytes)
            return Failure("sandbox_request_invalid", "The sandbox request exceeds its policy limit.");
        return null;
    }

    public async Task ValidateRuntimeAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
            throw new InvalidOperationException("The dedicated rootless gVisor runtime is not ready.");
    }

    private Process CreateProcess(WorkerLaunchPlan plan)
    {
        var process = new Process { StartInfo = new ProcessStartInfo
        {
            FileName = plan.ProcessFileName,
            WorkingDirectory = plan.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }};
        process.StartInfo.Environment.Clear();
        foreach (var pair in plan.ProcessEnvironment) process.StartInfo.Environment[pair.Key] = pair.Value;
        foreach (var argument in plan.ProcessArguments) process.StartInfo.ArgumentList.Add(argument);
        return process;
    }

    private Task<(int ExitCode, string Output)> RunDiagnosticAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        => DockerDiagnostic.RunAsync(options, arguments, cancellationToken);

    private async Task ForceRemoveAsync(string containerName)
    {
        try { _ = await RunDiagnosticAsync(["rm", "--force", containerName], CancellationToken.None); }
        catch { /* bounded best effort after cancellation */ }
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(
        Stream stream, int limit, Action<int> account, CancellationToken cancellationToken)
    {
        using var retained = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            account(read);
            var keep = Math.Min(read, Math.Max(0, limit - (int)retained.Length));
            if (keep > 0) await retained.WriteAsync(buffer.AsMemory(0, keep), cancellationToken);
            truncated |= keep != read;
        }
        return (Encoding.UTF8.GetString(retained.ToArray()), truncated);
    }

    private static SandboxLaunchResponse Failure(string code, string message)
        => new(false, null, "", false, false, code, message);

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}

internal sealed class GVisorSandboxLauncherClient : ISandboxLauncherClient, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient client;
    private readonly OpenParrotToolRunnerPolicyOptions policy;

    public GVisorSandboxLauncherClient(IConfiguration configuration, OpenParrotToolRunnerPolicyOptions policy)
    {
        this.policy = policy;
        var socketPath = ToolRunnerLauncherSocket.Resolve(configuration);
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
                catch { socket.Dispose(); throw; }
            }
        };
        client = new HttpClient(handler, true) { BaseAddress = new Uri("http://sandbox-launcher"), Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<SandboxLaunchResponse> ExecuteAsync(SandboxLaunchRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.PostAsJsonAsync("/api/launcher/executions", request, JsonOptions, cancellationToken);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > policy.ResponseEnvelopeBytes)
                return Unavailable();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var destination = new MemoryStream();
            var buffer = new byte[policy.ArchiveBufferBytes];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (destination.Length + read > policy.ResponseEnvelopeBytes) return Unavailable();
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            return JsonSerializer.Deserialize<SandboxLaunchResponse>(destination.ToArray(), JsonOptions) ?? Unavailable();
        }
        catch (HttpRequestException) { return Unavailable(); }
    }

    public void Dispose() => client.Dispose();
    private static SandboxLaunchResponse Unavailable()
        => new(false, null, "", false, false, "sandbox_unavailable", "The gVisor sandbox launcher is unavailable.");
}
