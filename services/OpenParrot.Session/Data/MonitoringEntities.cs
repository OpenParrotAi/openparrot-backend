namespace OpenParrot.Session.Data;

public sealed class MonitoringSampleBatchEntity
{
    public long Id { get; set; }
    public required string BatchId { get; set; }
    public required string DeploymentId { get; set; }
    public required string CollectorId { get; set; }
    public DateTimeOffset CollectedAt { get; set; }
    public int LogicalCpuCount { get; set; }
    public long? HostMemoryTotalBytes { get; set; }
    public DateTimeOffset? SettingsUpdatedAt { get; set; }
}

public sealed class MonitoringServiceSampleEntity
{
    public long Id { get; set; }
    public long BatchId { get; set; }
    public required string ServiceKey { get; set; }
    public required string InstanceId { get; set; }
    public string? ContainerId { get; set; }
    public required string State { get; set; }
    public string? Health { get; set; }
    public double? CpuPercent { get; set; }
    public double? CpuCores { get; set; }
    public long? MemoryUsedBytes { get; set; }
    public long? MemoryLimitBytes { get; set; }
    public double? MemoryPercent { get; set; }
    public int? Pids { get; set; }
    public double? NetworkReceiveBytesPerSecond { get; set; }
    public double? NetworkTransmitBytesPerSecond { get; set; }
    public double? BlockReadBytesPerSecond { get; set; }
    public double? BlockWriteBytesPerSecond { get; set; }
    public long? NetworkReceiveBytes { get; set; }
    public long? NetworkTransmitBytes { get; set; }
    public long? BlockReadBytes { get; set; }
    public long? BlockWriteBytes { get; set; }
    public int RestartCount { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public string? Error { get; set; }
}

public sealed class MonitoringFilesystemSampleEntity
{
    public long Id { get; set; }
    public long BatchId { get; set; }
    public required string FilesystemKey { get; set; }
    public required string DisplayName { get; set; }
    public long? TotalBytes { get; set; }
    public long? AvailableBytes { get; set; }
    public long? UsedBytes { get; set; }
    public double? UsedPercent { get; set; }
    public string? Error { get; set; }
}

public sealed class MonitoringAlertStateEntity
{
    public required string AlertKey { get; set; }
    public required string TargetKind { get; set; }
    public required string TargetId { get; set; }
    public required string Metric { get; set; }
    public int State { get; set; }
    public int BreachCount { get; set; }
    public int RecoveryCount { get; set; }
    public double? LastValue { get; set; }
    public double? LastThreshold { get; set; }
    public DateTimeOffset? ActiveSince { get; set; }
    public DateTimeOffset? LastEventAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class MonitoringAlertEventEntity
{
    public long Id { get; set; }
    public required string EventId { get; set; }
    public required string AlertKey { get; set; }
    public required string TargetKind { get; set; }
    public required string TargetId { get; set; }
    public required string Metric { get; set; }
    public int Severity { get; set; }
    public int Transition { get; set; }
    public double? Value { get; set; }
    public double? Threshold { get; set; }
    public required string Title { get; set; }
    public required string Message { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

public sealed class MonitoringAlertAcknowledgementEntity
{
    public required string EventId { get; set; }
    public required string UserId { get; set; }
    public DateTimeOffset AcknowledgedAt { get; set; }
}
