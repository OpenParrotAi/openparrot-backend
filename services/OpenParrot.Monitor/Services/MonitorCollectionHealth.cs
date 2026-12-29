using System.Text.Json;

namespace OpenParrot.Monitor.Services;

public sealed record MonitorCollectionHealthSnapshot(
    string Status,
    bool Healthy,
    bool Enabled,
    int CollectionIntervalSeconds,
    DateTimeOffset StartedAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastSuccessfulIngestionAt,
    string? LastError,
    MeshCertificateStatus? Certificates = null);

public sealed record MeshCertificateStatus(string Status, DateTimeOffset? EarliestExpiry, DateTimeOffset? IssuerExpiry)
{
    internal static MeshCertificateStatus? Read(string? path, DateTimeOffset now)
    {
        if (path is null)
            return null;
        try
        {
            var dates = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path));
            if (dates is null || !dates.ContainsKey("internal-ca") || !dates.ContainsKey("connect"))
                return new("unknown", null, null);

            var issuer = dates.GetValueOrDefault("intermediate", dates["internal-ca"]);
            var first = dates.Values.Min();
            var remaining = (first - now).TotalDays;
            var status = remaining <= 0 ? "expired"
                : remaining <= 7 ? "critical"
                : remaining <= 14 || (issuer - now).TotalDays <= 90 ? "warning"
                : remaining <= 30 ? "due" : "ok";
            return new(status, first, issuer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new("unknown", null, null);
        }
    }
}

public sealed class MonitorCollectionHealth(TimeProvider timeProvider, IConfiguration? configuration = null)
{
    private readonly object _sync = new();
    private readonly DateTimeOffset _startedAt = timeProvider.GetUtcNow();
    private bool _enabled = true;
    private int _collectionIntervalSeconds = 60;
    private DateTimeOffset? _lastAttemptAt;
    private DateTimeOffset? _lastSuccessfulIngestionAt;
    private string? _lastError;

    public void Configure(bool enabled, int collectionIntervalSeconds)
    {
        lock (_sync)
        {
            _enabled = enabled;
            _collectionIntervalSeconds = Math.Clamp(collectionIntervalSeconds, 15, 300);
        }
    }

    public void RecordAttempt()
    {
        lock (_sync) _lastAttemptAt = timeProvider.GetUtcNow();
    }

    public void RecordSuccess()
    {
        lock (_sync)
        {
            _lastSuccessfulIngestionAt = timeProvider.GetUtcNow();
            _lastError = null;
        }
    }

    public void RecordFailure(Exception exception)
    {
        var error = exception.Message.Trim();
        if (error.Length > 500) error = error[..500];
        lock (_sync) _lastError = string.IsNullOrWhiteSpace(error) ? exception.GetType().Name : error;
    }

    public MonitorCollectionHealthSnapshot Snapshot()
    {
        var certificates = MeshCertificateStatus.Read(
            configuration?["OpenParrot:Monitoring:MeshExpiryPath"], timeProvider.GetUtcNow());
        lock (_sync)
        {
            var reference = _lastSuccessfulIngestionAt ?? _startedAt;
            var staleAfter = TimeSpan.FromSeconds(_collectionIntervalSeconds * 3d);
            var withinStaleWindow = timeProvider.GetUtcNow() - reference <= staleAfter;
            var healthy = !_enabled || withinStaleWindow;
            var status = !_enabled
                ? "disabled"
                : _lastSuccessfulIngestionAt is null
                    ? healthy ? "starting" : "failing"
                    : healthy ? "ok" : "stale";
            return new MonitorCollectionHealthSnapshot(
                status,
                healthy,
                _enabled,
                _collectionIntervalSeconds,
                _startedAt,
                _lastAttemptAt,
                _lastSuccessfulIngestionAt,
                _lastError,
                certificates);
        }
    }
}
