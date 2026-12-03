using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Route.Services.Tools.Delegation;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Settings;

/// <summary>
/// Static helpers that consolidate the 6 read + 6 write strategies for the
/// per-resource-type settings tools. Each method takes the resolved
/// <see cref="HttpClient"/>, <see cref="IConfiguration"/>, and a
/// pre-deserialized arguments record (for reads) or the relevant fields
/// (for writes).
/// </summary>
public static class SettingsTools
{
    // -------- READ strategies --------

    public static async Task<string> ReadAgentConfigAsync(
        string agentId, AgentRuntimeConfig agentConfig, SettingsReadRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/runtime/agents/{Uri.EscapeDataString(targetAgentId)}/configuration",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return JsonSerializer.Serialize(new
            {
                resourceType = "agent_config",
                found = false,
                agentId = targetAgentId,
                agent = (AgentConfiguration?)null
            }, JsonOptionsSource.Web);
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var payload = await response.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings read response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "agent_config",
            found = true,
            agentId = targetAgentId,
            agent = payload
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> ReadAgentMarkdownAsync(
        string agentId, AgentRuntimeConfig agentConfig, SettingsReadRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/runtime/agents/{Uri.EscapeDataString(targetAgentId)}/instructions",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return JsonSerializer.Serialize(new
            {
                resourceType = "agent_markdown",
                found = false,
                agentId = targetAgentId,
                markdown = string.Empty,
                updatedAt = (DateTimeOffset?)null
            }, JsonOptionsSource.Web);
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var payload = await response.Content.ReadFromJsonAsync<AgentMarkdownDocument>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings read response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "agent_markdown",
            found = true,
            agentId = payload.AgentId,
            markdown = payload.Markdown,
            updatedAt = payload.UpdatedAt
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> ReadMemoryAsync(
        string agentId, string? userId, AgentRuntimeConfig agentConfig, SettingsReadRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("Memory tool calls require a user context. This run was not started by an end user, so per-user memory is unavailable.");
        }

        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/users/{Uri.EscapeDataString(userId)}/agents/{Uri.EscapeDataString(targetAgentId)}/memory",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return JsonSerializer.Serialize(new
            {
                resourceType = "memory",
                found = false,
                agentId = targetAgentId,
                memory = string.Empty,
                updatedAt = (DateTimeOffset?)null,
                userId
            }, JsonOptionsSource.Web);
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var payload = await response.Content.ReadFromJsonAsync<AgentMemoryDocument>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings read response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "memory",
            found = true,
            agentId = payload.AgentId,
            memory = payload.Memory,
            updatedAt = payload.UpdatedAt,
            userId = payload.UserId ?? userId
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> ReadJobsStructuredAsync(
        string agentId, string? userId, AgentRuntimeConfig agentConfig, SettingsReadRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var actingUserId = RequireJobUserContext(userId);
        var runtimeJobsUrl = BuildRuntimeJobsUrl(config, actingUserId, targetAgentId);
        using var response = await client.GetAsync(
            runtimeJobsUrl,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return JsonSerializer.Serialize(new
            {
                resourceType = "job",
                found = false,
                agentId = targetAgentId,
                jobs = Array.Empty<AgentJobDocumentEntry>(),
                updatedAt = (DateTimeOffset?)null
            }, JsonOptionsSource.Web);
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var jobs = await response.Content.ReadFromJsonAsync<IReadOnlyList<SettingsJobRecord>>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings read response was empty.");
        var entries = jobs.Select(ToJobDocumentEntry).ToArray();

        return JsonSerializer.Serialize(new
        {
            resourceType = "job",
            found = true,
            agentId = targetAgentId,
            jobs = entries,
            updatedAt = jobs.Count == 0 ? DateTimeOffset.UtcNow : jobs.Max(job => job.UpdatedAt)
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> ReadSkillAsync(
        string agentId, string? userId, AgentRuntimeConfig agentConfig, SettingsReadRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var name = RequireField(arguments.Name, "name");
        if (IsWildcard(name))
        {
            return await ReadAllSkillsAsync(agentId, userId, agentConfig, client, config, cancellationToken);
        }

        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/skills/{Uri.EscapeDataString(name)}",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                var fallback = await FindSettingsSkillAsync(client, config, name, cancellationToken);
                if (fallback is not null)
                {
                    EnsureSettingsSkillCanBeRead(agentId, userId, agentConfig, fallback);
                    return JsonSerializer.Serialize(new
                    {
                        resourceType = "skill",
                        found = true,
                        skill = fallback
                    }, JsonOptionsSource.Web);
                }

                return JsonSerializer.Serialize(new
                {
                    resourceType = "skill",
                    found = false,
                    name,
                    skill = (SkillRecord?)null
                }, JsonOptionsSource.Web);
            }

            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var payload = await response.Content.ReadFromJsonAsync<SkillRecord>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings read response was empty.");
        EnsureSettingsSkillCanBeRead(agentId, userId, agentConfig, payload);

        return JsonSerializer.Serialize(new
        {
            resourceType = "skill",
            found = true,
            skill = payload
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> ReadToolDefinitionAsync(
        SettingsReadRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var name = RequireField(arguments.Name, "name");
        if (IsWildcard(name))
        {
            return await ReadAllToolDefinitionsAsync(client, config, cancellationToken);
        }

        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/tools/{Uri.EscapeDataString(name)}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return JsonSerializer.Serialize(new
            {
                resourceType = "tool_definition",
                found = false,
                name,
                definition = (ToolDefinition?)null,
                updatedAt = (DateTimeOffset?)null
            }, JsonOptionsSource.Web);
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var payload = await response.Content.ReadFromJsonAsync<ToolRecord>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings read response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "tool_definition",
            found = true,
            name = payload.Name,
            definition = payload.Definition,
            updatedAt = payload.UpdatedAt
        }, JsonOptionsSource.Web);
    }

    private static async Task<string> ReadAllSkillsAsync(
        string agentId, string? userId, AgentRuntimeConfig agentConfig, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/skills",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var payload = await response.Content.ReadFromJsonAsync<IReadOnlyList<SkillRecord>>(JsonOptionsSource.Web, cancellationToken) ?? [];
        var skills = payload
            .Where(skill => string.IsNullOrWhiteSpace(skill.OwnerAgentId))
            .Where(skill => SettingsSkillCanBeRead(agentId, userId, agentConfig, skill))
            .Where(skill => (!string.IsNullOrWhiteSpace(userId)
                    && !string.IsNullOrWhiteSpace(skill.OwnerUserId)
                    && string.Equals(skill.OwnerUserId, userId, StringComparison.Ordinal))
                || agentConfig.SkillAllowlist.Count == 0
                || agentConfig.SkillAllowlist.Contains(skill.Name, StringComparer.OrdinalIgnoreCase))
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            resourceType = "skill",
            found = true,
            name = "*",
            skills
        }, JsonOptionsSource.Web);
    }

    private static async Task<string> ReadAllToolDefinitionsAsync(HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/tools",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        var tools = await response.Content.ReadFromJsonAsync<IReadOnlyList<ToolRecord>>(JsonOptionsSource.Web, cancellationToken) ?? [];
        return JsonSerializer.Serialize(new
        {
            resourceType = "tool_definition",
            found = true,
            name = "*",
            tools
        }, JsonOptionsSource.Web);
    }

    // -------- WRITE strategies --------

    public static async Task<string> WriteAgentConfigAsync(
        string agentId, AgentRuntimeConfig agentConfig, SettingsWriteRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var payload = arguments.Agent ?? throw new InvalidOperationException("agent is required for resourceType 'agent_config'.");
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.PutAsJsonAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/runtime/agents/{Uri.EscapeDataString(targetAgentId)}/configuration",
            payload,
            JsonOptionsSource.Web,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                throw new ToolUsageException(
                    "settings_agent_config_validation_failed",
                    ToolExecutionFailureKind.InvalidArguments,
                    "The agent configuration was rejected because one or more fields are invalid.",
                    recoveryHint: "Correct the agent configuration fields and retry the tool call.");
            }
            throw new InvalidOperationException($"Settings write failed: {details}");
        }

        var result = await response.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings write response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "agent_config",
            agent = result
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> WriteAgentMarkdownAsync(
        string agentId, AgentRuntimeConfig agentConfig, SettingsWriteRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var markdown = RequireContent(arguments);
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.PutAsJsonAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/runtime/agents/{Uri.EscapeDataString(targetAgentId)}/instructions",
            new AgentMarkdownUpsert(markdown),
            JsonOptionsSource.Web,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                throw new ToolUsageException(
                    "settings_agent_instructions_validation_failed",
                    ToolExecutionFailureKind.InvalidArguments,
                    "The agent instructions were rejected because the markdown is invalid.",
                    recoveryHint: "Correct the markdown and retry the tool call.");
            }
            throw new InvalidOperationException($"Settings write failed: {details}");
        }

        var result = await response.Content.ReadFromJsonAsync<AgentMarkdownDocument>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings write response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "agent_markdown",
            agentId = result.AgentId,
            markdown = result.Markdown,
            updatedAt = result.UpdatedAt
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> WriteMemoryAsync(
        string agentId, string? userId, AgentRuntimeConfig agentConfig, SettingsWriteRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("Memory tool calls require a user context. This run was not started by an end user, so per-user memory cannot be written.");
        }

        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var content = RequireContent(arguments);
        var mode = string.IsNullOrWhiteSpace(arguments.Mode) ? "replace" : arguments.Mode;
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        using var response = await client.PutAsJsonAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/users/{Uri.EscapeDataString(userId)}/agents/{Uri.EscapeDataString(targetAgentId)}/memory",
            new AgentMemoryUpsert(content, mode),
            JsonOptionsSource.Web,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings write failed: {details}");
        }

        var result = await response.Content.ReadFromJsonAsync<AgentMemoryDocument>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings write response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "memory",
            agentId = result.AgentId,
            memory = result.Memory,
            updatedAt = result.UpdatedAt,
            userId = result.UserId ?? userId,
            mode
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> WriteJobsStructuredAsync(
        string agentId, string? userId, AgentRuntimeConfig agentConfig, SettingsWriteRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var actingUserId = RequireJobUserContext(userId);
        var runtimeJobsUrl = BuildRuntimeJobsUrl(config, actingUserId, targetAgentId);
        var normalizedOperation = NormalizeOperation(arguments.Operation);

        if (string.Equals(normalizedOperation, "delete", StringComparison.Ordinal))
        {
            var jobId = RequireField(
                string.IsNullOrWhiteSpace(arguments.JobId) ? arguments.Job?.JobId : arguments.JobId,
                "jobId");
            using var deleteResponse = await client.DeleteAsync(
                $"{runtimeJobsUrl}/{Uri.EscapeDataString(jobId)}",
                cancellationToken);

            if (!deleteResponse.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(deleteResponse, cancellationToken);
                throw new InvalidOperationException($"Settings write failed: {details}");
            }

            return JsonSerializer.Serialize(new
            {
                resourceType = "job",
                agentId = targetAgentId,
                jobId,
                operation = "delete"
            }, JsonOptionsSource.Web);
        }

        if (arguments.Job is not null)
        {
            var jobId = RequireField(
                string.IsNullOrWhiteSpace(arguments.JobId) ? arguments.Job.JobId : arguments.JobId,
                "jobId");

            using var response = await client.PutAsJsonAsync(
                $"{runtimeJobsUrl}/{Uri.EscapeDataString(jobId)}",
                ToSettingsJobUpsert(arguments.Job, actingUserId),
                JsonOptionsSource.Web,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
                throw new InvalidOperationException($"Settings write failed: {details}");
            }

            var saved = await response.Content.ReadFromJsonAsync<SettingsJobRecord>(JsonOptionsSource.Web, cancellationToken)
                ?? throw new InvalidOperationException("Settings write response was empty.");

            return JsonSerializer.Serialize(new
            {
                resourceType = "job",
                agentId = targetAgentId,
                job = ToJobDocumentEntry(saved),
                operation = normalizedOperation
            }, JsonOptionsSource.Web);
        }

        var jobs = arguments.Jobs ?? throw new InvalidOperationException("jobs is required for resourceType 'job'.");
        var savedJobs = new List<SettingsJobRecord>(jobs.Count);
        foreach (var job in jobs)
        {
            var jobId = RequireField(job.JobId, "jobId");
            using var response = await client.PutAsJsonAsync(
                $"{runtimeJobsUrl}/{Uri.EscapeDataString(jobId)}",
                ToSettingsJobUpsert(job, actingUserId),
                JsonOptionsSource.Web,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
                throw new InvalidOperationException($"Settings write failed: {details}");
            }

            savedJobs.Add(await response.Content.ReadFromJsonAsync<SettingsJobRecord>(JsonOptionsSource.Web, cancellationToken)
                ?? throw new InvalidOperationException("Settings write response was empty."));
        }

        return JsonSerializer.Serialize(new
        {
            resourceType = "job",
            agentId = targetAgentId,
            jobs = savedJobs.Select(ToJobDocumentEntry).ToArray(),
            updatedAt = savedJobs.Count == 0 ? DateTimeOffset.UtcNow : savedJobs.Max(job => job.UpdatedAt),
            operation = "upsert"
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> WriteSkillAsync(
        string agentId, string? userId, AgentRuntimeConfig agentConfig, SettingsWriteRequest arguments, HttpClient client, IConfiguration config, ILogger logger, CancellationToken cancellationToken)
    {
        var targetAgentId = ResolveTargetAgentId(agentId, agentConfig, arguments.AgentId);
        var name = RequireField(arguments.Name, "name");
        var operation = NormalizeOperation(arguments.Operation);
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";

        var actingUserId = RequireField(userId, "userId");
        var runtimeSkillsUrl = $"{settingsBaseUrl.TrimEnd('/')}/api/settings/runtime/users/{Uri.EscapeDataString(actingUserId)}/agents/{Uri.EscapeDataString(targetAgentId)}/skills";

        if (string.Equals(operation, "delete", StringComparison.Ordinal))
        {
            using var deleteResponse = await client.DeleteAsync(
                $"{runtimeSkillsUrl}/{Uri.EscapeDataString(name)}",
                cancellationToken);
            if (!deleteResponse.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(deleteResponse, cancellationToken);
                throw new InvalidOperationException($"Settings write failed: {details}");
            }

            return JsonSerializer.Serialize(new
            {
                resourceType = "skill",
                name,
                deleted = true
            }, JsonOptionsSource.Web);
        }

        var existing = string.Equals(operation, "create", StringComparison.Ordinal)
            ? null
            : await TryReadExistingSkillAsync(name, client, settingsBaseUrl, cancellationToken);
        var description = !string.IsNullOrWhiteSpace(arguments.Description)
            ? arguments.Description.Trim()
            : RequireField(existing?.Description, "description");
        var markdown = !string.IsNullOrWhiteSpace(arguments.Markdown)
            ? arguments.Markdown
            : RequireField(existing?.Markdown, "markdown");
        var ownerUserId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();
        HttpResponseMessage response;
        if (string.Equals(operation, "create", StringComparison.Ordinal))
        {
            response = await client.PostAsJsonAsync(
                runtimeSkillsUrl,
                new SkillCreate(
                    name,
                    description,
                    markdown,
                    OwnerUserId: ownerUserId,
                    Availability: arguments.Availability ?? SkillAvailability.User,
                    Editability: arguments.Editability ?? SkillEditability.User,
                    AgentAllowance: arguments.AgentAllowance ?? SkillAgentAllowance.AlwaysAllowed,
                    SkillType: arguments.SkillType ?? SkillType.AgentSkill),
                JsonOptionsSource.Web,
                cancellationToken);
        }
        else
        {
            response = await client.PutAsJsonAsync(
                $"{runtimeSkillsUrl}/{Uri.EscapeDataString(name)}",
                new SkillUpsert(
                    description,
                    markdown,
                    // Only claim ownership when the upsert creates the skill; Settings keeps the
                    // existing owner when OwnerUserId is null, so updates never transfer ownership.
                    OwnerUserId: existing is null ? ownerUserId : null,
                    Availability: arguments.Availability,
                    Editability: arguments.Editability,
                    AgentAllowance: arguments.AgentAllowance,
                    SkillType: arguments.SkillType),
                JsonOptionsSource.Web,
                cancellationToken);
        }

        using var responseScope = response;
        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                logger.LogWarning("Settings rejected skill {SkillName}: {Details}", name, details);
                throw new ToolUsageException(
                    "settings_skill_validation_failed",
                    ToolExecutionFailureKind.InvalidArguments,
                    "The skill settings were rejected because one or more fields are invalid.",
                    recoveryHint: "Retry with only the declared skill fields: name, operation, description, markdown, skillType, availability, editability, and agentAllowance. Do not send shortName or synonyms.");
            }
            throw new InvalidOperationException($"Settings write failed: {details}");
        }

        var result = await response.Content.ReadFromJsonAsync<SkillRecord>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings write response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "skill",
            skill = result,
            operation
        }, JsonOptionsSource.Web);
    }

    public static async Task<string> WriteToolDefinitionAsync(
        SettingsWriteRequest arguments, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var name = RequireField(arguments.Name, "name");
        var operation = NormalizeOperation(arguments.Operation);
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";

        if (string.Equals(operation, "delete", StringComparison.Ordinal))
        {
            using var deleteResponse = await client.DeleteAsync(
                $"{settingsBaseUrl.TrimEnd('/')}/api/settings/tools/{Uri.EscapeDataString(name)}",
                cancellationToken);
            if (!deleteResponse.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(deleteResponse, cancellationToken);
                throw new InvalidOperationException($"Settings write failed: {details}");
            }

            return JsonSerializer.Serialize(new
            {
                resourceType = "tool_definition",
                name,
                deleted = true
            }, JsonOptionsSource.Web);
        }

        var definition = arguments.Definition ?? throw new InvalidOperationException("definition is required for resourceType 'tool_definition'.");
        HttpResponseMessage response;
        if (string.Equals(operation, "create", StringComparison.Ordinal))
        {
            response = await client.PostAsJsonAsync(
                $"{settingsBaseUrl.TrimEnd('/')}/api/settings/tools",
                new ToolCreate(definition),
                JsonOptionsSource.Web,
                cancellationToken);
        }
        else
        {
            response = await client.PutAsJsonAsync(
                $"{settingsBaseUrl.TrimEnd('/')}/api/settings/tools/{Uri.EscapeDataString(name)}",
                new ToolUpsert(definition),
                JsonOptionsSource.Web,
                cancellationToken);
        }

        using var responseScope = response;
        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings write failed: {details}");
        }

        var result = await response.Content.ReadFromJsonAsync<ToolRecord>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings write response was empty.");

        return JsonSerializer.Serialize(new
        {
            resourceType = "tool_definition",
            name = result.Name,
            definition = result.Definition,
            updatedAt = result.UpdatedAt,
            operation
        }, JsonOptionsSource.Web);
    }

    // -------- Shared helpers (kept as private statics; the policy class doesn't need them) --------

    private static string BuildRuntimeJobsUrl(IConfiguration config, string userId, string agentId)
    {
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094";
        return $"{settingsBaseUrl.TrimEnd('/')}/api/settings/runtime/users/{Uri.EscapeDataString(userId)}/agents/{Uri.EscapeDataString(agentId)}/jobs";
    }

    private static SettingsJobUpsert ToSettingsJobUpsert(AgentJobDocumentEntry job, string actingUserId)
        => new(
            job.Name,
            job.Description,
            job.Schedule,
            job.Message,
            job.Enabled,
            job.TimeZone,
            actingUserId,
            job.ExecutionMode,
            job.DelegationTemplateId);

    private static AgentJobDocumentEntry ToJobDocumentEntry(SettingsJobRecord job)
        => new(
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

    private static string ResolveTargetAgentId(string sourceAgentId, AgentRuntimeConfig agentConfig, string? requestedAgentId)
    {
        var targetAgentId = string.IsNullOrWhiteSpace(requestedAgentId) ? sourceAgentId : requestedAgentId.Trim();
        if (!string.Equals(targetAgentId, sourceAgentId, StringComparison.OrdinalIgnoreCase))
        {
            DelegationToolHelpers.EnsureDelegationAllowed(sourceAgentId, targetAgentId, agentConfig);
        }

        return targetAgentId;
    }

    private static bool IsWildcard(string value)
        => string.Equals(value.Trim(), "*", StringComparison.Ordinal);

    private static string NormalizeOperation(string? operation)
        => string.IsNullOrWhiteSpace(operation) ? "upsert" : operation.Trim().ToLowerInvariant();

    private static string RequireJobUserContext(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ToolTerminalException(
                "settings_job_user_context_required",
                ToolExecutionFailureKind.AuthenticationRequired,
                "Job settings tool calls require an authenticated user context.");
        }

        return userId.Trim();
    }

    private static string RequireField(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{fieldName} is required.");
        }
        return value.Trim();
    }

    private static string RequireContent(SettingsWriteRequest arguments)
    {
        if (!string.IsNullOrWhiteSpace(arguments.Content))
        {
            return arguments.Content;
        }
        if (!string.IsNullOrWhiteSpace(arguments.Memory))
        {
            return arguments.Memory;
        }
        if (!string.IsNullOrWhiteSpace(arguments.Markdown))
        {
            return arguments.Markdown;
        }
        throw new InvalidOperationException("content is required.");
    }

    private static async Task<SkillRecord?> FindSettingsSkillAsync(HttpClient client, IConfiguration config, string? name, CancellationToken cancellationToken)
    {
        var settingsBaseUrl = config["OpenParrot:SettingsBaseUrl"];
        if (string.IsNullOrWhiteSpace(settingsBaseUrl))
        {
            return null;
        }

        using var response = await client.GetAsync($"{settingsBaseUrl.TrimEnd('/')}/api/settings/skills", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var skills = await response.Content.ReadFromJsonAsync<IReadOnlyList<SkillRecord>>(JsonOptionsSource.Web, cancellationToken) ?? [];
        return skills.FirstOrDefault(skill => string.IsNullOrWhiteSpace(name) || string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureSettingsSkillCanBeRead(string agentId, string? userId, AgentRuntimeConfig agentConfig, SkillRecord skill)
    {
        if (!string.IsNullOrWhiteSpace(userId)
            && !string.IsNullOrWhiteSpace(skill.OwnerUserId)
            && string.Equals(skill.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return;
        }

        if (skill.Availability != SkillAvailability.Global && !string.IsNullOrWhiteSpace(skill.OwnerUserId))
        {
            throw new InvalidOperationException($"Skill '{skill.Name}' is not available to this user.");
        }

        if (!string.IsNullOrWhiteSpace(skill.OwnerAgentId) && !string.Equals(skill.OwnerAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Skill '{skill.Name}' is not available to agent '{agentId}'.");
        }

        if (skill.AgentAllowance == SkillAgentAllowance.AllowanceRequired
            && !agentConfig.SkillAllowlist.Contains(skill.Name, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Skill '{skill.Name}' is not allowed for agent '{agentId}'.");
        }
    }

    private static bool SettingsSkillCanBeRead(string agentId, string? userId, AgentRuntimeConfig agentConfig, SkillRecord skill)
    {
        if (!string.IsNullOrWhiteSpace(userId)
            && !string.IsNullOrWhiteSpace(skill.OwnerUserId)
            && string.Equals(skill.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return true;
        }

        if (skill.Availability != SkillAvailability.Global && !string.IsNullOrWhiteSpace(skill.OwnerUserId))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(skill.OwnerAgentId) && !string.Equals(skill.OwnerAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return skill.AgentAllowance == SkillAgentAllowance.AlwaysAllowed
            || agentConfig.SkillAllowlist.Contains(skill.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<SkillRecord?> TryReadExistingSkillAsync(string name, HttpClient client, string settingsBaseUrl, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            $"{settingsBaseUrl.TrimEnd('/')}/api/settings/skills/{Uri.EscapeDataString(name)}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Settings read failed: {details}");
        }

        return await response.Content.ReadFromJsonAsync<SkillRecord>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Settings read response was empty.");
    }
}
