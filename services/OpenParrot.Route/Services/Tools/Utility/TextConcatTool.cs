using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Utility;

public sealed class TextConcatTool : IBuiltinTool
{
    public string Name => "text_concat";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var separator = args.GetStringOrDefault("separator") ?? string.Empty;

        var parts = new List<string>();
        if (args.TryGetElement("parts", out var partsElement) && partsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in partsElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    parts.Add(element.GetString() ?? string.Empty);
                }
            }
        }

        var result = string.Join(separator, parts);

        var json = JsonSerializer.Serialize(new
        {
            separator,
            parts,
            result
        });

        return Task.FromResult(json);
    }
}
