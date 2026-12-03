namespace OpenParrot.Shared.Contracts;

public sealed record MonitoringThresholds(
    double CpuWarningPercent = 80,
    double CpuCriticalPercent = 95,
    double MemoryWarningPercent = 80,
    double MemoryCriticalPercent = 95,
    double DiskWarningPercent = 80,
    double DiskCriticalPercent = 95,
    bool CpuEnabled = true,
    bool MemoryEnabled = true,
    bool DiskEnabled = true,
    bool HealthEnabled = true,
    bool RestartEnabled = true);

public sealed record MonitoringServiceOverride(
    bool? Enabled = null,
    double? CpuWarningPercent = null,
    double? CpuCriticalPercent = null,
    double? MemoryWarningPercent = null,
    double? MemoryCriticalPercent = null,
    bool? CpuEnabled = null,
    bool? MemoryEnabled = null,
    bool? HealthEnabled = null,
    bool? RestartEnabled = null);

public sealed record MonitoringSettingsRecord(
    bool Enabled,
    int CollectionIntervalSeconds,
    MonitoringThresholds Thresholds,
    IReadOnlyDictionary<string, MonitoringServiceOverride> ServiceOverrides,
    int BreachSampleCount,
    int RecoverySampleCount,
    double HysteresisPercentagePoints,
    int RestartCount,
    int RestartWindowMinutes,
    int NotificationCooldownMinutes,
    int RetentionHours,
    string CleanupTimeUtc,
    DateTimeOffset UpdatedAt);

public sealed record MonitoringSettingsUpsert(
    bool Enabled,
    int CollectionIntervalSeconds,
    MonitoringThresholds Thresholds,
    IReadOnlyDictionary<string, MonitoringServiceOverride>? ServiceOverrides = null,
    int BreachSampleCount = 3,
    int RecoverySampleCount = 3,
    double HysteresisPercentagePoints = 5,
    int RestartCount = 3,
    int RestartWindowMinutes = 10,
    int NotificationCooldownMinutes = 30);

public sealed record MonitoringServiceSampleSubmission(
    string ServiceKey,
    string InstanceId,
    string? ContainerId,
    string State,
    string? Health,
    double? CpuPercent,
    double? CpuCores,
    long? MemoryUsedBytes,
    long? MemoryLimitBytes,
    double? MemoryPercent,
    int? Pids,
    double? NetworkReceiveBytesPerSecond,
    double? NetworkTransmitBytesPerSecond,
    double? BlockReadBytesPerSecond,
    double? BlockWriteBytesPerSecond,
    long? NetworkReceiveBytes,
    long? NetworkTransmitBytes,
    long? BlockReadBytes,
    long? BlockWriteBytes,
    int RestartCount,
    DateTimeOffset? StartedAt,
    string? Error = null);

public sealed record MonitoringFilesystemSampleSubmission(
    string FilesystemKey,
    string DisplayName,
    long? TotalBytes,
    long? AvailableBytes,
    long? UsedBytes,
    double? UsedPercent,
    string? Error = null);

public sealed record MonitoringSampleBatchSubmission(
    string BatchId,
    string DeploymentId,
    string CollectorId,
    DateTimeOffset CollectedAt,
    int LogicalCpuCount,
    long? HostMemoryTotalBytes,
    IReadOnlyList<MonitoringServiceSampleSubmission> Services,
    IReadOnlyList<MonitoringFilesystemSampleSubmission> Filesystems,
    DateTimeOffset? SettingsUpdatedAt = null);

public sealed record MonitoringIngestResult(string BatchId, bool Created, DateTimeOffset CollectedAt);

public sealed record ComputeStackSnapshot(
    double CpuPercent,
    double CpuCores,
    long MemoryUsedBytes,
    long? MemoryTotalBytes,
    double? MemoryPercent,
    double NetworkReceiveBytesPerSecond,
    double NetworkTransmitBytesPerSecond,
    double BlockReadBytesPerSecond,
    double BlockWriteBytesPerSecond);

public sealed record ComputeServiceSnapshot(
    string ServiceKey,
    string InstanceId,
    string? ContainerId,
    string State,
    string? Health,
    double? CpuPercent,
    double? CpuCores,
    long? MemoryUsedBytes,
    long? MemoryLimitBytes,
    double? MemoryPercent,
    int? Pids,
    double? NetworkReceiveBytesPerSecond,
    double? NetworkTransmitBytesPerSecond,
    double? BlockReadBytesPerSecond,
    double? BlockWriteBytesPerSecond,
    int RestartCount,
    DateTimeOffset? StartedAt,
    DateTimeOffset CollectedAt,
    string? Error);

public sealed record ComputeFilesystemSnapshot(
    string FilesystemKey,
    string DisplayName,
    long? TotalBytes,
    long? AvailableBytes,
    long? UsedBytes,
    double? UsedPercent,
    DateTimeOffset CollectedAt,
    string? Error);

public sealed record ComputeOverview(
    DateTimeOffset? LastCollectedAt,
    bool Stale,
    int CollectionIntervalSeconds,
    ComputeStackSnapshot? Stack,
    IReadOnlyList<ComputeServiceSnapshot> Services,
    IReadOnlyList<ComputeFilesystemSnapshot> Filesystems,
    int ActiveRunCount,
    int ActiveAlertCount);

public sealed record ComputeTimeseriesPoint(
    DateTimeOffset Bucket,
    string TargetKind,
    string TargetId,
    double? CpuAverage,
    double? CpuMaximum,
    double? MemoryAverage,
    double? MemoryMaximum,
    double? DiskAverage,
    double? DiskMaximum,
    double? NetworkReceiveBytesPerSecond,
    double? NetworkTransmitBytesPerSecond,
    double? BlockReadBytesPerSecond,
    double? BlockWriteBytesPerSecond,
    int SampleCount);

public sealed record ComputeActivityInterval(
    string RunId,
    string UserId,
    string AgentId,
    ChannelKind Channel,
    RunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string? CorrelationId,
    string? JobId);

public enum ComputeAlertSeverity
{
    Warning,
    Critical,
    Recovered
}

public enum ComputeAlertTransition
{
    Opened,
    Escalated,
    Recovered
}

public sealed record ComputeAlertEvent(
    string EventId,
    string AlertKey,
    string TargetKind,
    string TargetId,
    string Metric,
    ComputeAlertSeverity Severity,
    ComputeAlertTransition Transition,
    double? Value,
    double? Threshold,
    string Title,
    string Message,
    DateTimeOffset OccurredAt,
    DateTimeOffset? AcknowledgedAt = null);

public sealed record ComputeAlertListResponse(
    IReadOnlyList<ComputeAlertEvent> Items,
    int UnacknowledgedCount,
    string? NextCursor = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ComputeAlertEvent> Alerts => Items;
}

public sealed record ComputeAlertAcknowledgeRequest(string UserId);

public sealed record ComputeAlertAcknowledgeResult(string EventId, string UserId, DateTimeOffset AcknowledgedAt);
