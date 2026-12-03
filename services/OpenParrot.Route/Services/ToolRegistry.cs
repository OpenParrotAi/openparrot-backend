using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Tools;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public interface IToolRegistry
{
    IReadOnlyList<ToolDefinition> ListToolsForAgent(string agentId);
    ToolDefinition? GetTool(string agentId, string toolName);
    ToolDefinition? GetRegisteredTool(string agentId, string toolName);
    IReadOnlyList<string> GetRegisteredToolNames();
    IReadOnlyList<string> GetUnknownAllowedTools(string agentId);
    ToolAllowlistDiagnostics GetAllowlistDiagnostics(string agentId);
}

public sealed record ToolAllowlistDiagnostics(
    IReadOnlyList<string> UnmatchedPatterns,
    IReadOnlyList<string> UnknownLiteralNames
);

public sealed class FileBasedToolRegistry(
    IConfiguration config,
    AgentRuntimeConfigResolver agentRuntimeConfigResolver,
    RouteSettingsClient settingsClient,
    ILogger<FileBasedToolRegistry> logger) : IToolRegistry
{
    /// <summary>Tool names auto-included for every agent regardless of the allowlist.</summary>
    public const string AlwaysOnToolName = "user_question";
    public const string AlwaysOnSkillReadToolName = "settings_skill_read";
    private static readonly string[] AlwaysOnToolNames = [AlwaysOnToolName, AlwaysOnSkillReadToolName];
    private static readonly IReadOnlyDictionary<string, string> PersonalVaultSuccessors =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["file_read"] = "vault_read_file",
            ["vault_search"] = "project_search",
            ["vault_create_note"] = "project_remember",
            ["vault_read_note"] = "project_read",
            ["vault_read_file"] = "project_read",
            ["file_write"] = "vault_write_file"
        };

    private readonly Lock _sync = new();
    private string? _loadedPath;
    private DateTimeOffset? _loadedAt;
    private Dictionary<string, ToolDefinition> _tools = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ToolDefinition> ListToolsForAgent(string agentId)
    {
        var agentConfig = agentRuntimeConfigResolver.Resolve(agentId);
        var tools = LoadTools();

        if (agentConfig.ToolAllowlist.Count == 0)
        {
            return EmitAlwaysOnTools(tools);
        }

        var effective = new HashSet<string>(
            agentRuntimeConfigResolver.ResolveEffectiveToolAllowlist(agentId, tools.Keys),
            StringComparer.OrdinalIgnoreCase);
        foreach (var toolName in AlwaysOnToolNames)
        {
            effective.Add(toolName);
        }
        foreach (var successor in PersonalVaultSuccessors)
        {
            if (effective.Contains(successor.Key) && tools.ContainsKey(successor.Value))
            {
                effective.Add(successor.Value);
            }
        }

        return effective
            .Select(name => tools.TryGetValue(name, out var tool) ? tool : null)
            .Where(tool => tool is not null)
            .Where(tool => tool!.AllowedAgents is null || tool.AllowedAgents.Count == 0 || tool.AllowedAgents.Contains(agentId, StringComparer.OrdinalIgnoreCase))
            .Cast<ToolDefinition>()
            .ToArray();
    }

    private IReadOnlyList<ToolDefinition> EmitAlwaysOnTools(IReadOnlyDictionary<string, ToolDefinition> tools)
    {
        return AlwaysOnToolNames
            .Select(name => tools.TryGetValue(name, out var tool) ? tool : null)
            .Where(tool => tool is not null)
            .Cast<ToolDefinition>()
            .ToArray();
    }

    public ToolDefinition? GetTool(string agentId, string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        return ListToolsForAgent(agentId)
            .FirstOrDefault(x => string.Equals(x.Name, toolName, StringComparison.OrdinalIgnoreCase));
    }

    public ToolDefinition? GetRegisteredTool(string agentId, string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        var tools = LoadTools();
        if (!tools.TryGetValue(toolName, out var tool))
        {
            return null;
        }

        if (tool.AllowedAgents is not null
            && tool.AllowedAgents.Count > 0
            && !tool.AllowedAgents.Contains(agentId, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        return tool;
    }

    public IReadOnlyList<string> GetRegisteredToolNames()
    {
        return LoadTools().Keys.ToArray();
    }

    public IReadOnlyList<string> GetUnknownAllowedTools(string agentId)
    {
        var agentConfig = agentRuntimeConfigResolver.Resolve(agentId);
        if (agentConfig.ToolAllowlist.Count == 0)
        {
            return [];
        }

        var tools = LoadTools();
        var effective = agentRuntimeConfigResolver.ResolveEffectiveToolAllowlist(agentId, tools.Keys);
        var known = new HashSet<string>(effective, StringComparer.OrdinalIgnoreCase);
        return agentConfig.ToolAllowlist
            .Where(entry => !ToolAllowlistPattern.IsPattern(entry))
            .Where(entry => !known.Contains(entry))
            .ToArray();
    }

    public ToolAllowlistDiagnostics GetAllowlistDiagnostics(string agentId)
    {
        var agentConfig = agentRuntimeConfigResolver.Resolve(agentId);
        if (agentConfig.ToolAllowlist.Count == 0)
        {
            return new ToolAllowlistDiagnostics([], []);
        }

        var tools = LoadTools();
        var effective = agentRuntimeConfigResolver.ResolveEffectiveToolAllowlist(agentId, tools.Keys);
        var known = new HashSet<string>(effective, StringComparer.OrdinalIgnoreCase);

        var unmatchedPatterns = agentConfig.ToolAllowlist
            .Where(ToolAllowlistPattern.IsPattern)
            .Where(pattern => !effective.Any(name => ToolAllowlistPattern.Matches(name, pattern)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var unknownLiteralNames = agentConfig.ToolAllowlist
            .Where(entry => !ToolAllowlistPattern.IsPattern(entry))
            .Where(entry => !known.Contains(entry))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ToolAllowlistDiagnostics(unmatchedPatterns, unknownLiteralNames);
    }

    private IReadOnlyDictionary<string, ToolDefinition> LoadTools()
    {
        if (settingsClient.IsEnabled)
        {
            return LoadToolsFromSettings();
        }

        lock (_sync)
        {
            if (string.Equals(_loadedPath, "builtins", StringComparison.Ordinal))
            {
                return _tools;
            }

            logger.LogWarning("Route tool registry is running without OpenParrot:SettingsBaseUrl; only built-in tools are available.");
            _tools = BuiltInToolCatalog.CreateDictionary();
            _loadedPath = "builtins";
            _loadedAt = null;
            return _tools;
        }
    }

    private IReadOnlyDictionary<string, ToolDefinition> LoadToolsFromSettings()
    {
        lock (_sync)
        {
            if (string.Equals(_loadedPath, "settings", StringComparison.Ordinal)
                && _loadedAt is not null
                && _loadedAt > DateTimeOffset.UtcNow.AddSeconds(-ParseCacheSeconds()))
            {
                return _tools;
            }

            _tools = ReadTools(settingsClient.ListTools());
            _loadedPath = "settings";
            _loadedAt = DateTimeOffset.UtcNow;
            return _tools;
        }
    }

    private Dictionary<string, ToolDefinition> ReadTools(IReadOnlyList<ToolRecord> toolRecords)
    {
        var result = BuiltInToolCatalog.CreateDictionary();
        var commandsRoot = ResolveCommandsRoot();
        var workspaceRoot = ResolveWorkspaceRoot();
        var allowedRunners = ResolveAllowedRunners(config);

        foreach (var record in toolRecords)
        {
            var tool = record.Definition;
            if (tool.IsExternal() && !AllowSettingsExternalTools())
            {
                logger.LogWarning(
                    "Ignoring external tool definition '{ToolName}' because Settings-backed external tools are disabled.",
                    tool.Name);
                continue;
            }

            if (!TryValidateToolDefinition(tool, commandsRoot, workspaceRoot, allowedRunners,
                    string.Equals(record.Source, "signed-bundle", StringComparison.OrdinalIgnoreCase), out var error))
            {
                logger.LogWarning("Ignoring invalid tool definition from settings service: {Error}", error);
                continue;
            }

            if (result.ContainsKey(tool.Name))
            {
                result[tool.Name] = tool;
                continue;
            }

            result.Add(tool.Name, tool);
        }

        return result;
    }

    private bool AllowSettingsExternalTools()
    {
        return NativeExternalTools.IsAvailable
            && bool.TryParse(config["OpenParrot:Tools:AllowSettingsExternalTools"], out var enabled)
            && enabled;
    }

    private int ParseCacheSeconds()
    {
        return int.TryParse(config["OpenParrot:SettingsCacheSeconds"], out var parsed) && parsed > 0
            ? parsed
            : 2;
    }

    private bool TryValidateToolDefinition(ToolDefinition? tool, string commandsRoot, string workspaceRoot, ISet<string> allowedRunners, bool fromSignedBundle, out string error)
    {
        error = "The tool definition is empty.";
        if (tool is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(tool.Name))
        {
            error = "The tool definition is missing a name.";
            return false;
        }

        if (tool.IsExternal())
        {
            return TryValidateExternalTool(tool, commandsRoot, workspaceRoot, allowedRunners, fromSignedBundle, out error);
        }

        if (string.Equals(tool.ExecutionKind, "mcp", StringComparison.OrdinalIgnoreCase)
            && (tool.Mcp is null || string.IsNullOrWhiteSpace(tool.Mcp.ServerId)
                || string.IsNullOrWhiteSpace(tool.Mcp.ToolName) || string.IsNullOrWhiteSpace(tool.Mcp.Revision)
                || OpenParrot.Shared.Tools.ToolRiskLevel.Normalize(tool.RiskLevel) is null))
        {
            error = "MCP tools require an approved binding and risk level.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(tool.JsonSchema))
        {
            error = $"Builtin tool '{tool.Name}' must define jsonSchema.";
            return false;
        }

        return true;
    }

    private static bool TryValidateExternalTool(ToolDefinition tool, string commandsRoot, string workspaceRoot, ISet<string> allowedRunners, bool fromSignedBundle, out string error)
    {
        error = string.Empty;
        if (tool.Command is null)
        {
            error = $"External tool '{tool.Name}' must define command settings.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(tool.Command.ParametersSchema))
        {
            error = $"External tool '{tool.Name}' must define command.parametersSchema.";
            return false;
        }

        if (!TryResolveCommandPath(commandsRoot, tool.Command.Path, out _, out error))
        {
            error = $"External tool '{tool.Name}' has an invalid command path: {error}";
            return false;
        }

        // Signed bundle files are deliberately unavailable to Route. Settings,
        // the worker, and the launcher verify the file and its digest instead.
        if (!fromSignedBundle && !File.Exists(Path.Combine(commandsRoot, tool.Command.Path.Replace('/', Path.DirectorySeparatorChar))))
        {
            error = $"External tool '{tool.Name}' references missing command '{tool.Command.Path}'.";
            return false;
        }

        if (!IsSupportedRunner(tool.Command.Runner, allowedRunners))
        {
            error = $"External tool '{tool.Name}' uses unsupported runner '{tool.Command.Runner}'.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(tool.Command.WorkingDirectory)
            && !TryResolveWorkspaceRelativePath(workspaceRoot, tool.Command.WorkingDirectory, out _, out error))
        {
            error = $"External tool '{tool.Name}' has an invalid workingDirectory: {error}";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(tool.Command.WritableDirectory)
            && !TryResolveWorkspaceRelativePath(workspaceRoot, tool.Command.WritableDirectory, out _, out error))
        {
            error = $"External tool '{tool.Name}' has an invalid writableDirectory: {error}";
            return false;
        }

        if (tool.Command.ReadOnlyDirectories is not null)
        {
            foreach (var readOnlyDirectory in tool.Command.ReadOnlyDirectories)
            {
                if (!TryResolveWorkspaceRelativePath(workspaceRoot, readOnlyDirectory, out _, out error))
                {
                    error = $"External tool '{tool.Name}' has an invalid readOnlyDirectory '{readOnlyDirectory}': {error}";
                    return false;
                }
            }
        }

        if (tool.Command.EnvironmentVariables is not null)
        {
            foreach (var environmentVariable in tool.Command.EnvironmentVariables)
            {
                if (!IsValidEnvironmentVariableName(environmentVariable.Key))
                {
                    error = $"External tool '{tool.Name}' has invalid environment variable name '{environmentVariable.Key}'.";
                    return false;
                }
            }
        }

        if (tool.Command.ArgumentEnvironmentVariables is not null)
        {
            foreach (var environmentVariable in tool.Command.ArgumentEnvironmentVariables)
            {
                if (!IsValidEnvironmentVariableName(environmentVariable.Key))
                {
                    error = $"External tool '{tool.Name}' has invalid argument environment variable name '{environmentVariable.Key}'.";
                    return false;
                }

                if (!IsValidArgumentReference(environmentVariable.Value))
                {
                    error = $"External tool '{tool.Name}' has invalid argument environment mapping '{environmentVariable.Key}'.";
                    return false;
                }
            }
        }

        if (tool.RuntimeConfigSchema is not null)
        {
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in tool.RuntimeConfigSchema)
            {
                if (string.IsNullOrWhiteSpace(field.Key))
                {
                    error = $"External tool '{tool.Name}' has a runtime config field without a key.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(field.Label))
                {
                    error = $"External tool '{tool.Name}' has a runtime config field '{field.Key}' without a label.";
                    return false;
                }

                if (!seenKeys.Add(field.Key))
                {
                    error = $"External tool '{tool.Name}' defines runtime config field '{field.Key}' more than once.";
                    return false;
                }

                if (!IsValidEnvironmentVariableName(field.TargetEnvironmentVariable))
                {
                    error = $"External tool '{tool.Name}' has invalid runtime config target '{field.TargetEnvironmentVariable}'.";
                    return false;
                }

                if (!seenTargets.Add(field.TargetEnvironmentVariable))
                {
                    error = $"External tool '{tool.Name}' maps multiple runtime config fields to '{field.TargetEnvironmentVariable}'.";
                    return false;
                }

                if (field.Type == ExternalToolRuntimeConfigFieldType.Select && (field.Options is null || field.Options.Count == 0))
                {
                    error = $"External tool '{tool.Name}' runtime config field '{field.Key}' must define options.";
                    return false;
                }

                if (field.Type == ExternalToolRuntimeConfigFieldType.Secret && !string.IsNullOrWhiteSpace(field.DefaultValue))
                {
                    error = $"External tool '{tool.Name}' runtime config field '{field.Key}' cannot define a default secret value.";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsValidEnvironmentVariableName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name) && EnvironmentVariableNameRegex.IsMatch(name);
    }

    private static bool IsValidArgumentReference(string? reference)
    {
        return !string.IsNullOrWhiteSpace(reference) && ArgumentReferenceRegex.IsMatch(reference);
    }

    private static bool IsSupportedRunner(string? runner, ISet<string> allowedRunners)
    {
        if (string.IsNullOrWhiteSpace(runner))
        {
            return allowedRunners.Contains("exec");
        }

        return allowedRunners.Contains(runner);
    }

    private static ISet<string> ResolveAllowedRunners(IConfiguration config)
    {
        var configured = config["OpenParrot:Tools:AllowedRunners"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            return new HashSet<string>(["exec", "sh"], StringComparer.OrdinalIgnoreCase);
        }

        var allowedRunners = configured
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (allowedRunners.Count == 0)
        {
            allowedRunners.Add("exec");
        }

        return allowedRunners;
    }

    private static bool TryResolveCommandPath(string commandsRoot, string? relativePath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "The command path must not be empty.";
            return false;
        }

        if (Path.IsPathRooted(relativePath))
        {
            error = "The command path must be relative to the commands root.";
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(commandsRoot));
        var candidate = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
        {
            error = "The command path must stay within the commands root.";
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private static bool TryResolveWorkspaceRelativePath(string workspaceRoot, string? relativePath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "The working directory must not be empty.";
            return false;
        }

        if (Path.IsPathRooted(relativePath))
        {
            error = "The working directory must be relative to the workspace root.";
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var candidate = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
        {
            error = "The working directory must stay within the workspace root.";
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private string ResolveCommandsRoot()
    {
        var configured = config["OpenParrot:Tools:CommandsRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        if (Directory.Exists("/workspace/tools"))
        {
            return "/workspace/tools";
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "docker", "workspace", "tools"));
    }

    private string ResolveWorkspaceRoot()
    {
        var configured = config["OpenParrot:Tools:WorkspaceRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        if (Directory.Exists("/workspace"))
        {
            return "/workspace";
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "docker", "workspace"));
    }

    static FileBasedToolRegistry()
    {
        JsonOptions.Converters.Add(new JsonStringEnumConverter());
    }

    private static readonly Regex ArgumentReferenceRegex = new("^[A-Za-z0-9_]+(?:\\.[A-Za-z0-9_]+)*$", RegexOptions.Compiled);
    private static readonly Regex EnvironmentVariableNameRegex = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public FileBasedToolRegistry(IConfiguration config, AgentRuntimeConfigResolver agentRuntimeConfigResolver, ILogger<FileBasedToolRegistry> logger)
        : this(config, agentRuntimeConfigResolver, new RouteSettingsClient(new ConfigurationBuilder().Build(), new DisabledToolRegistryHttpClientFactory(), NullLogger<RouteSettingsClient>.Instance), logger)
    {
    }
}

file sealed class DisabledToolRegistryHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new DisabledToolRegistryHttpMessageHandler(), disposeHandler: true);
}

file sealed class DisabledToolRegistryHttpMessageHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
