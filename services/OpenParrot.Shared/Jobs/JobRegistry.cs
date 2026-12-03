using OpenParrot.Shared.Contracts;
using Cronos;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace OpenParrot.Shared.Jobs;

public interface IJobRegistry
{
    AgentJobRegistrySnapshot GetSnapshot();
}

public static class JobDocumentParser
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();
    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.Preserve)
        .Build();

    public static bool TryParseStructuredJobsDocument(string agentId, string content, out IReadOnlyList<AgentJobDocumentEntry>? jobs, out IReadOnlyList<AgentJobRegistryIssue> issues)
    {
        jobs = null;
        var collectedIssues = new List<AgentJobRegistryIssue>();

        if (!TryExtractFrontmatter(content, out var frontmatter, out var error))
        {
            collectedIssues.Add(new AgentJobRegistryIssue(
                $"Jobs for agent '{agentId}' are invalid: {error}.",
                agentId));
            issues = collectedIssues;
            return false;
        }

        JobFileFrontmatter? document;
        try
        {
            document = Deserializer.Deserialize<JobFileFrontmatter>(frontmatter);
        }
        catch (Exception ex)
        {
            collectedIssues.Add(new AgentJobRegistryIssue(
                $"Jobs for agent '{agentId}' contain invalid YAML: {ex.Message}",
                agentId));
            issues = collectedIssues;
            return false;
        }

        if (document?.Jobs is not { Count: > 0 })
        {
            collectedIssues.Add(new AgentJobRegistryIssue(
                $"Jobs for agent '{agentId}' must define at least one job under 'jobs'.",
                agentId));
            issues = collectedIssues;
            return false;
        }

        var parsedJobs = new List<AgentJobDocumentEntry>();
        foreach (var job in document.Jobs)
        {
            var jobId = job.Id?.Trim();
            var name = job.Name?.Trim();
            var description = job.Description?.Trim();
            var schedule = job.Schedule?.Trim();
            var message = job.Message?.Trim();
            var timeZone = job.TimeZone?.Trim();

            if (string.IsNullOrWhiteSpace(jobId)
                || string.IsNullOrWhiteSpace(name)
                || string.IsNullOrWhiteSpace(description)
                || string.IsNullOrWhiteSpace(schedule)
                || string.IsNullOrWhiteSpace(message))
            {
                collectedIssues.Add(new AgentJobRegistryIssue(
                    $"Jobs for agent '{agentId}' contain a job with missing required fields. Required: id, name, description, schedule, message.",
                    agentId,
                    jobId));
                continue;
            }

            try
            {
                CronExpression.Parse(schedule, CronFormat.Standard);
            }
            catch (Exception ex)
            {
                collectedIssues.Add(new AgentJobRegistryIssue(
                    $"Jobs for agent '{agentId}' contain job '{jobId}' with invalid cron schedule '{schedule}': {ex.Message}",
                    agentId,
                    jobId));
                continue;
            }

            try
            {
                JobScheduleTimeZone.Resolve(timeZone);
            }
            catch (ArgumentException ex)
            {
                collectedIssues.Add(new AgentJobRegistryIssue(
                    $"Jobs for agent '{agentId}' contain job '{jobId}' with invalid time zone '{timeZone}': {ex.Message}",
                    agentId,
                    jobId));
                continue;
            }

            parsedJobs.Add(new AgentJobDocumentEntry(
                jobId,
                name,
                description,
                schedule,
                message,
                job.Enabled ?? true,
                timeZone));
        }

        var duplicateIds = parsedJobs
            .GroupBy(job => job.JobId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .ToArray();
        foreach (var duplicateId in duplicateIds)
        {
            collectedIssues.Add(new AgentJobRegistryIssue(
                $"Jobs for agent '{agentId}' contain duplicate job id '{duplicateId.Key}'.",
                agentId,
                duplicateId.Key));
        }

        if (collectedIssues.Count > 0)
        {
            issues = collectedIssues;
            return false;
        }

        jobs = parsedJobs;
        issues = [];
        return true;
    }

    public static bool TryParseJobsDocument(string agentId, string content, out IReadOnlyList<AgentJobDefinition>? jobs, out IReadOnlyList<AgentJobRegistryIssue> issues)
    {
        jobs = null;
        if (!TryParseStructuredJobsDocument(agentId, content, out var parsedJobs, out issues))
        {
            return false;
        }

        jobs = parsedJobs!
            .Select(job => new AgentJobDefinition(
                agentId,
                job.JobId,
                job.Name,
                job.Description,
                job.Schedule,
                job.Message,
                job.Enabled,
                job.TimeZone))
            .ToArray();
        return true;
    }

    public static string RenderJobsDocument(IReadOnlyList<AgentJobDocumentEntry> jobs)
    {
        var frontmatter = Serializer.Serialize(new JobFileFrontmatter
        {
            Jobs = jobs
                .Select(job => new JobEntry
                {
                    Id = job.JobId.Trim(),
                    Name = job.Name.Trim(),
                    Description = job.Description.Trim(),
                    Schedule = job.Schedule.Trim(),
                    Message = job.Message.Trim(),
                    Enabled = job.Enabled,
                    TimeZone = string.IsNullOrWhiteSpace(job.TimeZone) ? null : job.TimeZone.Trim()
                })
                .ToList()
        }).TrimEnd();

        return $"---{Environment.NewLine}{frontmatter}{Environment.NewLine}---{Environment.NewLine}{Environment.NewLine}# Jobs{Environment.NewLine}{Environment.NewLine}Managed by OpenParrot. Edit through the CLI or the jobs API.{Environment.NewLine}";
    }

    private static bool TryExtractFrontmatter(string content, out string frontmatter, out string error)
    {
        frontmatter = string.Empty;
        error = string.Empty;

        using var reader = new StringReader(content);
        var firstLine = reader.ReadLine();
        if (!string.Equals(firstLine?.Trim(), "---", StringComparison.Ordinal))
        {
            error = "missing YAML frontmatter start marker";
            return false;
        }

        var lines = new List<string>();
        string? line;
        var foundClosingMarker = false;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.Equals(line.Trim(), "---", StringComparison.Ordinal))
            {
                foundClosingMarker = true;
                break;
            }

            lines.Add(line);
        }

        if (!foundClosingMarker)
        {
            error = "missing YAML frontmatter closing marker";
            return false;
        }

        frontmatter = string.Join(Environment.NewLine, lines);
        return true;
    }

    private sealed class JobFileFrontmatter
    {
        public List<JobEntry>? Jobs { get; set; }
    }

    private sealed class JobEntry
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Schedule { get; set; }
        public string? Message { get; set; }
        public bool? Enabled { get; set; }
        public string? TimeZone { get; set; }
    }
}