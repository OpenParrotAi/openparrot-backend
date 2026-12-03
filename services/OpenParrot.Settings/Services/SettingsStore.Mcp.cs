using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Tools;

namespace OpenParrot.Settings.Services;

public sealed partial class SettingsStore
{
    public async Task<McpRuntimeConnection?> GetMcpRuntimeConnectionAsync(string serverId, CancellationToken ct)
    {
        var entity = await db.McpServers.AsNoTracking().SingleOrDefaultAsync(x => x.ServerId == serverId, ct);
        return entity is null ? null : new(entity.ServerId, entity.Enabled, entity.Transport, entity.Url,
            ReadMcpTools(entity.ToolsJson),
            DeserializeStringDictionary(entity.EnvironmentVariablesJson).Count > 0
                || !string.IsNullOrWhiteSpace(entity.SecretValuesCiphertext));
    }

    public async Task<IReadOnlyList<McpToolRecord>> GetMcpToolsAsync(string serverId, CancellationToken ct)
    {
        var entity = await db.McpServers.AsNoTracking().SingleOrDefaultAsync(x => x.ServerId == serverId, ct)
            ?? throw new SettingsValidationException("MCP server not found.");
        return ReadMcpTools(entity.ToolsJson);
    }

    public async Task<IReadOnlyList<McpToolRecord>> SaveMcpDiscoveryAsync(string serverId,
        DateTimeOffset expectedVersion, IReadOnlyList<McpToolRecord> discovered, CancellationToken ct)
    {
        var entity = await db.McpServers.SingleOrDefaultAsync(x => x.ServerId == serverId, ct)
            ?? throw new SettingsValidationException("MCP server not found.");
        await db.Entry(entity).ReloadAsync(ct);
        if (entity.UpdatedAt != expectedVersion)
            throw new SettingsValidationException("MCP configuration changed. Load the tools again.");
        var previous = ReadMcpTools(entity.ToolsJson).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var tools = discovered.Select(tool => previous.TryGetValue(tool.Name, out var old) && old.Revision == tool.Revision
            ? tool with { Approved = old.Approved, RiskLevel = old.RiskLevel }
            : tool with { Approved = false, RiskLevel = "high" }).ToArray();
        if (tools.Length > 100 || tools.Select(x => x.ModelName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tools.Length)
            throw new SettingsValidationException("MCP discovery returned too many tools or conflicting names.");
        var otherNames = (await ListToolsAsync(ct)).Where(x => x.Definition.Mcp?.ServerId != serverId)
            .Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var otherServer in await db.McpServers.AsNoTracking().Where(x => x.ServerId != serverId).ToListAsync(ct))
            otherNames.UnionWith(ReadMcpTools(otherServer.ToolsJson).Select(x => x.ModelName));
        if (tools.Any(x => otherNames.Contains(x.ModelName)))
            throw new SettingsValidationException("MCP tool names conflict with registered tools.");
        entity.ToolsJson = JsonSerializer.Serialize(tools, JsonOptions);
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveMcpChangesAsync(ct);
        return tools;
    }

    public async Task<IReadOnlyList<McpToolRecord>> ApproveMcpToolAsync(string serverId, McpToolApproval approval, CancellationToken ct)
    {
        var entity = await db.McpServers.SingleOrDefaultAsync(x => x.ServerId == serverId, ct)
            ?? throw new SettingsValidationException("MCP server not found.");
        var tools = ReadMcpTools(entity.ToolsJson).ToArray();
        var index = Array.FindIndex(tools, x => x.Name == approval.Name && x.Revision == approval.Revision);
        if (index < 0) throw new SettingsValidationException("The tool definition changed. Load the tools again.");
        var risk = ToolRiskLevel.Normalize(approval.RiskLevel)
            ?? throw new SettingsValidationException("Select a valid tool risk level.");
        tools[index] = tools[index] with { Approved = approval.Approved, RiskLevel = risk };
        entity.ToolsJson = JsonSerializer.Serialize(tools, JsonOptions);
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveMcpChangesAsync(ct);
        return tools;
    }

    private async Task SaveMcpChangesAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        { throw new SettingsValidationException("MCP configuration changed. Reload and try again."); }
    }

    private async Task<IReadOnlyList<ToolRecord>> ListMcpToolRecordsAsync(CancellationToken ct)
    {
        var servers = await db.McpServers.AsNoTracking().Where(x => x.Enabled && x.Transport == "streamableHttp").ToListAsync(ct);
        return servers.SelectMany(server => ReadMcpTools(server.ToolsJson).Where(x => x.Approved).Select(tool =>
        {
            var definition = tool.ToDefinition(server.ServerId);
            return new ToolRecord(tool.ModelName, definition, SerializeToolDefinition(definition), server.UpdatedAt,
                "mcp", false, "mcp");
        })).ToArray();
    }

    private static IReadOnlyList<McpToolRecord> ReadMcpTools(string json) =>
        JsonSerializer.Deserialize<McpToolRecord[]>(json, JsonOptions) ?? [];
}
