using OpenParrot.Monitor.SocketProxy;
using Xunit;

namespace OpenParrot.Tests;

public sealed class DockerProxyPolicyTests
{
    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public void MutationsAreRejected(string method) => Assert.False(DockerProxyPolicy.IsMethodAllowed(method));

    [Theory]
    [InlineData("/_ping")]
    [InlineData("/version")]
    [InlineData("/info")]
    [InlineData("/containers/0123456789ab/json")]
    public void ExactReadAllowlistAcceptsKnownPaths(string path)
        => Assert.NotNull(DockerProxyPolicy.ResolveGetPath(path, new Dictionary<string, string>()));

    [Theory]
    [InlineData("/containers/0123456789ab/start")]
    [InlineData("/containers/0123456789ab/stop")]
    [InlineData("/images/json")]
    [InlineData("/events")]
    [InlineData("/containers/not-an-id/json")]
    public void ExactReadAllowlistRejectsOtherPaths(string path)
        => Assert.Null(DockerProxyPolicy.ResolveGetPath(path, new Dictionary<string, string>()));

    [Fact]
    public void StatsAlwaysUsesOneShotMode()
        => Assert.Equal("/containers/0123456789ab/stats?stream=false",
            DockerProxyPolicy.ResolveGetPath("/containers/0123456789ab/stats", new Dictionary<string, string> { ["stream"] = "true" }));

    [Fact]
    public void ContainerListRejectsUnknownQueryKeys()
        => Assert.Null(DockerProxyPolicy.ResolveGetPath("/containers/json", new Dictionary<string, string> { ["limit"] = "0" }));
}
