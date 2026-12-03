using Xunit;
using YamlDotNet.RepresentationModel;

namespace OpenParrot.Tests;

public sealed class ToolRunnerControllerStateDeploymentTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../"));

    [Fact]
    public void ComposeVariants_DoNotDeclareNativeToolServicesOrVolumes()
    {
        foreach (var path in new[] { "docker/compose.local-source.yml", "deployments/local-images/compose.yml", "deployments/common/compose/secure.yml" })
        {
            var root = ParseYaml(File.ReadAllText(Path.Combine(RepositoryRoot, path)));
            var services = Mapping(root, "services");
            Assert.Contains(services.Children.Keys, key => Scalar(key) == "openparrotai-egress");
            Assert.DoesNotContain(services.Children.Keys, key => Scalar(key).StartsWith("openparrotai-tool-"));
            Assert.DoesNotContain(Mapping(root, "volumes").Children.Keys, key => Scalar(key).StartsWith("openparrotai-tool-"));
        }
    }

    [Theory]
    [InlineData("docker/compose.local-source.yml")]
    [InlineData("deployments/local-images/compose.yml")]
    [InlineData("deployments/common/compose/secure.yml")]
    public void ActiveServices_DoNotMountOrConfigureNativePackages(string relativePath)
    {
        var services = Mapping(ParseYaml(File.ReadAllText(Path.Combine(RepositoryRoot, relativePath))), "services");
        foreach (var role in new[] { "settings", "route", "connect", "workspace", "session", "identity", "egress" })
        {
            var service = Mapping(services, "openparrotai-" + role);
            var environment = Mapping(service, "environment");
            Assert.False(HasKey(environment, "OPENPARROT__Tools__PackageRoot"));
            Assert.False(HasKey(environment, "OPENPARROT__Tools__SignedBundleRoot"));
            Assert.False(HasKey(environment, "OPENPARROT__Tools__AllowSettingsExternalTools"));
            Assert.DoesNotContain(Sequence(service, "volumes").Children.Select(VolumeSpec),
                mount => mount.Contains("/opt/openparrot/tool-", StringComparison.Ordinal)
                    || mount.Contains("tool-signing.crt", StringComparison.Ordinal));
        }
    }

    private static string VolumeSpec(YamlNode node)
    {
        if (node is YamlScalarNode)
        {
            return Scalar(node);
        }

        var mapping = Assert.IsType<YamlMappingNode>(node);
        return $"{Scalar(Node(mapping, "source"))}:{Scalar(Node(mapping, "target"))}";
    }

    [Fact]
    public void EnvironmentDefaults_DoNotRequireNativeExecutionState()
    {
        var paths = new[]
        {
            "docker/.env.local.example",
            "deployments/local-images/defaults/openparrot.env",
            "deployments/home/defaults/openparrot.env",
            "deployments/cloud-cloudflare/defaults/openparrot.env",
            "deployments/cloud-namecheap/defaults/openparrot.env"
        };

        foreach (var relativePath in paths)
        {
            var configuration = File.ReadAllText(Path.Combine(RepositoryRoot, relativePath));
            Assert.DoesNotContain(
                "OPENPARROT_TOOL_RUNNER_MAX_RETAINED_EXECUTIONS=100000",
                configuration,
                StringComparison.Ordinal);
        }
    }

    private static YamlMappingNode ParseYaml(string value)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(value));
        return Assert.IsType<YamlMappingNode>(Assert.Single(stream.Documents).RootNode);
    }

    private static YamlMappingNode Mapping(YamlMappingNode parent, string key) =>
        Assert.IsType<YamlMappingNode>(Node(parent, key));

    private static YamlSequenceNode Sequence(YamlMappingNode parent, string key) =>
        Assert.IsType<YamlSequenceNode>(Node(parent, key));

    private static YamlNode Node(YamlMappingNode parent, string key)
    {
        var match = parent.Children.SingleOrDefault(pair =>
            pair.Key is YamlScalarNode scalar
            && string.Equals(scalar.Value, key, StringComparison.Ordinal));
        Assert.NotNull(match.Key);
        return match.Value;
    }

    private static bool HasKey(YamlMappingNode parent, string key) =>
        parent.Children.Keys.OfType<YamlScalarNode>()
            .Any(node => string.Equals(node.Value, key, StringComparison.Ordinal));

    private static string Scalar(YamlNode node) =>
        Assert.IsType<YamlScalarNode>(node).Value ?? string.Empty;
}
