using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class AuthRequestSecurityTests
{
    [Theory]
    [InlineData("192.0.2.42", "192.0.2.42")]
    [InlineData("::ffff:192.0.2.42", "192.0.2.42")]
    [InlineData("2001:db8:1234:5678:aaaa:bbbb:cccc:dddd", "2001:db8:1234:5678::")]
    [InlineData("2001:db8:1234:5678:1:2:3:4", "2001:db8:1234:5678::")]
    [InlineData("not-an-address", "unknown")]
    public void CanonicalizeAddress_BoundsIpv6Cardinality(string input, string expected)
    {
        Assert.Equal(expected, AuthRequestSecurity.CanonicalizeAddress(input));
    }

    [Fact]
    public void ResolveConnectSourceFingerprint_UsesForwardedChainOnlyForAuthenticatedTraefik()
    {
        var configuration = new ConfigurationBuilder().Build();
        var untrusted = new DefaultHttpContext();
        untrusted.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        untrusted.Request.Headers["X-Forwarded-For"] = "198.51.100.20, 203.0.113.30";
        Assert.Equal(
            AuthRequestSecurity.HashPartition("192.0.2.10"),
            AuthRequestSecurity.ResolveConnectSourceFingerprint(untrusted, configuration));

        var trusted = new DefaultHttpContext();
        trusted.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        trusted.Request.Headers["X-Forwarded-For"] = "198.51.100.20, 2001:db8:1234:5678:aaaa:bbbb:cccc:dddd";
        trusted.Items[OpenParrotInternalMeshTls.ClientCertificatePrincipalItemKey] = OpenParrotServicePrincipals.Traefik;
        Assert.Equal(
            AuthRequestSecurity.HashPartition("2001:db8:1234:5678::"),
            AuthRequestSecurity.ResolveConnectSourceFingerprint(trusted, configuration));
    }
}
