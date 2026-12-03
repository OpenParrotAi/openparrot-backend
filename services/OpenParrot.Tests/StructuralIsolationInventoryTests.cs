using Xunit;

namespace OpenParrot.Tests;

public sealed class StructuralIsolationInventoryTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));

    [Fact]
    public void SourceTree_HasNoPlaintextDataProtectionRepositories()
    {
        foreach (var service in Directory.EnumerateDirectories(Path.Combine(RepositoryRoot, "services")))
        {
            var repository = Path.Combine(service, ".aspnet");
            if (!Directory.Exists(repository)) continue;
            foreach (var path in Directory.EnumerateFiles(repository, "*.xml", SearchOption.AllDirectories))
            {
                var xml = System.Xml.Linq.XElement.Parse(File.ReadAllText(path));
                Assert.DoesNotContain(xml.DescendantsAndSelf(), e => e.Name.LocalName == "masterKey");
            }
        }
        Assert.Contains("**/.aspnet/", File.ReadAllText(Path.Combine(RepositoryRoot, ".gitignore")), StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderChannelAndMcpNetworkClients_AreConfinedToEgress()
    {
        foreach (var service in new[] { "OpenParrot.Connect", "OpenParrot.Route", "OpenParrot.Session", "OpenParrot.Settings", "OpenParrot.ToolRunner", "OpenParrot.Workspace" })
        {
            var root = Path.Combine(RepositoryRoot, "services", service);
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var source = File.ReadAllText(file);
                Assert.DoesNotContain("api.telegram.org", source, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("MailKit.Net.Imap", source, StringComparison.Ordinal);
                Assert.DoesNotContain("MailKit.Net.Smtp", source, StringComparison.Ordinal);
                Assert.DoesNotContain("new SmtpClient", source, StringComparison.Ordinal);
                Assert.DoesNotContain("new ImapClient", source, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void RuntimeChannelCredentialRoutes_AreEgressOnly()
    {
        var email = File.ReadAllText(Path.Combine(RepositoryRoot, "services/OpenParrot.Settings/Services/Endpoints/RuntimeEmailEndpointModule.cs"));
        var telegram = File.ReadAllText(Path.Combine(RepositoryRoot, "services/OpenParrot.Settings/Services/Endpoints/AgentChannelBindingEndpointModule.cs"));
        Assert.Equal(4, Count(email, "allowedInternalServices: [OpenParrotServicePrincipals.Egress]"));
        Assert.Equal(1, Count(email, "allowedInternalServices: [OpenParrotServicePrincipals.Route]")); // credential-free scheduled target projection
        Assert.Equal(2, Count(telegram, "allowedInternalServices: [OpenParrotServicePrincipals.Egress]"));
    }

    [Fact]
    public void ShippedComposeProfiles_DoNotMountBroadWorkspaceIntoRouteConnectOrToolWorker()
    {
        foreach (var relative in new[] { "deployments/common/compose/secure.yml", "deployments/local-images/compose.yml", "docker/compose.local-source.yml" })
        {
            var source = File.ReadAllText(Path.Combine(RepositoryRoot, relative));
            Assert.Contains("openparrotai-workspace:", source, StringComparison.Ordinal);
            Assert.Contains("OPENPARROT__WorkspaceBaseUrl", source, StringComparison.Ordinal);
            Assert.DoesNotContain("OPENPARROT__Tools__SignedBundleRoot", source, StringComparison.Ordinal);
            Assert.DoesNotContain("- ./workspace:/workspace", source, StringComparison.Ordinal);
        }
    }

    private static int Count(string source, string value)
    {
        var count = 0;
        for (var offset = 0; (offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0; offset += value.Length) count++;
        return count;
    }
}
