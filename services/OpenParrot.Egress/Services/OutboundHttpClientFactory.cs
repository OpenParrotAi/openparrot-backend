using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public sealed class UpstreamResponseLimitException(HttpStatusCode statusCode) : HttpRequestException(
    "The upstream response exceeded the permitted size.",
    null,
    statusCode)
{
}

public interface IOutboundHttpClientFactory
{
    HttpClient Create(
        Uri target,
        bool allowSpecialAddresses,
        TimeSpan timeout,
        int? successfulBodyLimitBytes = null,
        bool useProviderCaBundle = false);
}

public interface IOutboundDnsResolver
{
    ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

public sealed class SystemOutboundDnsResolver : IOutboundDnsResolver
{
    public async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        await Dns.GetHostAddressesAsync(host, cancellationToken);
}

public sealed class OutboundHttpClientFactory(
    IOutboundDnsResolver dnsResolver,
    IConfiguration configuration,
    EgressPolicyOptions policy) : IOutboundHttpClientFactory
{
    public HttpClient Create(
        Uri target,
        bool allowSpecialAddresses,
        TimeSpan timeout,
        int? successfulBodyLimitBytes = null,
        bool useProviderCaBundle = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
            && !string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            throw new ProviderOriginPolicyException("Only HTTP and HTTPS outbound destinations are supported.");
        }

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(policy.ConnectTimeoutSeconds),
            MaxResponseHeadersLength = policy.MaximumResponseHeadersKiB,
            PooledConnectionLifetime = TimeSpan.FromSeconds(policy.PooledConnectionLifetimeSeconds),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(policy.PooledConnectionIdleSeconds),
            MaxConnectionsPerServer = policy.MaximumConnectionsPerServer,
            SslOptions = BuildSslOptions(target, useProviderCaBundle)
        };

        var expectedHost = target.IdnHost;
        var expectedPort = target.IsDefaultPort
            ? target.Scheme == Uri.UriSchemeHttps ? 443 : 80
            : target.Port;
        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            if (!string.Equals(context.DnsEndPoint.Host.TrimEnd('.'), expectedHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
                || context.DnsEndPoint.Port != expectedPort)
            {
                throw new ProviderOriginPolicyException("The outbound request attempted to leave its validated origin.");
            }

            var addresses = await dnsResolver.ResolveAsync(expectedHost, cancellationToken);
            if (!allowSpecialAddresses)
            {
                OutboundAddressPolicy.EnsureAllAllowed(addresses);
            }

            Exception? lastFailure = null;
            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, expectedPort), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception ex) when (ex is SocketException or IOException)
                {
                    socket.Dispose();
                    lastFailure = ex;
                }
            }

            throw new HttpRequestException("The validated outbound destination could not be reached.", lastFailure);
        };

        HttpMessageHandler pipeline = handler;
        if (successfulBodyLimitBytes is > 0)
        {
            pipeline = new BoundedResponseHandler(successfulBodyLimitBytes.Value, policy.ErrorBodyBytes)
            {
                InnerHandler = pipeline
            };
        }

        return new HttpClient(pipeline, disposeHandler: true)
        {
            Timeout = timeout
        };
    }

    private SslClientAuthenticationOptions BuildSslOptions(Uri target, bool useProviderCaBundle)
    {
        var options = new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            TargetHost = target.IdnHost
        };
        var caBundlePath = configuration["OpenParrot:Egress:ProviderCaBundlePath"];
        if (!useProviderCaBundle || string.IsNullOrWhiteSpace(caBundlePath))
        {
            return options;
        }

        if (!File.Exists(caBundlePath))
        {
            throw EgressFailures.Configuration(
                "provider_ca_bundle_invalid",
                "The configured provider CA bundle is unavailable or invalid.");
        }

        var customRoots = new X509Certificate2Collection();
        try
        {
            customRoots.ImportFromPemFile(caBundlePath);
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException
            or ArgumentException)
        {
            throw EgressFailures.Configuration(
                "provider_ca_bundle_invalid",
                "The configured provider CA bundle is unavailable or invalid.");
        }
        options.RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
        {
            if (sslPolicyErrors == SslPolicyErrors.None)
            {
                return true;
            }
            if (certificate is null
                || (sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
            {
                return false;
            }

            using var customChain = new X509Chain();
            customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            customChain.ChainPolicy.CustomTrustStore.AddRange(customRoots);
            customChain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
            return customChain.Build(certificate as X509Certificate2 ?? new X509Certificate2(certificate));
        };
        return options;
    }

    private sealed class BoundedResponseHandler(int successLimitBytes, int errorLimitBytes) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var limit = response.IsSuccessStatusCode ? successLimitBytes : errorLimitBytes;
            if (response.Content.Headers.ContentLength is long declaredLength && declaredLength > limit)
            {
                var statusCode = response.StatusCode;
                response.Dispose();
                throw new UpstreamResponseLimitException(statusCode);
            }

            var originalContent = response.Content;
            var bytes = await ReadAtMostAsync(originalContent, limit + 1, cancellationToken);
            if (bytes.Length > limit)
            {
                var statusCode = response.StatusCode;
                response.Dispose();
                throw new UpstreamResponseLimitException(statusCode);
            }

            var replacement = new ByteArrayContent(bytes);
            foreach (var header in originalContent.Headers)
            {
                replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            response.Content = replacement;
            originalContent.Dispose();
            return response;
        }

        private static async Task<byte[]> ReadAtMostAsync(
            HttpContent content,
            int maxBytes,
            CancellationToken cancellationToken)
        {
            await using var stream = await content.ReadAsStreamAsync(cancellationToken);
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
    }
}

public sealed class ProviderOutboundClientFactory(
    OutboundHttpClientFactory clients,
    ProviderConnectionScope connections,
    IConfiguration configuration,
    EgressPolicyOptions policy) : IProviderOutboundClientFactory
{
    public HttpClient CreateClient(LlmProviderKind provider, string targetUrl)
    {
        var connection = connections.Current
            ?? throw new InvalidOperationException("Provider outbound access requires an atomic runtime connection.");
        if (connection.Provider != provider)
        {
            throw new ProviderOriginPolicyException("The provider outbound scope did not match the requested provider.");
        }
        var target = ProviderOriginPolicy.ParseAbsoluteHttpUri(targetUrl);
        var connectionOrigin = ProviderOriginPolicy.GetCanonicalOrigin(connection.BaseUrl);
        if (!string.Equals(ProviderOriginPolicy.GetCanonicalOrigin(targetUrl), connectionOrigin, StringComparison.Ordinal))
        {
            throw new ProviderOriginPolicyException("The provider request attempted to leave its credential-bound origin.");
        }

        var allowedOrigins = ProviderOriginPolicy.ReadAllowedOrigins(configuration);
        var defaultOrigin = ProviderOriginPolicy.GetCanonicalOrigin(
            ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(provider));
        var allowSpecial = allowedOrigins.Contains(connectionOrigin)
            || (ProviderOriginPolicy.SupportsOptionalCredentials(provider)
                && string.Equals(connectionOrigin, defaultOrigin, StringComparison.Ordinal)
                && string.IsNullOrWhiteSpace(connection.ApiKey));
        return clients.Create(
            target,
            allowSpecial,
            LlmHttpClientPolicy.ResolveTimeout(configuration, provider),
            policy.ProviderBodyBytes,
            useProviderCaBundle: true);
    }
}
