using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Shared.Security;

public static class AuthRequestSecurity
{
    public const string ClientSourceHeader = "X-OpenParrot-Client-Source";
    public const string RateLimitPolicyHeader = "X-OpenParrot-RateLimit-Policy";
    public static string HashPartition(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ResolveConnectSourceFingerprint(HttpContext httpContext, IConfiguration configuration)
    {
        var trustedTraefik = httpContext.Items.TryGetValue(OpenParrotInternalMeshTls.ClientCertificatePrincipalItemKey, out var principal)
            && string.Equals(principal as string, OpenParrotServicePrincipals.Traefik, StringComparison.OrdinalIgnoreCase);
        var trustDevelopmentProxy = configuration.GetValue("OpenParrot:Security:ForwardedHeaders:TrustSingleProxyWithoutClientCertificate", false);

        string? candidate = null;
        if ((trustedTraefik || trustDevelopmentProxy)
            && httpContext.Request.Headers.TryGetValue("X-Forwarded-For", out var forwardedValues))
        {
            candidate = forwardedValues
                .SelectMany(static value => value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [])
                .LastOrDefault();
        }

        candidate ??= httpContext.Connection.RemoteIpAddress?.ToString();
        return HashPartition(CanonicalizeAddress(candidate));
    }

    public static string ResolveIdentitySourceFingerprint(HttpContext httpContext, IConfiguration configuration)
    {
        var trustedConnect = httpContext.Items.TryGetValue(OpenParrotInternalMeshTls.ClientCertificatePrincipalItemKey, out var principal)
            && string.Equals(principal as string, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase);
        var trustDevelopmentHeader = configuration.GetValue("OpenParrot:Identity:AuthRateLimits:TrustClientSourceHeaderWithoutMtls", false)
            && !OpenParrotInternalMeshTls.Enabled(configuration);

        if ((trustedConnect || trustDevelopmentHeader)
            && httpContext.Request.Headers.TryGetValue(ClientSourceHeader, out var values))
        {
            var supplied = values.ToString().Trim();
            if (supplied.Length == 64 && supplied.All(Uri.IsHexDigit))
            {
                return supplied.ToLowerInvariant();
            }
        }

        return HashPartition(CanonicalizeAddress(httpContext.Connection.RemoteIpAddress?.ToString()));
    }

    public static string CanonicalizeAddress(string? value)
    {
        if (!IPAddress.TryParse(value, out var address))
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            address = new IPAddress(bytes);
        }

        return address.ToString();
    }
}

public static class AuthRequestBodyLimitExtensions
{
    public static IApplicationBuilder UseOpenParrotAuthRequestBodyLimit(this IApplicationBuilder app, OpenParrotCapacityPolicyOptions policy)
        => app.UseOpenParrotAuthRequestBodyLimit(policy.AuthBodyBytes);

    public static IApplicationBuilder UseOpenParrotAuthRequestBodyLimit(this IApplicationBuilder app, long limitBytes)
        => app.UseMiddleware<AuthRequestBodyLimitMiddleware>(limitBytes);
}

internal sealed class AuthRequestBodyLimitMiddleware(RequestDelegate next, long limitBytes)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsAuthRequest(context.Request.Path))
        {
            await next(context);
            return;
        }

        if (context.Request.ContentLength is > 0 && context.Request.ContentLength > limitBytes)
        {
            await WriteTooLargeAsync(context);
            return;
        }

        var originalBody = context.Request.Body;
        context.Request.Body = new LimitedReadStream(originalBody, limitBytes);
        try
        {
            await next(context);
        }
        catch (AuthRequestBodyTooLargeException) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            await WriteTooLargeAsync(context);
        }
        finally
        {
            context.Request.Body = originalBody;
        }
    }

    private static bool IsAuthRequest(PathString path) =>
        path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/identity/auth", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteTooLargeAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new
        {
            type = "https://openparrot.dev/problems/request-body-too-large",
            title = "Request body too large",
            status = StatusCodes.Status413PayloadTooLarge,
            code = "request_body_too_large",
            traceId = context.TraceIdentifier
        });
    }
}

internal sealed class LimitedReadStream(Stream inner, long limit) : Stream
{
    private long totalRead;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => totalRead; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Count(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Count(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadLegacyAsync(buffer, offset, count, cancellationToken);

    private async Task<int> ReadLegacyAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
        Count(read);
        return read;
    }

    private void Count(int read)
    {
        totalRead += read;
        if (totalRead > limit)
        {
            throw new AuthRequestBodyTooLargeException();
        }
    }

    public override void Flush() => throw new NotSupportedException();
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.FromException(new NotSupportedException());
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class AuthRequestBodyTooLargeException : IOException;
