namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Generic upstream <c>ProxyAsync</c> used by channel and admin proxy endpoints.
/// Kept static in Phase A; Phase C will fold <c>ProxyAsync</c> into the
/// <c>IConnectForwarder</c> service.
/// </summary>
internal static class ProxyHelpers
{
    public static async Task<IResult> ProxyAsync(
        HttpContext httpContext,
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        HttpMethod method,
        string targetUrl,
        bool forwardBody,
        bool requireInternalKey,
        CancellationToken ct,
        bool forwardAuthorization = false,
        bool forwardAuthClientSource = false)
    {
        var client = requireInternalKey || targetUrl.StartsWith(UrlHelpers.ResolveIdentityBaseUrl(config), StringComparison.OrdinalIgnoreCase)
            ? ForwardingHelpers.CreateInternalClient(httpClientFactory, config)
            : httpClientFactory.CreateClient();
        using var proxied = new HttpRequestMessage(method, targetUrl);

        if (forwardBody)
        {
            httpContext.Request.EnableBuffering();
            var ms = new MemoryStream();
            await httpContext.Request.Body.CopyToAsync(ms, ct);
            ms.Position = 0;
            proxied.Content = new StreamContent(ms);
            var contentType = httpContext.Request.ContentType ?? "application/json";
            proxied.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        if (forwardAuthorization && httpContext.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            proxied.Headers.TryAddWithoutValidation("Authorization", authHeader.ToArray());
        }

        if (forwardAuthClientSource)
        {
            proxied.Headers.TryAddWithoutValidation(
                OpenParrot.Shared.Security.AuthRequestSecurity.ClientSourceHeader,
                OpenParrot.Shared.Security.AuthRequestSecurity.ResolveConnectSourceFingerprint(httpContext, config));
        }

        HttpResponseMessage upstream;
        try
        {
            upstream = await client.SendAsync(proxied, ct);
        }
        catch (HttpRequestException ex)
        {
            return IdentityProxyHelpers.IdentityServiceUnreachable(ex);
        }

        var bodyBytes = await upstream.Content.ReadAsByteArrayAsync(ct);
        var contentTypeResponse = upstream.Content.Headers.ContentType?.ToString() ?? "application/json";
        if (upstream.Headers.RetryAfter is { } retryAfter)
        {
            httpContext.Response.Headers.RetryAfter = retryAfter.Delta is { } delta
                ? Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : retryAfter.Date?.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }
        if (upstream.Headers.TryGetValues(OpenParrot.Shared.Security.AuthRequestSecurity.RateLimitPolicyHeader, out var policies))
        {
            httpContext.Response.Headers[OpenParrot.Shared.Security.AuthRequestSecurity.RateLimitPolicyHeader] = policies.FirstOrDefault();
        }
        httpContext.Response.StatusCode = (int)upstream.StatusCode;
        httpContext.Response.ContentType = contentTypeResponse;
        if (bodyBytes.Length > 0)
        {
            await httpContext.Response.Body.WriteAsync(bodyBytes, ct);
        }
        return Results.Empty;
    }
}
