using System.Net;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ProviderOriginPolicyTests
{
    [Theory]
    [InlineData("HTTPS://BÜCHER.example:443/v1/models?tenant=1", "https://xn--bcher-kva.example")]
    [InlineData("https://Example.COM.:8443/a", "https://example.com:8443")]
    [InlineData("http://[2001:db8::1]:80/path", "http://[2001:db8::1]")]
    [InlineData("http://example.com:8080", "http://example.com:8080")]
    public void CanonicalOrigin_NormalizesSchemeIdnHostAndEffectivePort(string value, string expected)
    {
        Assert.Equal(expected, ProviderOriginPolicy.GetCanonicalOrigin(value));
    }

    [Fact]
    public void OriginsMatch_AllowsPathChangesButNotPortChanges()
    {
        Assert.True(ProviderOriginPolicy.OriginsMatch(
            LlmProviderKind.OpenAI,
            "https://api.example.test/v1/chat/completions",
            "https://API.example.test:443/another/path"));
        Assert.False(ProviderOriginPolicy.OriginsMatch(
            LlmProviderKind.OpenAI,
            "https://api.example.test/v1",
            "https://api.example.test:8443/v1"));
    }

    [Fact]
    public void CustomProviderOrigin_RequiresExactCanonicalAllowlistMatch()
    {
        var config = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = "https://models.example.test:8443"
        });

        Assert.True(ProviderOriginPolicy.IsProviderOriginApproved(
            LlmProviderKind.OpenAI,
            "https://MODELS.example.test:8443/v1/chat/completions",
            config));
        Assert.False(ProviderOriginPolicy.IsProviderOriginApproved(
            LlmProviderKind.OpenAI,
            "https://models.example.test/v1/chat/completions",
            config));
        Assert.False(ProviderOriginPolicy.IsProviderOriginApproved(
            LlmProviderKind.OpenAI,
            "http://models.example.test:8443/v1/chat/completions",
            config));
    }

    [Fact]
    public void ConfiguredProviderDefault_IsStillCustomAndMustBeAllowlisted()
    {
        var config = BuildConfiguration(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:OpenAI:BaseUrl"] = "https://proxy.example.test/v1/chat/completions"
        });

        Assert.False(ProviderOriginPolicy.IsProviderOriginApproved(LlmProviderKind.OpenAI, null, config));
    }

    [Fact]
    public void InvalidAllowlistEntry_IsRejected()
    {
        var config = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = "https://safe.example.test,not-a-url"
        });

        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.ReadAllowedOrigins(config));
    }

    [Theory]
    [InlineData("https://safe.example.test/v1")]
    [InlineData("https://safe.example.test?tenant=one")]
    public void AllowlistEntries_MustBeOriginsRatherThanUrls(string value)
    {
        var config = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = value
        });

        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.ReadAllowedOrigins(config));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("100.100.100.200")]
    [InlineData("169.254.169.254")]
    [InlineData("172.31.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fc00::1")]
    [InlineData("fec0::1")]
    [InlineData("fe80::1")]
    [InlineData("2001:db8::1")]
    [InlineData("3fff::1")]
    [InlineData("4000::1")]
    [InlineData("1000::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void DeniedAddressClasses_AreRejected(string value)
    {
        Assert.True(OutboundAddressPolicy.IsDenied(IPAddress.Parse(value)));
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("2606:4700:4700::1111")]
    public void PublicAddresses_AreAllowed(string value)
    {
        Assert.False(OutboundAddressPolicy.IsDenied(IPAddress.Parse(value)));
    }

    [Fact]
    public void MixedDnsAnswerSet_IsRejectedInFull()
    {
        var addresses = new[] { IPAddress.Parse("1.1.1.1"), IPAddress.Parse("127.0.0.1") };

        Assert.Throws<ProviderOriginPolicyException>(() => OutboundAddressPolicy.EnsureAllAllowed(addresses));
    }

    [Theory]
    [InlineData(LlmProviderKind.Ollama, "http://ollama.example.test:11434/api")]
    [InlineData(LlmProviderKind.LMStudio, "http://lmstudio.example.test:1234/v1")]
    public void CredentialedHttpRequiresTwoExactOriginApprovals(
        LlmProviderKind provider,
        string baseUrl)
    {
        var origin = ProviderOriginPolicy.GetCanonicalOrigin(baseUrl);
        var noException = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = origin
        });
        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.EnsureCredentialTransport(
            provider,
            baseUrl,
            hasCredential: true,
            noException));

        var insecureOnly = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.InsecureCredentialOriginsConfigurationKey] = origin
        });
        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.EnsureCredentialTransport(
            provider,
            baseUrl,
            hasCredential: true,
            insecureOnly));

        var approved = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = origin,
            [ProviderOriginPolicy.InsecureCredentialOriginsConfigurationKey] = origin
        });
        ProviderOriginPolicy.EnsureCredentialTransport(
            provider,
            baseUrl,
            hasCredential: true,
            approved);
    }

    [Fact]
    public void OptionalCredentialProvidersSupportHttpAndHttpsWithoutCredentials()
    {
        ProviderOriginPolicy.EnsureCredentialTransport(
            LlmProviderKind.Ollama,
            "http://ollama.example.test:11434",
            hasCredential: false);
        ProviderOriginPolicy.EnsureCredentialTransport(
            LlmProviderKind.LMStudio,
            "http://lmstudio.example.test:1234/v1",
            hasCredential: false);
        ProviderOriginPolicy.EnsureCredentialTransport(
            LlmProviderKind.Ollama,
            "https://ollama.example.test/api",
            hasCredential: true);
        ProviderOriginPolicy.EnsureCredentialTransport(
            LlmProviderKind.LMStudio,
            "https://lmstudio.example.test/v1",
            hasCredential: true);

        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.EnsureCredentialTransport(
            LlmProviderKind.OpenAI,
            "http://models.example.test",
            hasCredential: false));
        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.EnsureCredentialTransport(
            LlmProviderKind.OpenAI,
            "http://models.example.test",
            hasCredential: true,
            BuildConfiguration(new Dictionary<string, string?>
            {
                [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = "http://models.example.test",
                [ProviderOriginPolicy.InsecureCredentialOriginsConfigurationKey] = "http://models.example.test"
            })));
    }

    [Fact]
    public void InsecureCredentialOriginsRejectHttpsAndPaths()
    {
        var https = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.InsecureCredentialOriginsConfigurationKey] = "https://models.example.test"
        });
        var path = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProviderOriginPolicy.InsecureCredentialOriginsConfigurationKey] = "http://models.example.test/v1"
        });

        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.ReadInsecureCredentialOrigins(https));
        Assert.Throws<ProviderOriginPolicyException>(() => ProviderOriginPolicy.ReadInsecureCredentialOrigins(path));
    }

    private static IConfiguration BuildConfiguration(IReadOnlyDictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
