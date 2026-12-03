using System.Net;
using System.Text;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public sealed class WebFetchService(
    IOutboundHttpClientFactory clients,
    EgressPolicyOptions policy)
{
    public async Task<EgressWebFetchResponse> FetchAsync(
        EgressWebFetchRequest request,
        CancellationToken cancellationToken)
    {
        var hardLimit = policy.WebFetchBodyBytes;
        var maxBytes = Math.Clamp(request.MaxBytes, 1, hardLimit);

        try
        {
            var current = ValidatePublicWebUri(request.Url);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(policy.WebFetchTimeoutSeconds));

            for (var redirect = 0; redirect <= policy.WebFetchRedirectLimit; redirect++)
            {
                // Successful fetches are bounded while reading below so they can be
                // returned as truncated results instead of being rejected up front.
                using var client = clients.Create(
                    current,
                    allowSpecialAddresses: false,
                    TimeSpan.FromSeconds(policy.WebFetchTimeoutSeconds));
                using var httpRequest = new HttpRequestMessage(HttpMethod.Get, current);
                httpRequest.Headers.TryAddWithoutValidation("User-Agent", "OpenParrotAI-App");
                using var response = await client.SendAsync(
                    httpRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token);

                if (IsRedirect(response.StatusCode))
                {
                    if (redirect == policy.WebFetchRedirectLimit)
                    {
                        return Failure(current, "web_fetch_redirect_limit", "The web response exceeded the redirect limit.");
                    }
                    if (response.Headers.Location is not { } location)
                    {
                        return Failure(current, "web_fetch_redirect_invalid", "The web response contained an invalid redirect.");
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    next = ValidatePublicWebUri(next.ToString());
                    if (current.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                    {
                        return Failure(current, "web_fetch_redirect_downgrade", "An HTTPS redirect downgrade was denied.");
                    }
                    current = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new EgressWebFetchResponse(
                        current.GetLeftPart(UriPartial.Authority),
                        (int)response.StatusCode,
                        null,
                        null,
                        null,
                        false,
                        false,
                        null,
                        null,
                        new EgressFailure(
                            "web_fetch_rejected",
                            EgressFailureKind.Response,
                            "The web destination returned an unsuccessful status.",
                            (int)response.StatusCode));
                }

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var bytes = await ReadAtMostAsync(stream, maxBytes + 1, timeout.Token);
                var truncated = bytes.Length > maxBytes;
                var payload = truncated ? bytes[..maxBytes] : bytes;
                var contentType = response.Content.Headers.ContentType?.MediaType;
                var charset = response.Content.Headers.ContentType?.CharSet;
                var isText = IsTextContentType(contentType);
                return new EgressWebFetchResponse(
                    current.ToString(),
                    (int)response.StatusCode,
                    response.StatusCode.ToString(),
                    contentType,
                    response.Content.Headers.ContentLength,
                    truncated,
                    isText,
                    isText ? DecodeText(payload, charset) : null,
                    isText ? null : Convert.ToBase64String(payload));
            }

            return Failure(new Uri("https://invalid.invalid"), "web_fetch_failed", "The web request failed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Failure(null, "web_fetch_timeout", "The web request timed out.", EgressFailureKind.Availability);
        }
        catch (UpstreamResponseLimitException ex)
        {
            var statusCode = ex.StatusCode ?? HttpStatusCode.OK;
            if (EgressFailures.IsAvailabilityStatus(statusCode))
            {
                return Failure(
                    null,
                    "web_fetch_unavailable",
                    "The web destination is temporarily unavailable.",
                    EgressFailureKind.Availability,
                    (int)statusCode);
            }
            if (!statusCode.IsSuccessStatusCode())
            {
                return Failure(
                    null,
                    "web_fetch_rejected",
                    "The web destination returned an unsuccessful status.",
                    EgressFailureKind.Response,
                    (int)statusCode);
            }

            return Failure(
                null,
                "web_fetch_response_too_large",
                "The web destination returned a response that exceeded the permitted size.",
                EgressFailureKind.Response,
                (int)statusCode);
        }
        catch (ProviderOriginPolicyException)
        {
            return Failure(null, "web_fetch_destination_denied", "The web destination was denied by outbound policy.");
        }
        catch (Exception ex) when (EgressFailures.ContainsProviderOriginPolicyException(ex))
        {
            return Failure(null, "web_fetch_destination_denied", "The web destination was denied by outbound policy.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException)
        {
            return Failure(null, "web_fetch_unavailable", "The web destination could not be reached.", EgressFailureKind.Availability);
        }
    }

    private static Uri ValidatePublicWebUri(string url)
    {
        var uri = ProviderOriginPolicy.ParseAbsoluteHttpUri(url);
        if (uri.AbsoluteUri.Length > 8192)
        {
            throw new ProviderOriginPolicyException("The web URL is too long.");
        }
        return uri;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static async Task<byte[]> ReadAtMostAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        var buffer = new byte[8192];
        while (output.Length < maxBytes)
        {
            var remaining = maxBytes - (int)output.Length;
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read == 0)
            {
                break;
            }
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    private static bool IsTextContentType(string? contentType) =>
        !string.IsNullOrWhiteSpace(contentType)
        && (contentType.Contains("text/", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("ecmascript", StringComparison.OrdinalIgnoreCase));

    private static string DecodeText(byte[] bytes, string? charset)
    {
        try
        {
            return (string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset)).GetString(bytes);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    private static EgressWebFetchResponse Failure(
        Uri? uri,
        string code,
        string message,
        EgressFailureKind kind = EgressFailureKind.Policy,
        int? statusCode = null) =>
        new(
            uri?.GetLeftPart(UriPartial.Authority) ?? string.Empty,
            statusCode ?? 0,
            null,
            null,
            null,
            false,
            false,
            null,
            null,
            new EgressFailure(code, kind, message, statusCode));
}

internal static class HttpStatusCodeExtensions
{
    public static bool IsSuccessStatusCode(this HttpStatusCode statusCode) =>
        (int)statusCode is >= 200 and <= 299;
}
