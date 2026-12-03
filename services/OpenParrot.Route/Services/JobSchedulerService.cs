using Cronos;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Shared.Security;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Jobs;

namespace OpenParrot.Route.Services;

public sealed class JobSchedulerService(
    IServiceScopeFactory scopeFactory,
    IConfiguration config,
    IHttpClientFactory? httpClientFactory,
    IJobRegistry jobRegistry,
    ILogger<JobSchedulerService> logger) : BackgroundService
{
    public JobSchedulerService(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        IJobRegistry jobRegistry,
        ILogger<JobSchedulerService> logger)
        : this(scopeFactory, config, null, jobRegistry, logger)
    {
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollInterval = ResolvePollInterval();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EvaluateDueJobsAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Scheduled job evaluation failed.");
            }

            try
            {
                await Task.Delay(pollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task EvaluateDueJobsAsync(CancellationToken cancellationToken)
    {
        var snapshot = jobRegistry.GetSnapshot();
        if (snapshot.JobsByAgent.Count == 0)
        {
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
        var stateStore = scope.ServiceProvider.GetRequiredService<ScheduledJobStateStore>();
        var states = await stateStore.GetStatesAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var fallbackLookback = ResolvePollInterval();
        var deliveryAvailabilityByAgentAndUser = new Dictionary<(string AgentId, string UserId), bool>();

        foreach (var (agentId, jobs) in snapshot.JobsByAgent)
        {
            foreach (var job in jobs.Where(job => job.Enabled))
            {
                CronExpression cron;
                try
                {
                    cron = CronExpression.Parse(job.Schedule, CronFormat.Standard);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Skipping scheduled job {AgentId}/{JobId} because the cron expression is invalid.", agentId, job.JobId);
                    continue;
                }

                states.TryGetValue((agentId, job.JobId), out var state);
                var windowStart = (state?.LastScheduledAt ?? now - fallbackLookback).UtcDateTime;
                IReadOnlyList<DateTimeOffset> occurrences;
                try
                {
                    occurrences = JobScheduleTimeZone.GetOccurrences(
                        cron,
                        job.TimeZone,
                        new DateTimeOffset(DateTime.SpecifyKind(windowStart, DateTimeKind.Utc)),
                        now);
                }
                catch (ArgumentException ex)
                {
                    logger.LogWarning(ex, "Skipping scheduled job {AgentId}/{JobId} because the time zone is invalid.", agentId, job.JobId);
                    continue;
                }

                foreach (var occurrence in occurrences)
                {
                    if (state?.LastScheduledAt is { } lastScheduledAt && occurrence <= lastScheduledAt)
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(job.CreatorUserId))
                    {
                        logger.LogWarning("Skipping scheduled job {AgentId}/{JobId} because no creator user is recorded.", agentId, job.JobId);
                        await stateStore.UpsertAsync(agentId, job.JobId, occurrence, null, cancellationToken);
                        await EmitJobNotificationAsync(job, "warning", "Job skipped", $"{job.Name} could not run because no creator user is recorded.", cancellationToken);
                        continue;
                    }

                    var deliveryKey = (agentId, job.CreatorUserId);
                    if (!deliveryAvailabilityByAgentAndUser.TryGetValue(deliveryKey, out var hasDeliveryTargets))
                    {
                        hasDeliveryTargets = HasScheduledDeliveryTargets(agentId, job.CreatorUserId);
                        deliveryAvailabilityByAgentAndUser[deliveryKey] = hasDeliveryTargets;
                    }

                    if (!hasDeliveryTargets)
                    {
                        logger.LogWarning("Skipping scheduled job {AgentId}/{JobId} because creator user {CreatorUserId} has no connected delivery channels.", agentId, job.JobId, job.CreatorUserId);
                        await stateStore.UpsertAsync(agentId, job.JobId, occurrence, null, cancellationToken);
                        await EmitJobNotificationAsync(job, "warning", "Job skipped", $"{job.Name} could not run because no delivery channel is connected.", cancellationToken);
                        continue;
                    }

                    if (job.ExecutionMode == JobExecutionMode.DelegationTemplate)
                    {
                        await StartDelegationTemplateJobAsync(scope.ServiceProvider, job, occurrence, cancellationToken);
                    }
                    else
                    {
                        try
                        {
                            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
                            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                            await queue.EnqueueAsync(new AgentRequest(
                                AgentId: agentId,
                                UserId: job.CreatorUserId,
                                Message: job.Message,
                                Channel: ChannelKind.Schedule,
                                RequestedAt: occurrence,
                                JobId: job.JobId), cancellationToken);
                            await stateStore.UpsertAsync(agentId, job.JobId, occurrence, DateTimeOffset.UtcNow, cancellationToken);
                            await transaction.CommitAsync(cancellationToken);
                            continue;
                        }
                        catch (UsageLimitExceededException)
                        {
                            logger.LogInformation(
                                "Skipping scheduled job {AgentId}/{JobId} for user {UserId} because the usage limit was reached.",
                                agentId,
                                job.JobId,
                                job.CreatorUserId);
                            await stateStore.UpsertAsync(agentId, job.JobId, occurrence, null, cancellationToken);
                            await EmitJobNotificationAsync(
                                job,
                                "warning",
                                "Job skipped",
                                $"{job.Name} could not run because your monthly usage limit has been reached.",
                                cancellationToken);
                            continue;
                        }
                    }

                    await stateStore.UpsertAsync(agentId, job.JobId, occurrence, DateTimeOffset.UtcNow, cancellationToken);
                }
            }
        }
    }

    private async Task StartDelegationTemplateJobAsync(IServiceProvider services, AgentJobDefinition job, DateTimeOffset occurrence, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(job.DelegationTemplateId))
        {
            logger.LogWarning("Skipping delegated scheduled job {AgentId}/{JobId} because no delegation template is configured.", job.AgentId, job.JobId);
            await EmitJobNotificationAsync(job, "error", "Workflow job skipped", $"{job.Name} could not run because no workflow template is configured.", cancellationToken);
            return;
        }

        var templateStore = services.GetRequiredService<IDelegationPlanTemplateStore>();
        var template = await templateStore.GetAsync(job.DelegationTemplateId, cancellationToken);
        if (template is null)
        {
            logger.LogWarning("Skipping delegated scheduled job {AgentId}/{JobId} because workflow template {TemplateId} was not found.", job.AgentId, job.JobId, job.DelegationTemplateId);
            await EmitJobNotificationAsync(job, "error", "Workflow job skipped", $"{job.Name} could not run because workflow template {job.DelegationTemplateId} was not found.", cancellationToken);
            return;
        }

        try
        {
            var runner = services.GetRequiredService<WorkflowTemplateRunner>();
            var plan = await runner.RunAsync(template, job.CreatorUserId!, job.AgentId, ChannelKind.Schedule, job.Message, job.JobId, job.JobId, null, cancellationToken);
            await EmitJobNotificationAsync(job, "info", "Workflow job started", $"{job.Name} started workflow {template.Name}.", cancellationToken, plan.PlanId, template.TemplateId);
            logger.LogInformation("Started workflow template {TemplateId} as plan {PlanId} for scheduled job {AgentId}/{JobId}.", template.TemplateId, plan.PlanId, job.AgentId, job.JobId);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Skipping delegated scheduled job {AgentId}/{JobId} because workflow template {TemplateId} is no longer eligible.", job.AgentId, job.JobId, job.DelegationTemplateId);
            await EmitJobNotificationAsync(job, "error", "Workflow job skipped", $"{job.Name} could not run: {ex.Message}", cancellationToken);
        }
    }

    private async Task EmitJobNotificationAsync(AgentJobDefinition job, string severity, string title, string message, CancellationToken cancellationToken, string? planId = null, string? templateId = null)
    {
        if (string.IsNullOrWhiteSpace(job.CreatorUserId))
        {
            return;
        }

        if (httpClientFactory is null)
        {
            return;
        }

        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
            using var response = await client.PostAsJsonAsync(
                $"{sessionBaseUrl}/api/notifications",
                new UserNotificationCreate(
                    UserId: job.CreatorUserId,
                    Source: job.ExecutionMode == JobExecutionMode.DelegationTemplate ? "workflow" : "jobs",
                    Severity: severity,
                    Title: title,
                    Message: message,
                    AgentId: job.AgentId,
                    JobId: job.JobId,
                    PlanId: planId,
                    TemplateId: templateId ?? job.DelegationTemplateId),
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Notification emission for scheduled job {AgentId}/{JobId} returned HTTP {StatusCode}.", job.AgentId, job.JobId, (int)response.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to emit notification for scheduled job {AgentId}/{JobId}.", job.AgentId, job.JobId);
        }
    }

    private TimeSpan ResolvePollInterval()
    {
        var configured = config["OpenParrot:Jobs:Scheduler:PollIntervalSeconds"];
        return int.TryParse(configured, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(30);
    }

    private static bool HasScheduledDeliveryTargets(string agentId, string creatorUserId)
    {
        if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(creatorUserId))
        {
            return false;
        }

        // Scheduled jobs are always mirrored into the creator's app channel.
        return true;
    }
}
