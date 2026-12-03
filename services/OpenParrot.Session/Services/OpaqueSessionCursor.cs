using System.Buffers.Binary;

namespace OpenParrot.Session.Services;

internal readonly record struct OpaqueSessionCursor(DateTimeOffset Timestamp, long Id)
{
    public static string Encode(DateTimeOffset timestamp, long id)
    {
        Span<byte> payload = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(payload, timestamp.UtcTicks);
        BinaryPrimitives.WriteInt64BigEndian(payload[8..], id);
        return Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string EncodeSequence(long sequence, long id)
    {
        Span<byte> payload = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(payload, sequence);
        BinaryPrimitives.WriteInt64BigEndian(payload[8..], id);
        return Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool TryDecodeSequence(string? value, out long sequence, out long id)
    {
        sequence = 0;
        id = 0;
        if (!TryDecodePayload(value, out var first, out var second) || first < 0 || second <= 0) return false;
        sequence = first;
        id = second;
        return true;
    }

    public static bool TryDecode(string? value, out OpaqueSessionCursor cursor)
    {
        cursor = default;
        if (!TryDecodePayload(value, out var ticks, out var id)) return false;
        if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks || id <= 0) return false;
        cursor = new OpaqueSessionCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
        return true;
    }

    private static bool TryDecodePayload(string? value, out long first, out long second)
    {
        first = 0;
        second = 0;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64) return false;
        try
        {
            var normalized = value.Replace('-', '+').Replace('_', '/');
            normalized += (normalized.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
            var payload = Convert.FromBase64String(normalized);
            if (payload.Length != 16) return false;
            first = BinaryPrimitives.ReadInt64BigEndian(payload);
            second = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(8));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
