using System.Text.Json;
using OpenParrot.Route.Services.Tools.Archive;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Route.Services.Tools.Security;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools;

/// <summary>
/// Adapters that wrap the legacy <see cref="IArchiveExtractor"/> and
/// <see cref="IArchiveCompressor"/> services behind the <see cref="IBuiltinTool"/>
/// interface. The virus-scan adapter is retained for focused tests and a possible
/// later reintroduction, but is not registered by the version 1.0 application.
/// </summary>
public sealed class FileExtractAdapter(IArchiveExtractor extractor) : IBuiltinTool
{
    public string Name => "file_extract";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        return Task.FromResult(extractor.Extract(
            context.AgentId,
            context.ArgumentsJson,
            context.WorkflowArtifactPlanId,
            context.WorkflowArtifactNodeId));
    }
}

public sealed class FileCompressAdapter(IArchiveCompressor compressor) : IBuiltinTool
{
    public string Name => "file_compress";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        return await compressor.CompressAsync(
            context.AgentId,
            context.ArgumentsJson,
            context.WorkflowArtifactPlanId,
            context.WorkflowArtifactNodeId,
            cancellationToken);
    }
}

public sealed class VirusScanAdapter(IVirusScanTool scanner) : IBuiltinTool
{
    public string Name => "virus_scan";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        return await scanner.ScanAsync(context.ArgumentsJson, cancellationToken);
    }
}
