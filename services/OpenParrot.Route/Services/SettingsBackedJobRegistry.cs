using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Jobs;

namespace OpenParrot.Route.Services;

public sealed class SettingsBackedJobRegistry(RouteSettingsClient settingsClient) : IJobRegistry
{
    public AgentJobRegistrySnapshot GetSnapshot()
    {
        var jobs = settingsClient.ListJobs();
        var jobsByAgent = jobs
            .GroupBy(x => x.AgentId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<AgentJobDefinition>)group
                    .OrderBy(x => x.JobId, StringComparer.OrdinalIgnoreCase)
                    .Select(ToDefinition)
                    .ToArray(),
                StringComparer.OrdinalIgnoreCase);

        return new AgentJobRegistrySnapshot(jobsByAgent, []);
    }

    private static AgentJobDefinition ToDefinition(SettingsJobRecord job)
    {
        return new AgentJobDefinition(
            job.AgentId,
            job.JobId,
            job.Name,
            job.Description,
            job.Schedule,
            job.Message,
            job.Enabled,
            job.TimeZone,
            job.CreatorUserId,
            job.ExecutionMode,
            job.DelegationTemplateId);
    }
}