using System.Text.Json;

namespace OpenParrot.Connect.Services;

public sealed class TelegramInboundOffsetStore(IConfiguration config, ILogger<TelegramInboundOffsetStore> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path = ResolvePath(config);
    private Dictionary<string, long>? _offsets;

    public async Task<long> GetOffsetAsync(string scope, CancellationToken cancellationToken)
    {
        var normalizedScope = NormalizeScope(scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var offsets = await LoadAsync(cancellationToken);
            return offsets.TryGetValue(normalizedScope, out var offset) && offset > 0 ? offset : 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AdvanceOffsetAsync(string scope, long nextOffset, CancellationToken cancellationToken)
    {
        if (nextOffset < 0)
        {
            nextOffset = 0;
        }

        var normalizedScope = NormalizeScope(scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var offsets = await LoadAsync(cancellationToken);
            var current = offsets.TryGetValue(normalizedScope, out var existing) ? existing : 0;
            if (nextOffset <= current)
            {
                return;
            }

            offsets[normalizedScope] = nextOffset;
            await SaveAsync(offsets, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, long>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_offsets is not null)
        {
            return _offsets;
        }

        if (!File.Exists(_path))
        {
            _offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            return _offsets;
        }

        try
        {
            await using var stream = File.OpenRead(_path);
            var document = await JsonSerializer.DeserializeAsync<TelegramInboundOffsetDocument>(stream, JsonOptions, cancellationToken);
            _offsets = document?.Offsets?
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && entry.Value >= 0)
                .ToDictionary(entry => NormalizeScope(entry.Key), entry => entry.Value, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            return _offsets;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var corruptPath = BuildCorruptPath(_path);
            TryMoveCorruptFile(corruptPath);
            logger.LogWarning(ex, "Telegram inbound offset file was unreadable and has been quarantined at {CorruptPath}. Polling will recover from offset 0.", corruptPath);
            _offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            return _offsets;
        }
    }

    private async Task SaveAsync(Dictionary<string, long> offsets, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, new TelegramInboundOffsetDocument(offsets), JsonOptions, cancellationToken);
        }

        File.Move(tempPath, _path, overwrite: true);
    }

    private void TryMoveCorruptFile(string corruptPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(corruptPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Move(_path, corruptPath, overwrite: true);
        }
        catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(moveError, "Telegram inbound offset file could not be quarantined. Polling will still recover in memory from offset 0.");
        }
    }

    private static string ResolvePath(IConfiguration config)
    {
        var configured = config["OpenParrot:Telegram:InboundOffsetPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return Directory.Exists("/data")
            ? "/data/connect/telegram-inbound-offsets.json"
            : Path.Combine(Path.GetTempPath(), "openparrot-connect", "telegram-inbound-offsets.json");
    }

    private static string NormalizeScope(string value) => string.IsNullOrWhiteSpace(value) ? "default" : value.Trim();

    private static string BuildCorruptPath(string path) => $"{path}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";

    private sealed record TelegramInboundOffsetDocument(IReadOnlyDictionary<string, long> Offsets);
}