using OpenParrot.Shared.Llm;
using SharedBuiltInToolCatalog = OpenParrot.Shared.Tools.BuiltInToolCatalog;

namespace OpenParrot.Route.Services;

public static class BuiltInToolCatalog
{
    public static IReadOnlyList<ToolDefinition> All { get; } = SharedBuiltInToolCatalog.All;

    public static Dictionary<string, ToolDefinition> CreateDictionary()
    {
        return SharedBuiltInToolCatalog.CreateDictionary();
    }
}