using System.Text;

namespace OpenParrot.Egress.Services;

public static class HttpFailureSanitizer
{
    public static async Task<string> DescribeAsync(
        HttpResponseMessage response,
        int maximumErrorBytes,
        CancellationToken cancellationToken)
    {
        var statusCode = (int)response.StatusCode;
        // Drain only a bounded prefix. Upstream bodies are deliberately never
        // parsed or reflected because even apparently structured fields are
        // attacker-controlled and can contain credentials or target details.
        _ = await ReadBoundedBodyAsync(response.Content, maximumErrorBytes, cancellationToken);
        return $"status={statusCode}; error=upstream_error";
    }

    private static async Task<string> ReadBoundedBodyAsync(
        HttpContent content,
        int maximumErrorBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var bytes = new byte[maximumErrorBytes];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(total, bytes.Length - total), cancellationToken);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        return Encoding.UTF8.GetString(bytes, 0, total);
    }

}
