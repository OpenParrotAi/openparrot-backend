using OpenParrot.Shared.Configuration;

namespace OpenParrot.Egress.Services;

public sealed class EgressPolicyOptions
{
    public EgressPolicyOptions(IConfiguration configuration)
    {
        const string root = "OpenParrot:Limits:Egress";
        RequestBodyBytes = Read64(configuration, $"{root}:RequestBodyBytes");
        ErrorBodyBytes = Read(configuration, $"{root}:ErrorBodyBytes");
        ProviderBodyBytes = Read(configuration, $"{root}:ProviderBodyBytes");
        DiscoveryBodyBytes = Read(configuration, $"{root}:DiscoveryBodyBytes");
        WebFetchBodyBytes = Read(configuration, $"{root}:WebFetchBodyBytes");
        WebFetchRedirectLimit = Read(configuration, $"{root}:WebFetchRedirectLimit", 0, 20);
        WebFetchTimeoutSeconds = Read(configuration, $"{root}:WebFetchTimeoutSeconds", 1, 300);
        ConnectTimeoutSeconds = Read(configuration, $"{root}:ConnectTimeoutSeconds", 1, 120);
        MaximumResponseHeadersKiB = Read(configuration, $"{root}:MaximumResponseHeadersKiB", 1, 1024);
        MaximumConnectionsPerServer = Read(configuration, $"{root}:MaximumConnectionsPerServer", 1, 10_000);
        PooledConnectionLifetimeSeconds = Read(configuration, $"{root}:PooledConnectionLifetimeSeconds", 1, 3600);
        PooledConnectionIdleSeconds = Read(configuration, $"{root}:PooledConnectionIdleSeconds", 1, 3600);
        EmailAttachmentBytes = Read(configuration, $"{root}:EmailAttachmentBytes");
        EmailMessageBytes = Read(configuration, $"{root}:EmailMessageBytes");
        TelegramApiBodyBytes = Read(configuration, $"{root}:TelegramApiBodyBytes");
        TelegramFileBodyBytes = Read(configuration, $"{root}:TelegramFileBodyBytes");
        TelegramAttachmentBytes = Read(configuration, $"{root}:TelegramAttachmentBytes");
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{root}:ErrorBodyBytes", ErrorBodyBytes, $"{root}:ProviderBodyBytes", ProviderBodyBytes);
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{root}:EmailAttachmentBytes", EmailAttachmentBytes, $"{root}:EmailMessageBytes", EmailMessageBytes);
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{root}:TelegramAttachmentBytes", TelegramAttachmentBytes, $"{root}:TelegramFileBodyBytes", TelegramFileBodyBytes);
    }

    public long RequestBodyBytes { get; }
    public int ErrorBodyBytes { get; }
    public int ProviderBodyBytes { get; }
    public int DiscoveryBodyBytes { get; }
    public int WebFetchBodyBytes { get; }
    public int WebFetchRedirectLimit { get; }
    public int WebFetchTimeoutSeconds { get; }
    public int ConnectTimeoutSeconds { get; }
    public int MaximumResponseHeadersKiB { get; }
    public int MaximumConnectionsPerServer { get; }
    public int PooledConnectionLifetimeSeconds { get; }
    public int PooledConnectionIdleSeconds { get; }
    public int EmailAttachmentBytes { get; }
    public int EmailMessageBytes { get; }
    public int TelegramApiBodyBytes { get; }
    public int TelegramFileBodyBytes { get; }
    public int TelegramAttachmentBytes { get; }

    private static int Read(IConfiguration c, string key, int minimum = 1, int maximum = int.MaxValue) =>
        OpenParrotPolicyConfiguration.RequiredInt32(c, key, minimum, maximum);
    private static long Read64(IConfiguration c, string key) => OpenParrotPolicyConfiguration.RequiredInt64(c, key);
}
