using System.Collections.Concurrent;
using System.Formats.Asn1;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace OpenParrot.Shared.Security;

public static class OpenParrotInternalMeshTls
{
    private const string ConfigRoot = "OpenParrot:Security:InternalMesh";
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    public const string ClientCertificatePrincipalItemKey = "OpenParrot.InternalMesh.ClientCertificatePrincipal";

    private static readonly ConcurrentDictionary<string, X509Certificate2> CertificateCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, X509Certificate2Collection> TrustedRootCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> KnownServiceCertificateThumbprintCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> ConnectionPrincipalCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> ConnectionHandshakeDiagnosticsCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> ConnectionTrustedClientCertificateCache = new(StringComparer.Ordinal);

    public static bool Enabled(IConfiguration config)
    {
        var raw = config[$"{ConfigRoot}:Enabled"];
        return bool.TryParse(raw, out var enabled) && enabled;
    }

    public static string? ServerCertificatePath(IConfiguration config) => Normalize(config[$"{ConfigRoot}:ServerCertificatePath"]);

    public static string? ServerCertificatePassword(IConfiguration config) => Normalize(config[$"{ConfigRoot}:ServerCertificatePassword"]);

    public static string? ClientCertificatePath(IConfiguration config) => Normalize(config[$"{ConfigRoot}:ClientCertificatePath"]);

    public static string? ClientCertificatePassword(IConfiguration config) => Normalize(config[$"{ConfigRoot}:ClientCertificatePassword"]);

    public static string? TrustedCaCertificatePath(IConfiguration config) => Normalize(config[$"{ConfigRoot}:TrustedCaCertificatePath"]);

    public static void ConfigureServer(WebApplicationBuilder builder)
    {
        if (!Enabled(builder.Configuration))
        {
            return;
        }

        X509Certificate2 ServerCertificate() => LoadRequiredCertificate(
            MeshCertificateGeneration.Resolve(ServerCertificatePath(builder.Configuration)),
            ServerCertificatePassword(builder.Configuration),
            $"{ConfigRoot}:ServerCertificatePath");
        _ = ServerCertificate(); // Reject a missing or mismatched key at startup.
        var trustedRoots = LoadTrustedRoots(builder.Configuration);

        builder.WebHost.ConfigureKestrel((_, options) =>
        {
            options.ListenAnyIP(ResolveHttpsPort(builder.Configuration), listenOptions =>
            {
                listenOptions.UseHttps(new TlsHandshakeCallbackOptions
                {
                    OnConnection = context => new ValueTask<SslServerAuthenticationOptions>(CreateServerAuthenticationOptions(
                        context.Connection.ConnectionId,
                        context.Connection.ConnectionClosed,
                        ServerCertificate(),
                        trustedRoots,
                        builder.Configuration))
                });
            });
        });
    }

    public static IHttpClientBuilder AddInternalHttpClient(IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddTransient<InternalServiceAuthorizationHandler>();

        return services.AddHttpClient(OpenParrotSecurity.InternalClientName, (provider, client) =>
            {
                var configuration = provider.GetRequiredService<IConfiguration>();
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue<int?>("OpenParrot:InternalHttpTimeoutSeconds") ?? 100, 1, 3600));
            })
            .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
                CreatePrimaryHandler(serviceProvider.GetRequiredService<IConfiguration>()))
            .AddHttpMessageHandler<InternalServiceAuthorizationHandler>();
    }

    public static HttpMessageHandler CreatePrimaryHandler(IConfiguration config)
    {
        if (!Enabled(config))
        {
            return new HttpClientHandler();
        }

        var path = ClientCertificatePath(config);
        if (MeshCertificateGeneration.Current(path) is not null)
        {
            return new MeshCertificateGeneration(path!, file => CreateClientHandler(config, file));
        }

        return CreateClientHandler(config, path);
    }

    private static HttpClientHandler CreateClientHandler(IConfiguration config, string? path)
    {
        var handler = new HttpClientHandler();

        var trustedRoots = LoadTrustedRoots(config);
        var clientCertificate = LoadRequiredCertificate(
            path,
            ClientCertificatePassword(config),
            $"{ConfigRoot}:ClientCertificatePath");

        handler.ClientCertificates.Add(clientCertificate);
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, sslPolicyErrors) =>
        {
            if (certificate is null || IsCertificateRevoked(certificate, config))
            {
                return false;
            }

            var nameErrors = sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors;
            if (nameErrors != SslPolicyErrors.None)
            {
                return false;
            }

            return ValidateCertificateForPurpose(certificate, trustedRoots, ServerAuthenticationOid);
        };

        return handler;
    }

    public static bool ValidateCallerCertificate(HttpContext httpContext, IConfiguration config, string? expectedPrincipalName, out string? error)
    {
        error = null;
        if (!Enabled(config))
        {
            return true;
        }

        X509Certificate2? certificate;
        try
        {
            certificate = GetClientCertificate(httpContext);
        }
        catch (CryptographicException)
        {
            error = "The presented client certificate could not be inspected.";
            return false;
        }

        if (certificate is null)
        {
            error = "A trusted client certificate is required for internal service authentication.";
            return false;
        }

        if (!TryResolveValidatedClientCertificatePrincipal(certificate, config, out var resolvedPrincipalName, out error)
            || string.IsNullOrWhiteSpace(resolvedPrincipalName))
        {
            return false;
        }

        var validatedPrincipalName = TryGetValidatedPrincipal(httpContext);
        if (!string.IsNullOrWhiteSpace(validatedPrincipalName)
            && !string.Equals(validatedPrincipalName, resolvedPrincipalName, StringComparison.OrdinalIgnoreCase))
        {
            error = "Validated client certificate identity does not match the presented certificate.";
            return false;
        }

        var requestPrincipalName = httpContext.Items.TryGetValue(ClientCertificatePrincipalItemKey, out var principalValue)
            ? principalValue as string
            : null;
        if (!string.IsNullOrWhiteSpace(requestPrincipalName)
            && !string.Equals(requestPrincipalName, resolvedPrincipalName, StringComparison.OrdinalIgnoreCase))
        {
            error = "Resolved client certificate identity does not match the request principal state.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedPrincipalName)
            && !string.Equals(resolvedPrincipalName, expectedPrincipalName, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Client certificate identity does not match internal service principal '{expectedPrincipalName}'.";
            return false;
        }

        httpContext.Items[ClientCertificatePrincipalItemKey] = resolvedPrincipalName;
        return true;
    }

    public static bool TryResolveCallerServicePrincipal(HttpContext httpContext, IConfiguration config, out string? principalName, out string? error)
    {
        principalName = null;
        if (!Enabled(config))
        {
            error = "Internal mesh mTLS must be enabled for certificate-based internal service authentication.";
            return false;
        }

        X509Certificate2? certificate;
        try
        {
            certificate = GetClientCertificate(httpContext);
        }
        catch (CryptographicException)
        {
            error = "The presented client certificate could not be inspected.";
            return false;
        }

        if (certificate is null)
        {
            error = "A trusted client certificate is required for internal service authentication.";
            return false;
        }

        if (!TryResolveValidatedClientCertificatePrincipal(certificate, config, out principalName, out error)
            || string.IsNullOrWhiteSpace(principalName))
        {
            return false;
        }

        var validatedPrincipalName = TryGetValidatedPrincipal(httpContext);
        if (!string.IsNullOrWhiteSpace(validatedPrincipalName)
            && !string.Equals(validatedPrincipalName, principalName, StringComparison.OrdinalIgnoreCase))
        {
            error = "Validated client certificate identity does not match the presented certificate.";
            principalName = null;
            return false;
        }

        var middlewarePrincipalName = httpContext.Items.TryGetValue(ClientCertificatePrincipalItemKey, out var principalValue)
            ? principalValue as string
            : null;
        if (!string.IsNullOrWhiteSpace(middlewarePrincipalName)
            && !string.Equals(middlewarePrincipalName, principalName, StringComparison.OrdinalIgnoreCase))
        {
            error = "Resolved client certificate identity does not match the request principal state.";
            principalName = null;
            return false;
        }

        httpContext.Items[ClientCertificatePrincipalItemKey] = principalName;
        error = null;
        return true;
    }

    public static bool HasValidatedClientCertificate(HttpContext httpContext)
    {
        var connectionId = httpContext.Connection.Id;
        return !string.IsNullOrWhiteSpace(connectionId)
            && ConnectionTrustedClientCertificateCache.TryGetValue(connectionId, out var validated)
            && validated;
    }

    /// <summary>Returns the SHA-256 binding for the request's client certificate.</summary>
    public static bool TryGetClientCertificateBinding(HttpContext httpContext, out string? binding)
    {
        binding = null;
        try
        {
            var certificate = GetClientCertificate(httpContext);
            if (certificate is null)
            {
                return false;
            }

            var hash = SHA256.HashData(certificate.RawData);
            binding = Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
            return false;
        }
    }

    public static bool MatchesClientCertificateBinding(HttpContext httpContext, string? expectedBinding)
    {
        if (string.IsNullOrWhiteSpace(expectedBinding)
            || !TryGetClientCertificateBinding(httpContext, out var actualBinding)
            || string.IsNullOrWhiteSpace(actualBinding))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(actualBinding),
            System.Text.Encoding.ASCII.GetBytes(expectedBinding));
    }

    public static bool MatchesServicePrincipal(X509Certificate2 certificate, string principalName)
    {
        var resolvedPrincipal = ResolveServicePrincipal(certificate);
        return !string.IsNullOrWhiteSpace(resolvedPrincipal)
            && string.Equals(resolvedPrincipal, principalName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesServicePrincipal(X509Certificate2 certificate, IConfiguration config, string principalName)
    {
        var resolvedPrincipal = ResolveServicePrincipal(certificate, config);
        if (!string.IsNullOrWhiteSpace(resolvedPrincipal))
        {
            return string.Equals(resolvedPrincipal, principalName, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static string? ResolveServicePrincipal(X509Certificate2 certificate)
    {
        try
        {
            var principals = ResolveServicePrincipals(ReadSubjectAlternativeNames(certificate));
            return principals.Count == 1 ? principals[0] : null;
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException)
        {
            return null;
        }
    }

    public static string? ResolveServicePrincipal(X509Certificate2 certificate, IConfiguration config)
    {
        string? thumbprintPrincipal = null;
        var thumbprint = GetThumbprintOrNull(certificate);
        if (!string.IsNullOrWhiteSpace(thumbprint))
        {
            var knownCertificates = LoadKnownServiceCertificateThumbprints(config);
            knownCertificates.TryGetValue(thumbprint, out thumbprintPrincipal);
        }

        IReadOnlyList<string> sanPrincipals;
        try
        {
            sanPrincipals = ResolveServicePrincipals(ReadSubjectAlternativeNames(certificate));
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException)
        {
            return null;
        }

        if (sanPrincipals.Count > 1)
        {
            return null;
        }

        var sanPrincipal = sanPrincipals.Count == 1 ? sanPrincipals[0] : null;
        if (!string.IsNullOrWhiteSpace(thumbprintPrincipal)
            && !string.IsNullOrWhiteSpace(sanPrincipal)
            && !string.Equals(thumbprintPrincipal, sanPrincipal, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return thumbprintPrincipal ?? sanPrincipal;
    }

    private static IReadOnlyList<string> ResolveServicePrincipals(IEnumerable<string> certificateNames)
    {
        return certificateNames
            .Select(OpenParrotServicePrincipals.ResolveFromCertificateName)
            .OfType<string>()
            .Where(static principal => !string.IsNullOrWhiteSpace(principal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToArray();
    }

    private static bool TryResolveValidatedClientCertificatePrincipal(
        X509Certificate2 certificate,
        IConfiguration config,
        out string? principalName,
        out string? error)
    {
        X509Certificate2Collection trustedRoots;
        try
        {
            trustedRoots = LoadTrustedRoots(config);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or IOException or InvalidOperationException)
        {
            principalName = null;
            error = "The internal mesh trust configuration could not be loaded.";
            return false;
        }

        return TryValidateClientCertificate(certificate, config, trustedRoots, out principalName, out error);
    }

    private static bool TryValidateClientCertificate(
        X509Certificate2 certificate,
        IConfiguration config,
        X509Certificate2Collection trustedRoots,
        out string? principalName,
        out string? error)
    {
        principalName = null;

        if (!IsCertificateCurrentlyValid(certificate))
        {
            error = "The presented client certificate is expired or not yet valid.";
            return false;
        }

        if (!HasEnhancedKeyUsage(certificate, ClientAuthenticationOid))
        {
            error = "The presented client certificate is not valid for TLS client authentication.";
            return false;
        }

        if (IsCertificateRevoked(certificate, config))
        {
            error = "The presented client certificate has been revoked.";
            return false;
        }

        try
        {
            if (!ValidateCertificateForPurpose(certificate, trustedRoots, ClientAuthenticationOid))
            {
                error = "The presented client certificate is not trusted by the internal mesh CA.";
                return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            error = "The presented client certificate could not be validated.";
            return false;
        }

        principalName = ResolveServicePrincipal(certificate, config);
        if (string.IsNullOrWhiteSpace(principalName))
        {
            var presentedIdentities = FormatPresentedNames(certificate);
            error = string.IsNullOrWhiteSpace(presentedIdentities)
                ? "The presented client certificate does not identify exactly one known internal service principal."
                : $"The presented client certificate does not identify exactly one known internal service principal. Presented identities: {presentedIdentities}.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsCertificateCurrentlyValid(X509Certificate2 certificate)
    {
        try
        {
            var now = DateTime.UtcNow;
            return now >= certificate.NotBefore.ToUniversalTime()
                && now <= certificate.NotAfter.ToUniversalTime();
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool HasEnhancedKeyUsage(X509Certificate2 certificate, string requiredOid)
    {
        try
        {
            foreach (var extension in certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>())
            {
                return extension.EnhancedKeyUsages
                    .Cast<Oid>()
                    .Any(oid => string.Equals(oid.Value, requiredOid, StringComparison.Ordinal));
            }
        }
        catch (CryptographicException)
        {
        }

        return false;
    }

    private static bool IsCertificateRevoked(X509Certificate2 certificate, IConfiguration config)
    {
        var thumbprint = NormalizeThumbprint(GetThumbprintOrNull(certificate));
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return true;
        }

        var configuredValues = new List<string?>
        {
            config[$"{ConfigRoot}:RevokedCertificateThumbprints"]
        };
        configuredValues.AddRange(
            config.GetSection($"{ConfigRoot}:RevokedCertificateThumbprints")
                .GetChildren()
                .Select(static child => child.Value));

        return configuredValues
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(static value => value!.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(NormalizeThumbprint)
            .Any(revoked => string.Equals(revoked, thumbprint, StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeThumbprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return new string(value.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
    }

    public static void UseClientCertificatePrincipalResolution(WebApplication app)
    {
        app.Use(async (httpContext, next) =>
        {
            if (httpContext.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            try
            {
                var certificate = Enabled(app.Configuration)
                    ? await httpContext.Connection.GetClientCertificateAsync(httpContext.RequestAborted)
                    : null;
                if (certificate is not null)
                {
                    if (TryResolveValidatedClientCertificatePrincipal(
                            certificate,
                            app.Configuration,
                            out var principalName,
                            out _)
                        && !string.IsNullOrWhiteSpace(principalName))
                    {
                        httpContext.Items[ClientCertificatePrincipalItemKey] = principalName;
                    }
                }
            }
            catch (CryptographicException)
            {
            }

            await next();
        });
    }

    private static IReadOnlyList<string> GetPresentedNames(X509Certificate2 certificate)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var platformName in ReadPlatformResolvedNames(certificate))
        {
            AddIfPresent(names, platformName);
        }

        foreach (var subjectAlternativeName in ReadSubjectAlternativeNames(certificate))
        {
            AddIfPresent(names, subjectAlternativeName);
        }

        foreach (var commonName in ReadCommonNames(certificate))
        {
            AddIfPresent(names, commonName);
        }

        return names.ToArray();
    }

    private static IEnumerable<string> ReadPlatformResolvedNames(X509Certificate2 certificate)
    {
        string? dnsName;
        try
        {
            dnsName = certificate.GetNameInfo(X509NameType.DnsName, forIssuer: false);
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
            dnsName = null;
        }

        if (!string.IsNullOrWhiteSpace(dnsName))
        {
            yield return dnsName;
        }

        string? simpleName;
        try
        {
            simpleName = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
            simpleName = null;
        }

        if (!string.IsNullOrWhiteSpace(simpleName))
        {
            yield return simpleName;
        }
    }

    private static IEnumerable<string> ReadSubjectAlternativeNames(X509Certificate2 certificate)
    {
        X509ExtensionCollection extensions;
        try
        {
            extensions = certificate.Extensions;
        }
        catch (CryptographicException)
        {
            yield break;
        }

        var extension = extensions["2.5.29.17"];
        if (extension is null)
        {
            yield break;
        }

        byte[] rawData;
        try
        {
            rawData = extension.RawData;
        }
        catch (CryptographicException)
        {
            yield break;
        }

        var reader = new AsnReader(rawData, AsnEncodingRules.DER);
        var sequence = reader.ReadSequence();
        while (sequence.HasData)
        {
            var tag = sequence.PeekTag();
            if (tag.HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 2)))
            {
                yield return sequence.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 2));
                continue;
            }

            sequence.ReadEncodedValue();
        }
    }

    private static IEnumerable<string> ReadCommonNames(X509Certificate2 certificate)
    {
        string? subject;
        try
        {
            subject = certificate.Subject;
        }
        catch (CryptographicException)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(subject))
        {
            yield break;
        }

        foreach (var segment in subject.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
            {
                yield return segment[3..].Trim();
            }
        }
    }

    private static void AddIfPresent(ISet<string> names, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            names.Add(value.Trim());
        }
    }

    private static string? FormatPresentedNames(X509Certificate2 certificate)
    {
        try
        {
            var names = GetPresentedNames(certificate);
            return names.Count == 0 ? null : string.Join(", ", names);
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException)
        {
            return null;
        }
    }

    private static string? DescribeCertificate(X509Certificate2 certificate)
    {
        string? subject;
        try
        {
            subject = certificate.Subject;
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
            subject = null;
        }

        string? thumbprint;
        try
        {
            thumbprint = certificate.Thumbprint;
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
            thumbprint = null;
        }

        if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(subject))
        {
            return $"thumbprint={thumbprint}";
        }

        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return $"subject={subject}";
        }

        return $"subject={subject}; thumbprint={thumbprint}";
    }

    private static string? DescribeCertificateDiagnostics(X509Certificate2 originalCertificate, X509Certificate2 inspectableCertificate, bool ownsInspectableCertificate)
    {
        var parts = new List<string>();

        try
        {
            parts.Add($"originalType={originalCertificate.GetType().FullName}");
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
        }

        try
        {
            parts.Add($"originalRawDataLength={originalCertificate.RawData.Length}");
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
            parts.Add("originalRawDataLength=unavailable");
        }

        if (ownsInspectableCertificate)
        {
            var inspectableDescription = DescribeCertificate(inspectableCertificate);
            if (!string.IsNullOrWhiteSpace(inspectableDescription))
            {
                parts.Add($"rehydrated={inspectableDescription}");
            }
        }

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static string? DescribeConnectionDiagnostics(HttpContext httpContext)
    {
        var connectionId = httpContext.Connection.Id;
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return null;
        }

        var hasCachedPrincipal = ConnectionPrincipalCache.TryGetValue(connectionId, out var cachedPrincipal);
        var hasHandshakeDiagnostics = ConnectionHandshakeDiagnosticsCache.TryGetValue(connectionId, out var handshakeDiagnostics);
        if (hasHandshakeDiagnostics)
        {
            return hasCachedPrincipal
                ? $"connectionId={connectionId}, cachedPrincipal={cachedPrincipal}, handshake={handshakeDiagnostics}"
                : $"connectionId={connectionId}, cachedPrincipal=missing, handshake={handshakeDiagnostics}";
        }

        return hasCachedPrincipal
            ? $"connectionId={connectionId}, cachedPrincipal={cachedPrincipal}"
            : $"connectionId={connectionId}, cachedPrincipal=missing";
    }

    private static SslServerAuthenticationOptions CreateServerAuthenticationOptions(
        string connectionId,
        CancellationToken connectionClosed,
        X509Certificate2 serverCertificate,
        X509Certificate2Collection trustedRoots,
        IConfiguration configuration)
    {
        return new SslServerAuthenticationOptions
        {
            ServerCertificate = serverCertificate,
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is null)
                {
                    RememberHandshakeDiagnostics(connectionId, "clientCertificate=null", connectionClosed);
                    return false;
                }

                using var certificate2 = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                if (!TryValidateClientCertificate(
                        certificate2,
                        configuration,
                        trustedRoots,
                        out var principalName,
                        out var validationError)
                    || string.IsNullOrWhiteSpace(principalName))
                {
                    var presentedNames = FormatPresentedNames(certificate2);
                    var description = DescribeCertificate(certificate2);
                    RememberHandshakeDiagnostics(
                        connectionId,
                        $"validation=failed, reason={validationError ?? "unknown"}, names={presentedNames ?? "none"}, certificate={description ?? "none"}",
                        connectionClosed);
                    return false;
                }

                RememberValidatedPrincipal(connectionId, principalName, connectionClosed);
                RememberTrustedClientCertificate(connectionId, connectionClosed);
                RememberHandshakeDiagnostics(connectionId, $"principal={principalName}", connectionClosed);
                return true;
            }
        };
    }

    private static int ResolveHttpsPort(IConfiguration configuration)
    {
        var urls = configuration["ASPNETCORE_URLS"];
        if (!string.IsNullOrWhiteSpace(urls))
        {
            foreach (var candidate in urls.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (!candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var separatorIndex = candidate.LastIndexOf(':');
                if (separatorIndex >= 0 && int.TryParse(candidate[(separatorIndex + 1)..], out var port))
                {
                    return port;
                }
            }
        }

        return 8443;
    }

    private static void RememberValidatedPrincipal(string connectionId, string principalName, CancellationToken connectionClosed)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        ConnectionPrincipalCache[connectionId] = principalName;
        connectionClosed.Register(static state =>
        {
            var connectionId = (string)state!;
            ConnectionPrincipalCache.TryRemove(connectionId, out _);
        }, connectionId);
    }

    private static void RememberTrustedClientCertificate(string connectionId, CancellationToken connectionClosed)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        ConnectionTrustedClientCertificateCache[connectionId] = true;
        connectionClosed.Register(static state =>
        {
            var connectionId = (string)state!;
            ConnectionTrustedClientCertificateCache.TryRemove(connectionId, out _);
        }, connectionId);
    }

    private static void RememberHandshakeDiagnostics(string connectionId, string diagnostics, CancellationToken connectionClosed)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        ConnectionHandshakeDiagnosticsCache[connectionId] = diagnostics;
        connectionClosed.Register(static state =>
        {
            var connectionId = (string)state!;
            ConnectionHandshakeDiagnosticsCache.TryRemove(connectionId, out _);
        }, connectionId);
    }

    private static string? TryGetValidatedPrincipal(HttpContext httpContext)
    {
        var connectionId = httpContext.Connection.Id;
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return null;
        }

        return ConnectionPrincipalCache.TryGetValue(connectionId, out var principalName)
            ? principalName
            : null;
    }

    private static X509Certificate2Collection LoadTrustedRoots(IConfiguration config)
    {
        var trustedCaPath = TrustedCaCertificatePath(config)
            ?? throw new InvalidOperationException($"{ConfigRoot}:TrustedCaCertificatePath must be configured when internal mesh mTLS is enabled.");
        return TrustedRootCache.GetOrAdd(trustedCaPath, path =>
        {
            var collection = new X509Certificate2Collection();
            if (MeshCertificateGeneration.Current(path) is not null)
            {
                collection.ImportFromPemFile(path);
                if (collection.Count is < 1 or > 2)
                    throw new CryptographicException("Expected a mesh root and optional intermediate.");
            }
            else
            {
                collection.Add(LoadCertificate(path, password: null));
            }
            return collection;
        });
    }

    private static X509Certificate2 LoadRequiredCertificate(string? path, string? password, string settingName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"{settingName} must be configured when internal mesh mTLS is enabled.");
        }

        return LoadCertificate(path, password, requirePrivateKey: true);
    }

    private static IReadOnlyDictionary<string, string> LoadKnownServiceCertificateThumbprints(IConfiguration config)
    {
        var certificateDirectory = ResolveCertificateDirectory(config);
        if (string.IsNullOrWhiteSpace(certificateDirectory))
        {
            return EmptyThumbprintMap.Instance;
        }

        return KnownServiceCertificateThumbprintCache.GetOrAdd(certificateDirectory, static directory =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var serviceName in OpenParrotServicePrincipals.CertificateIdentities)
            {
                var certificatePath = Path.Combine(
                    directory,
                    $"{OpenParrotServicePrincipals.CertificateFileName(serviceName)}.crt");
                if (!File.Exists(certificatePath))
                {
                    continue;
                }

                var certificate = LoadCertificate(certificatePath, password: null);
                var thumbprint = GetThumbprintOrNull(certificate);
                if (!string.IsNullOrWhiteSpace(thumbprint))
                {
                    map[thumbprint] = serviceName;
                }
            }

            return map;
        });
    }

    private static string? ResolveCertificateDirectory(IConfiguration config)
    {
        return GetDirectoryPath(MeshCertificateGeneration.Resolve(TrustedCaCertificatePath(config)))
            ?? GetDirectoryPath(ServerCertificatePath(config))
            ?? GetDirectoryPath(ClientCertificatePath(config));
    }

    private static string? GetDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return Path.GetDirectoryName(Path.GetFullPath(path));
    }

    private static X509Certificate2 LoadCertificate(string path, string? password, bool requirePrivateKey = false)
    {
        var fullPath = Path.GetFullPath(path);
        var keyPath = requirePrivateKey && HasPemCertificateExtension(fullPath)
            ? ResolvePrivateKeyPath(fullPath)
            : null;
        var cacheKey = $"{fullPath}|{password}|{requirePrivateKey}|{keyPath}";
        return CertificateCache.GetOrAdd(cacheKey, _ =>
        {
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"Certificate file '{fullPath}' was not found.", fullPath);
            }

            if (!string.IsNullOrWhiteSpace(keyPath))
            {
                if (!File.Exists(keyPath))
                {
                    throw new FileNotFoundException($"Private key file '{keyPath}' was not found for certificate '{fullPath}'.", keyPath);
                }

                return X509Certificate2.CreateFromPemFile(fullPath, keyPath);
            }

            return string.IsNullOrWhiteSpace(password)
                ? X509CertificateLoader.LoadCertificateFromFile(fullPath)
                : X509CertificateLoader.LoadPkcs12FromFile(fullPath, password, X509KeyStorageFlags.EphemeralKeySet);
        });
    }

    private static bool HasPemCertificateExtension(string path)
    {
        return string.Equals(Path.GetExtension(path), ".crt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetExtension(path), ".pem", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolvePrivateKeyPath(string certificatePath)
    {
        return Path.ChangeExtension(certificatePath, ".key");
    }

    private static X509Certificate2 GetInspectableCertificate(X509Certificate2 certificate, out bool ownsClone)
    {
        try
        {
            var rawData = certificate.RawData;
            if (rawData.Length > 0)
            {
                ownsClone = true;
                return X509CertificateLoader.LoadCertificate(rawData);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
        }

        ownsClone = false;
        return certificate;
    }

    private static X509Certificate2? GetClientCertificate(HttpContext httpContext)
    {
        var certificate = httpContext.Connection.ClientCertificate;
        if (certificate is not null)
        {
            return certificate;
        }

        return httpContext.Connection.GetClientCertificateAsync(httpContext.RequestAborted).GetAwaiter().GetResult();
    }

    private static bool ValidateCertificateForPurpose(
        X509Certificate certificate,
        X509Certificate2Collection trustedRoots,
        string requiredEnhancedKeyUsageOid)
    {
        using var certificate2 = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        if (!IsCertificateCurrentlyValid(certificate2)
            || !HasEnhancedKeyUsage(certificate2, requiredEnhancedKeyUsageOid))
        {
            return false;
        }

        using var chain = new X509Chain();
        // The private mesh CA does not publish an online CRL/OCSP endpoint.
        // Callers enforce the SHA-256 denylist before chain validation, and
        // newly generated leaves are intentionally short-lived.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(requiredEnhancedKeyUsageOid));

        // Only the first certificate is a trust anchor. The issuer must chain to it.
        chain.ChainPolicy.CustomTrustStore.Add(trustedRoots[0]);
        chain.ChainPolicy.ExtraStore.AddRange(trustedRoots);

        return chain.Build(certificate2);
    }

    private static string? GetThumbprintOrNull(X509Certificate2 certificate)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(certificate.RawData));
        }
        catch (Exception ex) when (ex is CryptographicException or NullReferenceException)
        {
            return null;
        }
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static class EmptyThumbprintMap
    {
        public static IReadOnlyDictionary<string, string> Instance { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }
}
