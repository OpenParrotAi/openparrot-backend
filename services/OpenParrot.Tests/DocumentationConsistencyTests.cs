using System.Text.RegularExpressions;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace OpenParrot.Tests;

public sealed partial class DocumentationConsistencyTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../"));

    [Fact]
    public void Markdown_LocalLinks_ResolveToExistingFilesOrDirectories()
    {
        var failures = new List<string>();

        foreach (var markdownPath in EnumerateMaintainedMarkdown())
        {
            var markdown = File.ReadAllText(markdownPath);
            foreach (Match match in MarkdownLinkRegex().Matches(markdown))
            {
                var target = match.Groups["angle"].Success
                    ? match.Groups["angle"].Value
                    : match.Groups["plain"].Value;

                if (string.IsNullOrWhiteSpace(target)
                    || target.StartsWith('#')
                    || Uri.TryCreate(target, UriKind.Absolute, out _))
                {
                    continue;
                }

                var pathOnly = target.Split('#', 2)[0].Split('?', 2)[0];
                var decoded = Uri.UnescapeDataString(pathOnly);
                var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(markdownPath)!, decoded));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    failures.Add($"{Path.GetRelativePath(RepositoryRoot, markdownPath)} -> {target}");
                }
            }
        }

        Assert.True(failures.Count == 0,
            "Broken local Markdown links:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void PublishedServiceImage_ForwardsShutdownSignalsToDotnet()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "docker", "Dockerfile.service"));
        Assert.Contains("exec dotnet", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("\"-c\", \"dotnet", dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public void Traefik_ConnectRouters_ExposeRequiredApiPrefixes()
    {
        var requiredPrefixes = new[]
        {
            "/api/projects",
            "/api/workflow-results",
            "/api/llm",
            "/api/invocations",
            "/api/workflows",
            "/api/jobs",
            "/api/runs"
        };
        var configurations = new[]
        {
            ("docker/traefik/traefik.yml", new[] { "openparrot-connect-api-local", "openparrot-connect-api-any" }),
            ("deployments/cloud-cloudflare/defaults/traefik.yml", new[] { "connect-api" }),
            ("deployments/cloud-namecheap/defaults/traefik.yml", new[] { "connect-api" }),
            ("deployments/local-images/defaults/traefik.yml", new[] { "connect-api" }),
            ("deployments/home/defaults/traefik.yml", new[] { "connect-api" })
        };

        foreach (var (relativePath, routerNames) in configurations)
        {
            foreach (var (variant, configuration) in ReadTraefikSourceAndRendered(relativePath))
            {
                var routers = GetYamlMapping(GetYamlMapping(ParseYaml(configuration), "http"), "routers");
                foreach (var routerName in routerNames)
                {
                    var router = GetYamlMapping(routers, routerName);
                    var rule = GetYamlScalar(router, "rule");
                    foreach (var prefix in requiredPrefixes)
                    {
                        Assert.Contains(
                            $"PathPrefix(`{prefix}`)",
                            rule,
                            StringComparison.Ordinal);
                    }

                    Assert.Equal("openparrot-connect", GetYamlScalar(router, "service"));
                }
            }
        }
    }

    [Theory]
    [InlineData("namecheap")]
    [InlineData("cloudflare")]
    public void Cloud_RequestsOneCertificateCoveringAllPublicHosts(string provider)
    {
        foreach (var (_, configuration) in ReadTraefikSourceAndRendered($"deployments/cloud-{provider}/defaults/traefik.yml"))
        {
            var document = ParseYaml(configuration);
            var routers = GetYamlMapping(GetYamlMapping(document, "http"), "routers");
            var requestingRouters = EnumerateYamlMappings(routers)
                .Where(pair => GetYamlMapping(pair.Item2, "tls").Children.ContainsKey(new YamlScalarNode("certResolver")))
                .ToArray();
            Assert.Single(requestingRouters);
            Assert.Equal("website", requestingRouters[0].Item1);
            var website = GetYamlMapping(routers, "website");
            Assert.Equal(provider, GetYamlScalar(GetYamlMapping(website, "tls"), "certResolver"));
            Assert.Equal(3, Regex.Matches(GetYamlScalar(website, "rule"), @"Host\(").Count);
            Assert.Empty(GetYamlMapping(GetYamlMapping(routers, "connect-api"), "tls").Children);
            Assert.Empty(GetYamlMapping(GetYamlMapping(routers, "connect-health"), "tls").Children);
            Assert.Equal("true", GetYamlScalar(GetYamlMapping(GetYamlMapping(GetYamlMapping(document, "tls"), "options"), "default"), "sniStrict"));
        }
    }

    [Fact]
    public void Traefik_SourceAndRenderedConfigurations_TargetOnlyConnectWebsiteAndNoop()
    {
        var relativePaths = new[]
        {
            "docker/traefik/traefik.yml",
            "deployments/cloud-cloudflare/defaults/traefik.yml",
            "deployments/cloud-namecheap/defaults/traefik.yml",
            "deployments/local-images/defaults/traefik.yml",
            "deployments/home/defaults/traefik.yml"
        };
        var allowedRouterTargets = new HashSet<string>(StringComparer.Ordinal)
        {
            "openparrot-connect",
            "openparrot-website",
            "noop@internal"
        };

        foreach (var relativePath in relativePaths)
        {
            foreach (var (variant, configuration) in ReadTraefikSourceAndRendered(relativePath))
            {
                var http = GetYamlMapping(ParseYaml(configuration), "http");
                var routers = GetYamlMapping(http, "routers");
                foreach (var (routerName, routerNode) in EnumerateYamlMappings(routers))
                {
                    var target = GetYamlScalar(routerNode, "service");
                    Assert.True(
                        allowedRouterTargets.Contains(target),
                        $"Traefik router '{routerName}' in {relativePath} ({variant}) targets disallowed service '{target}'.");
                }

                var services = GetYamlMapping(http, "services");
                var serviceNames = services.Children.Keys
                    .Select(GetYamlScalarValue)
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToArray();
                var expected = relativePath.StartsWith("deployments/home/", StringComparison.Ordinal)
                    ? new[] { "openparrot-connect" }
                    : new[] { "openparrot-connect", "openparrot-website" };
                Assert.Equal(expected, serviceNames);

                Assert.DoesNotContain("openparrotai-settings", configuration, StringComparison.Ordinal);
                Assert.DoesNotContain("openparrotai-route", configuration, StringComparison.Ordinal);
                Assert.DoesNotContain("PathPrefix(`/api/settings`)", configuration, StringComparison.Ordinal);
                Assert.DoesNotContain("PathPrefix(`/api/route`)", configuration, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Traefik_StartupDependencies_AreOnlyInternetFacingBackends()
    {
        var relativePaths = new[]
        {
            (Path: "docker/compose.local-source.yml", Dependencies: new[] { "openparrotai-connect" }),
            (Path: "deployments/local-images/compose.yml", Dependencies: new[] { "openparrotai-connect", "openparrotai-website" }),
            (Path: "deployments/common/compose/secure.yml", Dependencies: new[] { "openparrotai-connect" })
        };

        foreach (var (relativePath, expectedDependencies) in relativePaths)
        {
            var root = ParseYaml(File.ReadAllText(Path.Combine(RepositoryRoot, relativePath)));
            var services = GetYamlMapping(root, "services");
            var traefik = GetYamlMapping(services, "traefik");
            var dependencies = GetYamlMapping(traefik, "depends_on");
            var dependencyNames = dependencies.Children.Keys
                .Select(GetYamlScalarValue)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(expectedDependencies, dependencyNames);
        }
    }

    [Theory]
    [InlineData("docker/compose.local-source.yml", "http://openparrotai-workspace:8080")]
    [InlineData("deployments/local-images/compose.yml", "https://openparrotai-workspace:8443")]
    [InlineData("deployments/common/compose/secure.yml", "https://openparrotai-workspace:8443")]
    public void Settings_ComposeProfiles_ConfigureWorkspaceServiceUrl(string relativePath, string defaultUrl)
    {
        var root = ParseYaml(File.ReadAllText(Path.Combine(RepositoryRoot, relativePath)));
        var settings = GetYamlMapping(GetYamlMapping(root, "services"), "openparrotai-settings");
        var environment = GetYamlMapping(settings, "environment");

        Assert.Equal(
            "${OPENPARROT_WORKSPACE_BASE_URL:-" + defaultUrl + "}",
            GetYamlScalar(environment, "OPENPARROT__WorkspaceBaseUrl"));
    }

    [Fact]
    public void Route_ComposeProfiles_OmitNativeToolsAndDropElevatedPrivileges()
    {
        var composePaths = new[]
        {
            "docker/compose.local-source.yml",
            "deployments/local-images/compose.yml",
            "deployments/common/compose/secure.yml"
        };

        foreach (var relativePath in composePaths)
        {
            var configuration = File.ReadAllText(Path.Combine(RepositoryRoot, relativePath));
            var root = ParseYaml(configuration);
            var route = GetYamlMapping(GetYamlMapping(root, "services"), "openparrotai-route");
            var environment = GetYamlMapping(route, "environment");

            Assert.False(HasYamlKey(environment, "OPENPARROT__Tools__AllowSettingsExternalTools"));
            Assert.DoesNotContain("openparrotai-tool-", configuration, StringComparison.Ordinal);
            Assert.DoesNotContain("SignedBundleRoot", configuration, StringComparison.Ordinal);
            Assert.DoesNotContain("tool-signing.crt", configuration, StringComparison.Ordinal);

            var hardening = relativePath == "deployments/common/compose/secure.yml"
                ? GetYamlMapping(root, "x-runtime-hardening")
                : route;
            var droppedCapabilities = GetYamlSequence(hardening, "cap_drop").Children
                .Select(GetYamlScalarValue)
                .ToArray();
            Assert.Contains("ALL", droppedCapabilities);

            var securityOptions = GetYamlSequence(hardening, "security_opt").Children
                .Select(GetYamlScalarValue)
                .ToArray();
            Assert.Contains("no-new-privileges:true", securityOptions);

            Assert.False(HasYamlKey(route, "cap_add"), $"{relativePath} must not add Route capabilities.");
            Assert.DoesNotContain("SYS_ADMIN", configuration, StringComparison.Ordinal);
            Assert.DoesNotContain("seccomp=unconfined", configuration, StringComparison.Ordinal);
        }

        var environmentDefaults = new[]
        {
            "docker/.env.local.example",
            "deployments/local-images/defaults/openparrot.env",
            "deployments/home/defaults/openparrot.env",
            "deployments/cloud-cloudflare/defaults/openparrot.env",
            "deployments/cloud-namecheap/defaults/openparrot.env"
        };

        foreach (var relativePath in environmentDefaults)
        {
            var configuration = File.ReadAllText(Path.Combine(RepositoryRoot, relativePath));
            Assert.DoesNotContain(
                "OPENPARROT_TOOLS_ALLOW_SETTINGS_EXTERNAL_TOOLS",
                configuration,
                StringComparison.Ordinal);
            Assert.DoesNotContain("OPENPARROT_TOOL_RUNNER_", configuration, StringComparison.Ordinal);
            Assert.DoesNotContain("OPENPARROT_GVISOR_", configuration, StringComparison.Ordinal);
        }
    }

    private static IEnumerable<(string Variant, string Configuration)> ReadTraefikSourceAndRendered(
        string relativePath)
    {
        var configuration = File.ReadAllText(Path.Combine(RepositoryRoot, relativePath));
        yield return ("source", configuration);

        if (configuration.Contains("__APP_HOST__", StringComparison.Ordinal))
        {
            yield return (
                "rendered",
                configuration
                    .Replace("__APP_HOST__", "app.operator.test", StringComparison.Ordinal)
                    .Replace("__WEBSITE_HOST__", "www.operator.test", StringComparison.Ordinal)
                    .Replace("__WEBSITE_WWW_HOST__", "operator.test", StringComparison.Ordinal));
        }
    }

    private static YamlMappingNode ParseYaml(string configuration)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(configuration));
        return Assert.IsType<YamlMappingNode>(Assert.Single(stream.Documents).RootNode);
    }

    private static YamlMappingNode GetYamlMapping(YamlMappingNode parent, string key) =>
        Assert.IsType<YamlMappingNode>(GetYamlNode(parent, key));

    private static YamlSequenceNode GetYamlSequence(YamlMappingNode parent, string key) =>
        Assert.IsType<YamlSequenceNode>(GetYamlNode(parent, key));

    private static string GetYamlScalar(YamlMappingNode parent, string key) =>
        GetYamlScalarValue(GetYamlNode(parent, key));

    private static string GetYamlScalarValue(YamlNode node) =>
        Assert.IsType<YamlScalarNode>(node).Value ?? string.Empty;

    private static YamlNode GetYamlNode(YamlMappingNode parent, string key)
    {
        var match = parent.Children.SingleOrDefault(pair =>
            pair.Key is YamlScalarNode scalar && string.Equals(scalar.Value, key, StringComparison.Ordinal));
        Assert.NotNull(match.Key);
        return match.Value;
    }

    private static bool HasYamlKey(YamlMappingNode parent, string key) =>
        parent.Children.Keys.Any(node =>
            node is YamlScalarNode scalar && string.Equals(scalar.Value, key, StringComparison.Ordinal));

    private static IEnumerable<(string Key, YamlMappingNode Value)> EnumerateYamlMappings(
        YamlMappingNode parent)
    {
        foreach (var pair in parent.Children)
        {
            yield return (
                GetYamlScalarValue(pair.Key),
                Assert.IsType<YamlMappingNode>(pair.Value));
        }
    }

    private static IEnumerable<string> EnumerateMaintainedMarkdown()
    {
        yield return Path.Combine(RepositoryRoot, "README.md");

        foreach (var root in new[] { "docs", "docker", "deployments", "apps" })
        {
            var absoluteRoot = Path.Combine(RepositoryRoot, root);
            if (!Directory.Exists(absoluteRoot)) continue;
            var pending = new Stack<string>();
            pending.Push(absoluteRoot);
            while (pending.TryPop(out var directory))
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.md"))
                {
                    yield return path;
                }

                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    var segment = Path.GetFileName(child);
                    // Runtime bind mounts contain user data, not maintained documentation.
                    // Skip them before traversal, including mounts owned by service UIDs.
                    if (IsGeneratedDirectory(segment)
                        || ((root is "docker" or "deployments") && segment is
                            ("agent-workspaces" or "route-data" or "workspace" or "tools"
                                or "tool-scratch" or "data" or "certs" or "jwt"))
                        || (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    pending.Push(child);
                }
            }
        }
    }

    private static bool IsGeneratedDirectory(string segment) => segment is
        "node_modules" or "build" or ".dart_tool" or "Pods" or ".symlinks" or "ephemeral" or "third_party";

    [GeneratedRegex(@"\[[^\]]*\]\((?:<(?<angle>[^>]+)>|(?<plain>[^)\s]+))(?:\s+['\""].*?['\""”])?\)")]
    private static partial Regex MarkdownLinkRegex();

}
