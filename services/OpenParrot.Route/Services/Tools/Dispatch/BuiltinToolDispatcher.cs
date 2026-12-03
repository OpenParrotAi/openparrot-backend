using OpenParrot.Shared.Tools;

namespace OpenParrot.Route.Services.Tools.Dispatch;

/// <summary>
/// Owns the per-tool-name lookup of <see cref="IBuiltinTool"/> implementations
/// injected via DI. Replaces the 49-arm <c>toolName switch</c> previously
/// embedded in <c>ToolExecutor.ExecuteBuiltInAsync</c>.
/// </summary>
public interface IBuiltinToolDispatcher
{
    Task<string> DispatchAsync(ToolContext context, CancellationToken cancellationToken);
}

public sealed class BuiltinToolRegistry
{
    private readonly List<IBuiltinTool> _tools = [];

    public void Register(IBuiltinTool tool) => _tools.Add(tool);

    public IReadOnlyList<IBuiltinTool> Snapshot() => _tools.ToArray();
}

public sealed class BuiltinToolDispatcher : IBuiltinToolDispatcher
{
    private readonly IReadOnlyDictionary<string, IBuiltinTool> _byName;
    private readonly IToolRegistry _toolRegistry;
    private readonly ILogger<BuiltinToolDispatcher> _logger;

    public BuiltinToolDispatcher(
        BuiltinToolRegistry registry,
        IToolRegistry toolRegistry,
        ILogger<BuiltinToolDispatcher> logger)
    {
        _toolRegistry = toolRegistry;
        _logger = logger;
        _byName = registry.Snapshot().ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<string> DispatchAsync(ToolContext context, CancellationToken cancellationToken)
    {
        if (!_byName.TryGetValue(context.Tool.Name, out var tool))
        {
            throw new InvalidOperationException($"Unsupported builtin tool: '{context.Tool.Name}'.");
        }

        return await tool.ExecuteAsync(context, cancellationToken);
    }
}

/// <summary>
/// Runs once at app start. Validates that every <see cref="ToolDefinition"/>
/// declared in <see cref="BuiltInToolCatalog.All"/> has a registered
/// <see cref="IBuiltinTool"/> implementation, and vice versa. Fails fast
/// on mismatch so a missing handler is detected at boot rather than at
/// first tool invocation.
/// </summary>
public sealed class BuiltinToolCatalogValidator : IHostedService
{
    private readonly BuiltinToolRegistry _registry;
    private readonly ILogger<BuiltinToolCatalogValidator> _logger;

    public BuiltinToolCatalogValidator(BuiltinToolRegistry registry, ILogger<BuiltinToolCatalogValidator> logger)
    {
        _registry = registry;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var catalogNames = BuiltInToolCatalog.All
            .Select(t => t.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var registeredNames = _registry.Snapshot()
            .Select(t => t.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = catalogNames.Except(registeredNames).OrderBy(n => n).ToArray();
        var orphans = registeredNames.Except(catalogNames).OrderBy(n => n).ToArray();

        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"Builtin tool catalog / dispatcher mismatch: {missing.Length} catalog entries have no IBuiltinTool handler: " +
                string.Join(", ", missing));
        }

        if (orphans.Length > 0)
        {
            throw new InvalidOperationException(
                $"Builtin tool catalog / dispatcher mismatch: {orphans.Length} IBuiltinTool handlers are not in the catalog: " +
                string.Join(", ", orphans));
        }

        _logger.LogInformation("Builtin tool catalog validation passed: {Count} tools, all catalog entries have handlers.", registeredNames.Count);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
