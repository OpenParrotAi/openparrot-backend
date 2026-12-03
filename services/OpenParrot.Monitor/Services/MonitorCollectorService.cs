using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Monitor.Services;

internal sealed class MonitorCollectorService(
    DockerProxyClient docker,
    MonitorSettingsClient settingsClient,
    IHttpClientFactory clients,
    IConfiguration configuration,
    TimeProvider timeProvider,
    MonitorCollectionHealth collectionHealth,
    ILogger<MonitorCollectorService> logger) : BackgroundService
{
    private readonly HttpClient _internalClient = clients.CreateClient(OpenParrotSecurity.InternalClientName);
    private readonly string _sessionBaseUrl = (configuration["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5085").TrimEnd('/');
    private readonly string _collectorId = Environment.GetEnvironmentVariable("HOSTNAME") ?? Environment.MachineName;
    private readonly string[] _expectedServices = (configuration["OpenParrot:Monitoring:ExpectedServices"] ?? "openparrotai-connect,openparrotai-route,openparrotai-session,openparrotai-settings,openparrotai-identity,openparrotai-postgres,traefik,openparrotai-website,openparrotai-monitor,openparrotai-monitor-socket-proxy")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(name => name is not ("openparrotai-tool-runner" or "openparrotai-tool-worker"
            or "openparrotai-tool-launcher" or "openparrotai-tool-sandbox-loader"))
        .ToArray();
    private readonly DockerCounterRateTracker _rateTracker = new();
    private string? _project;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = await settingsClient.GetAsync(stoppingToken);
            collectionHealth.Configure(settings.Enabled, settings.CollectionIntervalSeconds);
            if (settings.Enabled)
            {
                collectionHealth.RecordAttempt();
                try
                {
                    await CollectAndPostAsync(settings, stoppingToken);
                    collectionHealth.RecordSuccess();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    collectionHealth.RecordFailure(ex);
                    logger.LogError(ex, "Compute monitoring collection failed.");
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.CollectionIntervalSeconds, 15, 300)), timeProvider, stoppingToken);
        }
    }

    private async Task CollectAndPostAsync(MonitoringSettingsRecord settings, CancellationToken ct)
    {
        _project ??= await ResolveProjectAsync(ct);
        var collectedAt = timeProvider.GetUtcNow();
        using var info = await docker.InfoAsync(ct);
        using var list = await docker.ListAsync(_project, ct);
        var roots = list.RootElement.EnumerateArray().ToArray();
        var samples = new List<MonitoringServiceSampleSubmission>();

        foreach (var root in roots)
        {
            var id = ReadString(root, "Id") ?? string.Empty;
            var labels = root.TryGetProperty("Labels", out var labelElement) ? labelElement : default;
            var serviceKey = labels.ValueKind == JsonValueKind.Object && labels.TryGetProperty("com.docker.compose.service", out var service)
                ? service.GetString() ?? id[..Math.Min(12, id.Length)]
                : id[..Math.Min(12, id.Length)];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var inspect = await docker.InspectAsync(id, timeout.Token);
                var state = inspect.RootElement.GetProperty("State");
                var running = ReadBool(state, "Running");
                using var stats = running ? await docker.StatsAsync(id, timeout.Token) : null;
                samples.Add(CreateSample(serviceKey, id, root, inspect.RootElement, stats?.RootElement, collectedAt));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                samples.Add(EmptySample(serviceKey, id, ReadString(root, "State") ?? "unknown", ex.Message));
            }
        }

        foreach (var missing in _expectedServices.Except(samples.Select(item => item.ServiceKey), StringComparer.OrdinalIgnoreCase))
        {
            samples.Add(EmptySample(missing, $"missing:{missing}", "missing", "Expected service was not discovered."));
        }

        var filesystem = ReadFilesystem();
        var infoRoot = info.RootElement;
        var batch = new MonitoringSampleBatchSubmission(
            Guid.NewGuid().ToString("N"), _project, _collectorId, collectedAt,
            ReadInt(infoRoot, "NCPU") ?? Environment.ProcessorCount,
            ReadLong(infoRoot, "MemTotal"), samples, [filesystem], settings.UpdatedAt);

        await PostWithRetryAsync(batch, ct);
    }

    private async Task<string> ResolveProjectAsync(CancellationToken ct)
    {
        using var own = await docker.InspectAsync(_collectorId, ct);
        var labels = own.RootElement.GetProperty("Config").GetProperty("Labels");
        if (labels.TryGetProperty("com.docker.compose.project", out var project) && !string.IsNullOrWhiteSpace(project.GetString()))
            return project.GetString()!;
        throw new InvalidOperationException("Collector is not running in a Docker Compose project.");
    }

    private MonitoringServiceSampleSubmission CreateSample(string serviceKey, string id, JsonElement list, JsonElement inspect, JsonElement? stats, DateTimeOffset collectedAt)
    {
        var state = inspect.GetProperty("State");
        var stateName = ReadString(state, "Status") ?? ReadString(list, "State") ?? "unknown";
        var health = state.TryGetProperty("Health", out var healthElement) ? ReadString(healthElement, "Status") : null;
        var restartCount = ReadInt(inspect, "RestartCount") ?? 0;
        DateTimeOffset? startedAt = DateTimeOffset.TryParse(ReadString(state, "StartedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
        if (stats is null) return EmptySample(serviceKey, id, stateName, null) with { Health = health, RestartCount = restartCount, StartedAt = startedAt };

        var root = stats.Value;
        var cpuStats = root.GetProperty("cpu_stats");
        var preCpuStats = root.GetProperty("precpu_stats");
        var onlineCpus = ReadInt(cpuStats, "online_cpus") ?? Environment.ProcessorCount;
        var cpuPercent = DockerMetricMath.CpuPercent(ReadLong(cpuStats.GetProperty("cpu_usage"), "total_usage"),
            ReadLong(preCpuStats.GetProperty("cpu_usage"), "total_usage"), ReadLong(cpuStats, "system_cpu_usage"),
            ReadLong(preCpuStats, "system_cpu_usage"), onlineCpus);

        var memory = root.GetProperty("memory_stats");
        var memoryUsage = ReadLong(memory, "usage");
        var memoryLimit = ReadLong(memory, "limit");
        var cache = memory.TryGetProperty("stats", out var memoryStats) ? ReadLong(memoryStats, "inactive_file") ?? 0 : 0;
        var memoryUsed = memoryUsage.HasValue ? Math.Max(0, memoryUsage.Value - cache) : (long?)null;
        var memoryPercent = memoryUsed.HasValue && memoryLimit > 0 ? 100d * memoryUsed.Value / memoryLimit.Value : (double?)null;

        var counters = ReadCounters(root);
        var rates = _rateTracker.Observe(id, counters with { At = collectedAt });
        return new(serviceKey, id[..Math.Min(12, id.Length)], id, stateName, health, cpuPercent, cpuPercent / 100d,
            memoryUsed, memoryLimit, memoryPercent, root.TryGetProperty("pids_stats", out var pids) ? ReadInt(pids, "current") : null,
            rates.NetworkReceiveBytesPerSecond, rates.NetworkTransmitBytesPerSecond, rates.BlockReadBytesPerSecond, rates.BlockWriteBytesPerSecond,
            counters.NetworkReceiveBytes, counters.NetworkTransmitBytes, counters.BlockReadBytes, counters.BlockWriteBytes,
            restartCount, startedAt);
    }

    private async Task PostWithRetryAsync(MonitoringSampleBatchSubmission batch, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var response = await _internalClient.PostAsJsonAsync($"{_sessionBaseUrl}/api/monitoring/sample-batches", batch, ct);
                response.EnsureSuccessStatusCode();
                return;
            }
            catch (Exception ex) when (attempt < 3 && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), timeProvider, ct);
            }
        }
    }

    private static MonitoringFilesystemSampleSubmission ReadFilesystem()
    {
        try
        {
            var inContainer = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);
            if (inContainer && !Directory.Exists("/docker-root"))
                return new("docker-root", "Docker backing filesystem", null, null, null, null, "Docker root filesystem is not mounted.");
            var path = Directory.Exists("/docker-root") ? "/docker-root" : "/";
            var drive = new DriveInfo(path);
            var total = drive.TotalSize;
            var available = drive.AvailableFreeSpace;
            var used = total - available;
            return new("docker-root", "Docker backing filesystem", total, available, used, total > 0 ? used * 100d / total : null);
        }
        catch (Exception ex) { return new("docker-root", "Docker backing filesystem", null, null, null, null, ex.Message); }
    }

    private static MonitoringServiceSampleSubmission EmptySample(string key, string id, string state, string? error) =>
        new(key, id, id.StartsWith("missing:", StringComparison.Ordinal) ? null : id, state, null,
            null, null, null, null, null, null, null, null, null, null, null, null, null, null, 0, null, error);

    private static DockerCounters ReadCounters(JsonElement stats)
    {
        long rx = 0, tx = 0, read = 0, write = 0;
        if (stats.TryGetProperty("networks", out var networks))
            foreach (var network in networks.EnumerateObject()) { rx += ReadLong(network.Value, "rx_bytes") ?? 0; tx += ReadLong(network.Value, "tx_bytes") ?? 0; }
        if (stats.TryGetProperty("blkio_stats", out var blkio) && blkio.TryGetProperty("io_service_bytes_recursive", out var entries) && entries.ValueKind == JsonValueKind.Array)
            foreach (var entry in entries.EnumerateArray())
            {
                var value = ReadLong(entry, "value") ?? 0;
                switch ((ReadString(entry, "op") ?? string.Empty).ToLowerInvariant()) { case "read": read += value; break; case "write": write += value; break; }
            }
        return new(rx, tx, read, write, default);
    }

    private static string? ReadString(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value.GetString() : null;
    private static bool ReadBool(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
    private static int? ReadInt(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result) ? result : null;
    private static long? ReadLong(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result) ? result : null;

}
