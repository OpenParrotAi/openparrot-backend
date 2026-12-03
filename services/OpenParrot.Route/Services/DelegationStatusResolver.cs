using System.Net;
using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public interface IDelegationStatusResolver
{
    Task<AgentDelegationStatusDocument> ResolveAsync(string delegationId, CancellationToken cancellationToken);
}

public sealed class DelegationStatusResolver(IHttpClientFactory httpClientFactory, IConfiguration config) : IDelegationStatusResolver
{
    public async Task<AgentDelegationStatusDocument> ResolveAsync(string delegationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(delegationId))
        {
            throw new InvalidOperationException("delegationId is required.");
        }

        var client = CreateInternalClient();
        var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
        using var runResponse = await client.GetAsync(
            $"{sessionBaseUrl.TrimEnd('/')}/api/runs/by-correlation/{Uri.EscapeDataString(delegationId)}",
            cancellationToken);

        if (runResponse.StatusCode == HttpStatusCode.NotFound)
        {
            return new AgentDelegationStatusDocument(
                DelegationId: delegationId,
                TargetAgentId: null,
                UserId: null,
                Status: "queued");
        }

        if (!runResponse.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(runResponse, cancellationToken);
            throw new InvalidOperationException($"Delegation run lookup failed: {details}");
        }

        var run = await runResponse.Content.ReadFromJsonAsync<Run>(CreateJsonOptions(), cancellationToken)
            ?? throw new InvalidOperationException("Delegation run lookup returned an empty body.");
        var steps = new List<RunStep>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var query = cursor is null ? string.Empty : $"?cursor={Uri.EscapeDataString(cursor)}";
            using var stepsResponse = await client.GetAsync(
                $"{sessionBaseUrl.TrimEnd('/')}/api/runs/{Uri.EscapeDataString(run.RunId)}/steps{query}",
                cancellationToken);
            if (!stepsResponse.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(stepsResponse, cancellationToken);
                throw new InvalidOperationException($"Delegation run-step lookup failed: {details}");
            }

            var page = await stepsResponse.Content.ReadFromJsonAsync<CursorPage<RunStep>>(CreateJsonOptions(), cancellationToken)
                ?? throw new InvalidOperationException("Delegation run-step lookup returned an empty body.");
            steps.AddRange(page.Items);
            cursor = page.NextCursor;
            if (cursor is not null && !seenCursors.Add(cursor))
            {
                throw new InvalidOperationException("Delegation run-step lookup returned a repeated cursor.");
            }
        }
        while (cursor is not null);

        var finalStep = steps
            .Where(step => step.StepType == RunStepType.FinalResponseStored && !string.IsNullOrWhiteSpace(step.Output))
            .OrderByDescending(step => step.StepOrder)
            .FirstOrDefault();

        return new AgentDelegationStatusDocument(
            DelegationId: delegationId,
            TargetAgentId: run.AgentId,
            UserId: run.UserId,
            Status: NormalizeStatus(run.Status),
            ChildRunId: run.RunId,
            FinalText: finalStep?.Output,
            CompletedAt: run.CompletedAt,
            FailureReason: run.FailureReason,
            CorrelationId: run.CorrelationId);
    }

    private HttpClient CreateInternalClient()
    {
        return httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
    }

    private static System.Text.Json.JsonSerializerOptions CreateJsonOptions()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        return options;
    }

    private static string NormalizeStatus(RunStatus status)
    {
        return status switch
        {
            RunStatus.Completed => "completed",
            RunStatus.Failed => "failed",
            RunStatus.DeadLettered => "failed",
            RunStatus.Running => "running",
            RunStatus.WaitingForTool => "running",
            RunStatus.WaitingForInput => "running",
            _ => "queued"
        };
    }
}
