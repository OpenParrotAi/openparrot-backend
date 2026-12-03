using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Utility;

public sealed class ArrayCountTool : IBuiltinTool
{
    public string Name => "array_count";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var count = 0;
        if (args.TryGetElement("items", out var itemsElement) && itemsElement.ValueKind == JsonValueKind.Array)
        {
            count = itemsElement.GetArrayLength();
        }

        var json = JsonSerializer.Serialize(new
        {
            count
        });

        return Task.FromResult(json);
    }
}
