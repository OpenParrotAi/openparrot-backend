using Xunit;
using YamlDotNet.RepresentationModel;

namespace OpenParrot.Tests;

public sealed class ConnectEgressDeploymentTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../"));

    [Theory]
    [InlineData("deployments/common/compose/secure.yml", "https://openparrotai-egress:8443")]
    [InlineData("deployments/local-images/compose.yml", "https://openparrotai-egress:8443")]
    [InlineData("docker/compose.local-source.yml", "http://openparrotai-egress:8080")]
    public void Connect_CanReachHealthyEgress_ThroughControlNetwork(string relativePath, string defaultUrl)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(RepositoryRoot, relativePath))));
        var root = Assert.IsType<YamlMappingNode>(Assert.Single(yaml.Documents).RootNode);
        var services = Mapping(root, "services");
        var connect = Mapping(services, "openparrotai-connect");
        var egress = Mapping(services, "openparrotai-egress");

        var environment = Mapping(connect, "environment");
        Assert.True(environment.Children.ContainsKey("OPENPARROT__EgressBaseUrl"),
            $"Connect is missing EgressBaseUrl in {relativePath}.");
        Assert.Equal("${OPENPARROT_EGRESS_BASE_URL:-" + defaultUrl + "}",
            Scalar(environment.Children["OPENPARROT__EgressBaseUrl"]));
        Assert.Equal("service_healthy",
            Scalar(Mapping(Mapping(connect, "depends_on"), "openparrotai-egress").Children["condition"]));

        Assert.Contains("openparrotai-egress-control", Networks(connect));
        Assert.Contains("openparrotai-egress-control", Networks(egress));
        Assert.DoesNotContain("openparrotai-egress-upstream", Networks(connect));
        Assert.DoesNotContain("openparrotai-public", Networks(egress));
        Assert.DoesNotContain("openparrotai-internal", Networks(egress));
        Assert.True(Mapping(Mapping(root, "networks"), "openparrotai-egress-control")
            .Children.ContainsKey("internal"));
        Assert.Equal("true", Scalar(Mapping(Mapping(root, "networks"), "openparrotai-egress-control")
            .Children["internal"]));
    }

    private static YamlMappingNode Mapping(YamlMappingNode parent, string key) =>
        Assert.IsType<YamlMappingNode>(parent.Children[key]);

    private static string? Scalar(YamlNode node) => Assert.IsType<YamlScalarNode>(node).Value;

    private static string?[] Networks(YamlMappingNode service) =>
        Assert.IsType<YamlSequenceNode>(service.Children["networks"]).Children.Select(Scalar).ToArray();
}
