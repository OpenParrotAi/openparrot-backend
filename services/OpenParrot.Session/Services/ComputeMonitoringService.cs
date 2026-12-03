using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed class ComputeMonitoringService(
    SessionDbContext db,
    MonitoringSettingsClient settingsClient,
    TimeProvider timeProvider,
    SessionPolicyOptions policy)
{
    private TimeSpan Retention => TimeSpan.FromHours(policy.MonitoringHours);

    public async Task<MonitoringIngestResult> IngestAsync(MonitoringSampleBatchSubmission submission, CancellationToken cancellationToken)
    {
        ValidateSubmission(submission);
        var existing = await db.MonitoringSampleBatches.AsNoTracking()
            .SingleOrDefaultAsync(x => x.BatchId == submission.BatchId, cancellationToken);
        if (existing is not null)
            return new MonitoringIngestResult(existing.BatchId, false, existing.CollectedAt);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var batch = new MonitoringSampleBatchEntity
        {
            BatchId = submission.BatchId.Trim(),
            DeploymentId = submission.DeploymentId.Trim(),
            CollectorId = submission.CollectorId.Trim(),
            CollectedAt = submission.CollectedAt == default ? timeProvider.GetUtcNow() : submission.CollectedAt.ToUniversalTime(),
            LogicalCpuCount = Math.Max(1, submission.LogicalCpuCount),
            HostMemoryTotalBytes = submission.HostMemoryTotalBytes,
            SettingsUpdatedAt = submission.SettingsUpdatedAt
        };
        db.MonitoringSampleBatches.Add(batch);
        await db.SaveChangesAsync(cancellationToken);

        db.MonitoringServiceSamples.AddRange(submission.Services.Select(item => new MonitoringServiceSampleEntity
        {
            BatchId = batch.Id,
            ServiceKey = item.ServiceKey.Trim(), InstanceId = item.InstanceId.Trim(), ContainerId = Normalize(item.ContainerId),
            State = item.State.Trim(), Health = Normalize(item.Health), CpuPercent = Finite(item.CpuPercent), CpuCores = Finite(item.CpuCores),
            MemoryUsedBytes = item.MemoryUsedBytes, MemoryLimitBytes = item.MemoryLimitBytes, MemoryPercent = Finite(item.MemoryPercent), Pids = item.Pids,
            NetworkReceiveBytesPerSecond = NonNegative(item.NetworkReceiveBytesPerSecond), NetworkTransmitBytesPerSecond = NonNegative(item.NetworkTransmitBytesPerSecond),
            BlockReadBytesPerSecond = NonNegative(item.BlockReadBytesPerSecond), BlockWriteBytesPerSecond = NonNegative(item.BlockWriteBytesPerSecond),
            NetworkReceiveBytes = item.NetworkReceiveBytes, NetworkTransmitBytes = item.NetworkTransmitBytes,
            BlockReadBytes = item.BlockReadBytes, BlockWriteBytes = item.BlockWriteBytes,
            RestartCount = Math.Max(0, item.RestartCount), StartedAt = item.StartedAt, Error = Truncate(Normalize(item.Error), 1000)
        }));
        db.MonitoringFilesystemSamples.AddRange(submission.Filesystems.Select(item => new MonitoringFilesystemSampleEntity
        {
            BatchId = batch.Id, FilesystemKey = item.FilesystemKey.Trim(), DisplayName = item.DisplayName.Trim(),
            TotalBytes = item.TotalBytes, AvailableBytes = item.AvailableBytes, UsedBytes = item.UsedBytes,
            UsedPercent = Finite(item.UsedPercent), Error = Truncate(Normalize(item.Error), 1000)
        }));
        await db.SaveChangesAsync(cancellationToken);

        var settings = await settingsClient.GetAsync(cancellationToken);
        if (settings.Enabled)
            await EvaluateAlertsAsync(batch, settings, cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new MonitoringIngestResult(batch.BatchId, true, batch.CollectedAt);
    }

    public async Task<ComputeOverview> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var settings = await settingsClient.GetAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var batch = await db.MonitoringSampleBatches.AsNoTracking()
            .Where(x => x.CollectedAt >= now - Retention && x.CollectedAt <= now)
            .OrderByDescending(x => x.CollectedAt).FirstOrDefaultAsync(cancellationToken);
        if (batch is null)
            return new ComputeOverview(null, true, settings.CollectionIntervalSeconds, null, [], [], 0, await ActiveAlertCountAsync(cancellationToken));

        var services = await db.MonitoringServiceSamples.AsNoTracking().Where(x => x.BatchId == batch.Id).OrderBy(x => x.ServiceKey).ThenBy(x => x.InstanceId).ToListAsync(cancellationToken);
        var filesystems = await db.MonitoringFilesystemSamples.AsNoTracking().Where(x => x.BatchId == batch.Id).OrderBy(x => x.FilesystemKey).ToListAsync(cancellationToken);
        var memoryUsed = services.Sum(x => x.MemoryUsedBytes ?? 0L);
        var stackCpuCores = services.Sum(x => x.CpuCores ?? 0d);
        var stack = new ComputeStackSnapshot(
            batch.LogicalCpuCount <= 0 ? 0 : stackCpuCores / batch.LogicalCpuCount * 100d,
            stackCpuCores,
            memoryUsed,
            batch.HostMemoryTotalBytes,
            batch.HostMemoryTotalBytes is > 0 ? memoryUsed * 100d / batch.HostMemoryTotalBytes.Value : null,
            services.Sum(x => x.NetworkReceiveBytesPerSecond ?? 0d), services.Sum(x => x.NetworkTransmitBytesPerSecond ?? 0d),
            services.Sum(x => x.BlockReadBytesPerSecond ?? 0d), services.Sum(x => x.BlockWriteBytesPerSecond ?? 0d));
        var activeRuns = await db.Runs.AsNoTracking().CountAsync(x => x.CreatedAt <= now && (x.CompletedAt == null || x.CompletedAt >= now), cancellationToken);
        return new ComputeOverview(
            batch.CollectedAt,
            now - batch.CollectedAt > TimeSpan.FromSeconds(settings.CollectionIntervalSeconds * 3),
            settings.CollectionIntervalSeconds,
            stack,
            services.Select(x => ToServiceSnapshot(x, batch.CollectedAt)).ToArray(),
            filesystems.Select(x => ToFilesystemSnapshot(x, batch.CollectedAt)).ToArray(),
            activeRuns,
            await ActiveAlertCountAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<ComputeTimeseriesPoint>> GetTimeseriesAsync(DateTimeOffset rangeFrom, DateTimeOffset rangeTo, string? serviceKey, CancellationToken cancellationToken)
    {
        (rangeFrom, rangeTo) = ClampRange(rangeFrom, rangeTo);
        var raw = rangeTo - rangeFrom <= TimeSpan.FromHours(6);
        var bucket = rangeTo - rangeFrom <= TimeSpan.FromHours(24) ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(10);
        var query = from batch in db.MonitoringSampleBatches.AsNoTracking()
                    join sample in db.MonitoringServiceSamples.AsNoTracking() on batch.Id equals sample.BatchId
                    where batch.CollectedAt >= rangeFrom && batch.CollectedAt <= rangeTo
                    select new { batch.CollectedAt, Sample = sample };
        if (!string.IsNullOrWhiteSpace(serviceKey)) query = query.Where(x => x.Sample.ServiceKey == serviceKey);
        var serviceRows = await query.ToListAsync(cancellationToken);
        var points = serviceRows.GroupBy(x => new { Bucket = raw ? x.CollectedAt : Truncate(x.CollectedAt, bucket), x.Sample.ServiceKey })
            .Select(g => new ComputeTimeseriesPoint(
                g.Key.Bucket, "service", g.Key.ServiceKey,
                Average(g.Select(x => x.Sample.CpuPercent)), Maximum(g.Select(x => x.Sample.CpuPercent)),
                Average(g.Select(x => x.Sample.MemoryPercent)), Maximum(g.Select(x => x.Sample.MemoryPercent)),
                null, null,
                Average(g.Select(x => x.Sample.NetworkReceiveBytesPerSecond)), Average(g.Select(x => x.Sample.NetworkTransmitBytesPerSecond)),
                Average(g.Select(x => x.Sample.BlockReadBytesPerSecond)), Average(g.Select(x => x.Sample.BlockWriteBytesPerSecond)), g.Count()))
            .ToList();

        if (string.IsNullOrWhiteSpace(serviceKey))
        {
            var filesystemRows = await (from batch in db.MonitoringSampleBatches.AsNoTracking()
                                        join sample in db.MonitoringFilesystemSamples.AsNoTracking() on batch.Id equals sample.BatchId
                                        where batch.CollectedAt >= rangeFrom && batch.CollectedAt <= rangeTo
                                        select new { batch.CollectedAt, Sample = sample }).ToListAsync(cancellationToken);
            points.AddRange(filesystemRows.GroupBy(x => new { Bucket = raw ? x.CollectedAt : Truncate(x.CollectedAt, bucket), x.Sample.FilesystemKey })
                .Select(g => new ComputeTimeseriesPoint(g.Key.Bucket, "filesystem", g.Key.FilesystemKey, null, null, null, null,
                    Average(g.Select(x => x.Sample.UsedPercent)), Maximum(g.Select(x => x.Sample.UsedPercent)), null, null, null, null, g.Count())));
        }
        return points.OrderBy(x => x.Bucket).ThenBy(x => x.TargetKind).ThenBy(x => x.TargetId).ToArray();
    }

    public async Task<CursorPage<ComputeActivityInterval>> GetActivityPageAsync(
        DateTimeOffset from, DateTimeOffset to, string? userId, string? agentId, string? channel, string? runId,
        int limit, string? cursor, CancellationToken cancellationToken)
    {
        (from, to) = ClampRange(from, to);
        var query = db.Runs.AsNoTracking().Where(x => x.CreatedAt <= to && (x.CompletedAt == null || x.CompletedAt >= from));
        if (!string.IsNullOrWhiteSpace(userId)) query = query.Where(x => x.UserId == userId);
        if (!string.IsNullOrWhiteSpace(agentId)) query = query.Where(x => x.AgentId == agentId);
        if (!string.IsNullOrWhiteSpace(runId)) query = query.Where(x => x.RunId == runId);
        if (!string.IsNullOrWhiteSpace(channel) && Enum.TryParse<ChannelKind>(channel, true, out var parsedChannel)) query = query.Where(x => x.Channel == (int)parsedChannel);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecode(cursor, out var decoded))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            query = query.Where(x => x.CreatedAt < decoded.Timestamp || (x.CreatedAt == decoded.Timestamp && x.Id < decoded.Id));
        }

        var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = hasMore && rows.Count > 0 ? OpaqueSessionCursor.Encode(rows[^1].CreatedAt, rows[^1].Id) : null;
        return new CursorPage<ComputeActivityInterval>(rows
            .Select(x => new ComputeActivityInterval(x.RunId, x.UserId, x.AgentId, (ChannelKind)x.Channel, (RunStatus)x.Status, x.StartedAt ?? x.CreatedAt, x.CompletedAt, x.CorrelationId, x.JobId))
            .ToArray(), nextCursor);
    }

    public async Task<IReadOnlyList<ComputeActivityInterval>> GetActivityAsync(
        DateTimeOffset from, DateTimeOffset to, string? userId, string? agentId, string? channel, string? runId,
        int limit, CancellationToken cancellationToken) =>
        (await GetActivityPageAsync(from, to, userId, agentId, channel, runId, limit, null, cancellationToken)).Items;

    public async Task<ComputeAlertListResponse> ListAlertsAsync(
        string userId, bool unacknowledgedOnly, int limit, string? cursor, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - Retention;
        var query = from item in db.MonitoringAlertEvents.AsNoTracking()
                    join ack in db.MonitoringAlertAcknowledgements.AsNoTracking().Where(x => x.UserId == userId) on item.EventId equals ack.EventId into acknowledgements
                    from acknowledgement in acknowledgements.DefaultIfEmpty()
                    where item.OccurredAt >= cutoff
                    select new { item, AcknowledgedAt = (DateTimeOffset?)acknowledgement!.AcknowledgedAt };
        if (unacknowledgedOnly) query = query.Where(x => x.AcknowledgedAt == null);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecode(cursor, out var decoded))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            query = query.Where(x => x.item.OccurredAt < decoded.Timestamp || (x.item.OccurredAt == decoded.Timestamp && x.item.Id < decoded.Id));
        }

        var rows = await query.OrderByDescending(x => x.item.OccurredAt).ThenByDescending(x => x.item.Id)
            .Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = hasMore && rows.Count > 0
            ? OpaqueSessionCursor.Encode(rows[^1].item.OccurredAt, rows[^1].item.Id)
            : null;
        var unacknowledged = await (from item in db.MonitoringAlertEvents.AsNoTracking()
                                    join ack in db.MonitoringAlertAcknowledgements.AsNoTracking().Where(x => x.UserId == userId) on item.EventId equals ack.EventId into acknowledgements
                                    from acknowledgement in acknowledgements.DefaultIfEmpty()
                                    where item.OccurredAt >= cutoff && acknowledgement == null
                                    select item).CountAsync(cancellationToken);
        return new ComputeAlertListResponse(rows.Select(x => ToAlertContract(x.item, x.AcknowledgedAt)).ToArray(), unacknowledged, nextCursor);
    }

    public Task<ComputeAlertListResponse> ListAlertsAsync(
        string userId, bool unacknowledgedOnly, int limit, CancellationToken cancellationToken) =>
        ListAlertsAsync(userId, unacknowledgedOnly, limit, null, cancellationToken);

    public async Task<ComputeAlertAcknowledgeResult?> AcknowledgeAlertAsync(string eventId, string userId, CancellationToken cancellationToken)
    {
        if (!await db.MonitoringAlertEvents.AsNoTracking().AnyAsync(x => x.EventId == eventId, cancellationToken)) return null;
        var existing = await db.MonitoringAlertAcknowledgements.SingleOrDefaultAsync(x => x.EventId == eventId && x.UserId == userId, cancellationToken);
        if (existing is null)
        {
            existing = new MonitoringAlertAcknowledgementEntity { EventId = eventId, UserId = userId, AcknowledgedAt = timeProvider.GetUtcNow() };
            db.MonitoringAlertAcknowledgements.Add(existing);
            await db.SaveChangesAsync(cancellationToken);
        }
        return new ComputeAlertAcknowledgeResult(eventId, userId, existing.AcknowledgedAt);
    }

    public async Task<int> CleanupAsync(CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - Retention;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(734823610441)", cancellationToken);
        var batches = await db.MonitoringSampleBatches.Where(x => x.CollectedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
        var inactiveKeys = db.MonitoringAlertStates.Where(x => x.State == 0).Select(x => x.AlertKey);
        var events = await db.MonitoringAlertEvents.Where(x => x.OccurredAt < cutoff && inactiveKeys.Contains(x.AlertKey)).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return batches + events;
    }

    private async Task EvaluateAlertsAsync(MonitoringSampleBatchEntity batch, MonitoringSettingsRecord settings, CancellationToken cancellationToken)
    {
        var services = await db.MonitoringServiceSamples.Where(x => x.BatchId == batch.Id).ToListAsync(cancellationToken);
        foreach (var sample in services)
        {
            settings.ServiceOverrides.TryGetValue(sample.ServiceKey, out var itemOverride);
            if (itemOverride?.Enabled == false) continue;
            var thresholds = settings.Thresholds;
            if ((itemOverride?.CpuEnabled ?? thresholds.CpuEnabled) && sample.CpuPercent.HasValue)
                await EvaluateMetricAsync("service", sample.ServiceKey, "cpu", sample.CpuPercent.Value,
                    itemOverride?.CpuWarningPercent ?? thresholds.CpuWarningPercent, itemOverride?.CpuCriticalPercent ?? thresholds.CpuCriticalPercent, settings, batch.CollectedAt, cancellationToken);
            if ((itemOverride?.MemoryEnabled ?? thresholds.MemoryEnabled) && sample.MemoryPercent.HasValue)
                await EvaluateMetricAsync("service", sample.ServiceKey, "memory", sample.MemoryPercent.Value,
                    itemOverride?.MemoryWarningPercent ?? thresholds.MemoryWarningPercent, itemOverride?.MemoryCriticalPercent ?? thresholds.MemoryCriticalPercent, settings, batch.CollectedAt, cancellationToken);
            if (itemOverride?.HealthEnabled ?? thresholds.HealthEnabled)
            {
                var unhealthy = !string.Equals(sample.State, "running", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(sample.Health, "unhealthy", StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(sample.Error);
                await EvaluateMetricAsync("service", sample.ServiceKey, "health", unhealthy ? 100 : 0, 1, 1, settings, batch.CollectedAt, cancellationToken, forceCritical: true);
            }
            if ((itemOverride?.RestartEnabled ?? thresholds.RestartEnabled) && !string.IsNullOrWhiteSpace(sample.ContainerId))
            {
                var restartCounts = await (from priorBatch in db.MonitoringSampleBatches.AsNoTracking()
                                           join priorSample in db.MonitoringServiceSamples.AsNoTracking() on priorBatch.Id equals priorSample.BatchId
                                           where priorSample.ServiceKey == sample.ServiceKey
                                              && priorSample.ContainerId == sample.ContainerId
                                              && priorBatch.CollectedAt >= batch.CollectedAt.AddMinutes(-settings.RestartWindowMinutes)
                                              && priorBatch.CollectedAt <= batch.CollectedAt
                                           select priorSample.RestartCount).ToListAsync(cancellationToken);
                var restartDelta = restartCounts.Count < 2 ? 0 : restartCounts.Max() - restartCounts.Min();
                await EvaluateMetricAsync("service", sample.ServiceKey, "restarts", restartDelta,
                    settings.RestartCount, settings.RestartCount, settings, batch.CollectedAt, cancellationToken, forceCritical: true);
            }
        }
        if (settings.Thresholds.DiskEnabled)
        {
            foreach (var sample in await db.MonitoringFilesystemSamples.Where(x => x.BatchId == batch.Id && x.UsedPercent != null).ToListAsync(cancellationToken))
                await EvaluateMetricAsync("filesystem", sample.FilesystemKey, "disk", sample.UsedPercent!.Value,
                    settings.Thresholds.DiskWarningPercent, settings.Thresholds.DiskCriticalPercent, settings, batch.CollectedAt, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task CheckCollectorStalenessAsync(CancellationToken cancellationToken)
    {
        var settings = await settingsClient.GetAsync(cancellationToken);
        if (!settings.Enabled) return;
        var now = timeProvider.GetUtcNow();
        var last = await db.MonitoringSampleBatches.AsNoTracking().MaxAsync(x => (DateTimeOffset?)x.CollectedAt, cancellationToken);
        var staleAfterSeconds = settings.CollectionIntervalSeconds * 3d;
        var secondsSinceLastSample = last is null
            ? staleAfterSeconds
            : Math.Max(0d, (now - last.Value).TotalSeconds);
        await EvaluateMetricAsync(
            "deployment",
            "stack",
            "collector",
            secondsSinceLastSample,
            staleAfterSeconds,
            staleAfterSeconds,
            settings,
            now,
            cancellationToken,
            forceCritical: true,
            breachSampleCountOverride: last is null ? null : 1);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task EvaluateMetricAsync(string targetKind, string targetId, string metric, double value, double warning, double critical,
        MonitoringSettingsRecord settings, DateTimeOffset observedAt, CancellationToken cancellationToken, bool forceCritical = false,
        int? breachSampleCountOverride = null)
    {
        var key = $"{targetKind}:{targetId}:{metric}";
        var state = await db.MonitoringAlertStates.SingleOrDefaultAsync(x => x.AlertKey == key, cancellationToken)
            ?? new MonitoringAlertStateEntity { AlertKey = key, TargetKind = targetKind, TargetId = targetId, Metric = metric, UpdatedAt = observedAt };
        if (db.Entry(state).State == EntityState.Detached) db.MonitoringAlertStates.Add(state);
        var desired = forceCritical ? (value >= warning ? 2 : 0) : value >= critical ? 2 : value >= warning ? 1 : 0;
        if (desired > state.State)
        {
            state.BreachCount++;
            state.RecoveryCount = 0;
            if (state.BreachCount >= (breachSampleCountOverride ?? settings.BreachSampleCount))
            {
                if (state.State != 0 || state.LastEventAt is null || observedAt - state.LastEventAt >= TimeSpan.FromMinutes(settings.NotificationCooldownMinutes))
                {
                    var previous = state.State;
                    state.State = desired;
                    state.ActiveSince ??= observedAt;
                    AddAlertEvent(state, desired == 2 ? ComputeAlertSeverity.Critical : ComputeAlertSeverity.Warning,
                        previous == 0 ? ComputeAlertTransition.Opened : ComputeAlertTransition.Escalated,
                        value, desired == 2 ? critical : warning, observedAt);
                    state.LastEventAt = observedAt;
                }
                state.BreachCount = 0;
            }
        }
        else if (desired < state.State)
        {
            var recoveryThreshold = forceCritical
                ? warning
                : state.State == 2 ? critical - settings.HysteresisPercentagePoints : warning - settings.HysteresisPercentagePoints;
            if (value < recoveryThreshold)
            {
                state.RecoveryCount++;
                state.BreachCount = 0;
                if (state.RecoveryCount >= settings.RecoverySampleCount)
                {
                    var next = state.State == 2 && value >= warning - settings.HysteresisPercentagePoints ? 1 : 0;
                    state.State = next;
                    state.RecoveryCount = 0;
                    if (next == 0)
                    {
                        AddAlertEvent(state, ComputeAlertSeverity.Recovered, ComputeAlertTransition.Recovered, value, warning, observedAt);
                        state.ActiveSince = null;
                        state.LastEventAt = observedAt;
                    }
                }
            }
            else state.RecoveryCount = 0;
        }
        else
        {
            state.BreachCount = 0;
            state.RecoveryCount = 0;
        }
        state.LastValue = value;
        state.LastThreshold = state.State == 2 ? critical : warning;
        state.UpdatedAt = observedAt;
    }

    private void AddAlertEvent(MonitoringAlertStateEntity state, ComputeAlertSeverity severity, ComputeAlertTransition transition,
        double value, double threshold, DateTimeOffset occurredAt)
    {
        if (state.Metric == "collector")
        {
            var recovered = transition == ComputeAlertTransition.Recovered;
            db.MonitoringAlertEvents.Add(new MonitoringAlertEventEntity
            {
                EventId = Guid.NewGuid().ToString("N"), AlertKey = state.AlertKey, TargetKind = state.TargetKind, TargetId = state.TargetId,
                Metric = state.Metric, Severity = (int)severity, Transition = (int)transition, Value = value, Threshold = threshold,
                Title = recovered ? "Stack collector recovered" : "Stack collector is stale",
                Message = recovered
                    ? $"Compute samples resumed; the latest sample is {value:0} seconds old."
                    : $"No compute sample was received for {value:0} seconds (stale after {threshold:0} seconds).",
                OccurredAt = occurredAt
            });
            return;
        }

        var label = state.Metric switch { "cpu" => "CPU", "memory" => "Memory", "disk" => "Disk", "health" => "Health", "restarts" => "Restart loop", "collector" => "Collector stale", _ => state.Metric };
        var title = transition == ComputeAlertTransition.Recovered ? $"{state.TargetId} {label} recovered" : $"{state.TargetId} {label} alert";
        var message = transition == ComputeAlertTransition.Recovered
            ? $"{label} recovered at {value:0.##}."
            : $"{label} reached {value:0.##} (threshold {threshold:0.##}).";
        db.MonitoringAlertEvents.Add(new MonitoringAlertEventEntity
        {
            EventId = Guid.NewGuid().ToString("N"), AlertKey = state.AlertKey, TargetKind = state.TargetKind, TargetId = state.TargetId,
            Metric = state.Metric, Severity = (int)severity, Transition = (int)transition, Value = value, Threshold = threshold,
            Title = title, Message = message, OccurredAt = occurredAt
        });
    }

    private Task<int> ActiveAlertCountAsync(CancellationToken cancellationToken)
        => db.MonitoringAlertStates.AsNoTracking().CountAsync(x => x.State > 0, cancellationToken);

    private (DateTimeOffset From, DateTimeOffset To) ClampRange(DateTimeOffset from, DateTimeOffset to)
    {
        var now = timeProvider.GetUtcNow();
        var upper = to == default || to > now ? now : to.ToUniversalTime();
        var lower = from == default ? upper - Retention : from.ToUniversalTime();
        if (lower < now - Retention) lower = now - Retention;
        if (lower > upper) lower = upper;
        return (lower, upper);
    }

    private static ComputeServiceSnapshot ToServiceSnapshot(MonitoringServiceSampleEntity x, DateTimeOffset at) => new(
        x.ServiceKey, x.InstanceId, x.ContainerId, x.State, x.Health, x.CpuPercent, x.CpuCores, x.MemoryUsedBytes, x.MemoryLimitBytes,
        x.MemoryPercent, x.Pids, x.NetworkReceiveBytesPerSecond, x.NetworkTransmitBytesPerSecond, x.BlockReadBytesPerSecond,
        x.BlockWriteBytesPerSecond, x.RestartCount, x.StartedAt, at, x.Error);
    private static ComputeFilesystemSnapshot ToFilesystemSnapshot(MonitoringFilesystemSampleEntity x, DateTimeOffset at)
        => new(x.FilesystemKey, x.DisplayName, x.TotalBytes, x.AvailableBytes, x.UsedBytes, x.UsedPercent, at, x.Error);
    private static ComputeAlertEvent ToAlertContract(MonitoringAlertEventEntity x, DateTimeOffset? acknowledgedAt)
        => new(x.EventId, x.AlertKey, x.TargetKind, x.TargetId, x.Metric, (ComputeAlertSeverity)x.Severity,
            (ComputeAlertTransition)x.Transition, x.Value, x.Threshold, x.Title, x.Message, x.OccurredAt, acknowledgedAt);
    private static DateTimeOffset Truncate(DateTimeOffset value, TimeSpan size)
        => new(value.UtcTicks - value.UtcTicks % size.Ticks, TimeSpan.Zero);
    private static double? Average(IEnumerable<double?> values) { var present = values.Where(x => x.HasValue).Select(x => x!.Value).ToArray(); return present.Length == 0 ? null : present.Average(); }
    private static double? Maximum(IEnumerable<double?> values) { var present = values.Where(x => x.HasValue).Select(x => x!.Value).ToArray(); return present.Length == 0 ? null : present.Max(); }
    private static double? Finite(double? value) => value.HasValue && double.IsFinite(value.Value) ? value : null;
    private static double? NonNegative(double? value) => value.HasValue && double.IsFinite(value.Value) && value.Value >= 0 ? value : null;
    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? Truncate(string? value, int length) => value is null || value.Length <= length ? value : value[..length];
    private static void ValidateSubmission(MonitoringSampleBatchSubmission value)
    {
        if (string.IsNullOrWhiteSpace(value.BatchId) || value.BatchId.Length > 128) throw new ArgumentException("batchId is required and must not exceed 128 characters.");
        if (string.IsNullOrWhiteSpace(value.DeploymentId) || value.DeploymentId.Length > 128) throw new ArgumentException("deploymentId is required and must not exceed 128 characters.");
        if (string.IsNullOrWhiteSpace(value.CollectorId) || value.CollectorId.Length > 128) throw new ArgumentException("collectorId is required and must not exceed 128 characters.");
        if (value.Services.Count > 500 || value.Filesystems.Count > 50) throw new ArgumentException("The monitoring batch is too large.");
        if (value.Services.Any(x => string.IsNullOrWhiteSpace(x.ServiceKey) || string.IsNullOrWhiteSpace(x.InstanceId))) throw new ArgumentException("Every service sample requires serviceKey and instanceId.");
    }
}
