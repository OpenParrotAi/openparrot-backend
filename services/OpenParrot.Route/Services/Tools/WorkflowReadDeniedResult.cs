using System.Text.Json;

namespace OpenParrot.Route.Services.Tools;

internal static class WorkflowReadDeniedResult
{
    public static string Serialize(IDictionary<string, object?> fields, bool mutationApplied = true)
    {
        fields["skipped"] = true;
        fields["reason"] = WorkflowArtifactReadDeniedException.Reason;
        fields["skippedDenied"] = 1;
        if (!mutationApplied)
        {
            fields["mutationApplied"] = false;
        }

        return JsonSerializer.Serialize(fields);
    }
}
