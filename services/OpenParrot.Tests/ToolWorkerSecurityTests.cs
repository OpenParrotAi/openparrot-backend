using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.ToolRunner;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolWorkerSecurityTests
{
    [Fact]
    public async Task Worker_RejectsInheritedServiceEnvironment()
    {
        var definition = CreateDefinition() with { Command = CreateDefinition().Command! with { InheritEnvironment = true } };
        var response = await CreateEngine().ExecuteAsync(CreateRequest(definition), CancellationToken.None);
        Assert.False(response.Success);
        Assert.Equal("tool_not_permitted", response.FailureCode);
    }

    [Fact]
    public async Task Worker_RejectsUnsandboxedDefinition()
    {
        var definition = CreateDefinition() with { Command = CreateDefinition().Command! with { Sandbox = ExternalToolSandboxMode.None } };
        var response = await CreateEngine().ExecuteAsync(CreateRequest(definition), CancellationToken.None);
        Assert.False(response.Success);
        Assert.Equal("sandbox_required", response.FailureCode);
    }

    [Fact]
    public async Task Worker_RejectsDefinitionDigestMismatch()
    {
        var definition = CreateDefinition();
        var request = CreateRequest(definition);
        request = request with { Execution = request.Execution with { DefinitionDigest = new string('0', 64) } };
        var response = await CreateEngine().ExecuteAsync(request, CancellationToken.None);
        Assert.False(response.Success);
        Assert.Equal("tool_definition_changed", response.FailureCode);
    }

    [Fact]
    public async Task Worker_RevalidatesArgumentsAgainstCurrentSchema()
    {
        var definition = CreateDefinition();
        var request = CreateRequest(definition);
        request = request with { Execution = request.Execution with { ArgumentsJson = "{}" } };
        var response = await CreateEngine().ExecuteAsync(request, CancellationToken.None);
        Assert.False(response.Success);
        Assert.Equal("invalid_arguments", response.FailureCode);
    }

    [Fact]
    public async Task Worker_RejectsUndefinedNetworkPolicy()
    {
        var definition = CreateDefinition() with { Command = CreateDefinition().Command! with { NetworkAccess = (ExternalToolNetworkAccess)999 } };
        var response = await CreateEngine().ExecuteAsync(CreateRequest(definition), CancellationToken.None);
        Assert.False(response.Success);
        Assert.Equal("tool_not_permitted", response.FailureCode);
    }

    [Fact]
    public async Task Worker_RejectsRuntimeEnvironmentOutsideCurrentSchema()
    {
        var definition = CreateDefinition();
        var request = CreateRequest(definition);
        request = request with { Bundle = request.Bundle with { EnvironmentVariables = new Dictionary<string, string> { ["UNDECLARED_SECRET"] = "must-not-reach-child" } } };
        var response = await CreateEngine().ExecuteAsync(request, CancellationToken.None);
        Assert.False(response.Success);
        Assert.Equal("tool_environment_invalid", response.FailureCode);
        Assert.DoesNotContain("must-not-reach-child", response.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_ClampsDeadlineToDefinitionTimeoutAndHardMaximum()
    {
        var now = DateTimeOffset.UtcNow;
        var definition = CreateDefinition() with { TimeoutMs = 900_000 };
        var request = CreateRequest(definition);
        request = request with { Execution = request.Execution with { Deadline = now.AddMinutes(20) } };
        Assert.Equal(TimeSpan.FromMinutes(10), ToolWorkerExecutionEngine.ResolveExecutionTimeout(request, now));
    }

    [Fact]
    public void InputArchive_IsReadableBySandboxGroupAndHasNoWritableInputFiles()
    {
        using var fixture = new SandboxFixture();
        var content = Encoding.UTF8.GetBytes("synthetic immutable input");
        var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, files = new[] { new { path = "nested/input.txt", sha256 = hash } }
        });
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            foreach (var (name, bytes) in new[] { ("nested/input.txt", content), (".openparrot-input-manifest.json", manifest) })
            {
                using var data = new MemoryStream(bytes);
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }
        var archiveBytes = archive.ToArray();
        var request = CreateRequest(CreateDefinition()) with
        {
            InputArchiveBase64 = Convert.ToBase64String(archiveBytes),
            InputArchiveSha256 = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant()
        };
        var inputRoot = BoundedToolInputArchive.Extract(request, fixture.Root, P2PolicyTestValues.ToolRunnerPolicy())!;
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(inputRoot, "nested/input.txt")));
        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in Directory.EnumerateFiles(inputRoot, "*", SearchOption.AllDirectories))
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead, File.GetUnixFileMode(file));
        }
        BoundedToolInputArchive.Cleanup(inputRoot);
        Assert.False(Directory.Exists(inputRoot));
    }

    [Fact]
    public void GVisorPlan_UsesFixedRuntimeImageAndHardening()
    {
        using var fixture = new SandboxFixture();
        var plan = WorkerSandboxPlanner.Create(fixture.Options, fixture.Request(), fixture.Layout());
        var arguments = plan.ProcessArguments;
        Assert.Equal("/bin/true", plan.ProcessFileName);
        AssertOption(arguments, "--runtime", "runsc");
        AssertOption(arguments, "--pull", "never");
        AssertOption(arguments, "--network", "none");
        AssertOption(arguments, "--cap-drop", "ALL");
        AssertOption(arguments, "--user", "10001:0");
        Assert.Contains("--read-only", arguments);
        Assert.Contains("no-new-privileges:true", arguments);
        Assert.Contains(fixture.Image, arguments);
        Assert.DoesNotContain("--privileged", arguments);
        Assert.Equal("unix:///run/user/10001/docker.sock", plan.ProcessEnvironment["DOCKER_HOST"]);
    }

    [Fact]
    public void LauncherSocketContract_ContainsNoHostPathMountImageOrEnvironmentAuthority()
    {
        var names = typeof(SandboxLaunchRequest).GetProperties().Select(property => property.Name).ToHashSet();
        Assert.DoesNotContain("CommandPath", names);
        Assert.DoesNotContain("WorkingDirectory", names);
        Assert.DoesNotContain("WritableDirectory", names);
        Assert.DoesNotContain("ReadOnlyDirectories", names);
        Assert.DoesNotContain("Environment", names);
        Assert.DoesNotContain("Image", names);
        Assert.DoesNotContain("Runtime", names);
        Assert.Contains("Entrypoint", names);
        Assert.Contains("EntrypointSha256", names);
        Assert.Contains("SandboxImageSha256", names);
    }

    [Theory]
    [InlineData(ExternalToolNetworkAccess.None, "none")]
    [InlineData(ExternalToolNetworkAccess.Loopback, "none")]
    [InlineData(ExternalToolNetworkAccess.Allow, "openparrot-tool-sandbox-egress")]
    public void GVisorPlan_MapsOnlyReviewedNetworkModes(ExternalToolNetworkAccess access, string expectedNetwork)
    {
        using var fixture = new SandboxFixture();
        var plan = WorkerSandboxPlanner.Create(fixture.Options, fixture.Request(access), fixture.Layout());
        AssertOption(plan.ProcessArguments, "--network", expectedNetwork);
    }

    [Fact]
    public void GVisorPlan_MountsOnlyExplicitInputsAndExecutionOutput()
    {
        using var fixture = new SandboxFixture();
        var plan = WorkerSandboxPlanner.Create(fixture.Options, fixture.Request(), fixture.Layout());
        var mounts = OptionValues(plan.ProcessArguments, "--mount");
        Assert.Contains(mounts, value => value.Contains($"src={fixture.ToolRoot}") && value.EndsWith(",readonly"));
        Assert.Contains(mounts, value => value.Contains($"src={fixture.InputRoot}") && value.EndsWith(",readonly"));
        Assert.Contains(mounts, value => value.Contains($"src={fixture.OutputRoot}") && !value.EndsWith(",readonly"));
        Assert.DoesNotContain(mounts, value => value.Contains("/var/run/docker.sock", StringComparison.Ordinal));
        Assert.DoesNotContain(mounts, value => value.Contains(fixture.Root + ",dst=" + fixture.Root, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ExternalToolNetworkAccess.None, false)]
    [InlineData(ExternalToolNetworkAccess.Loopback, false)]
    [InlineData(ExternalToolNetworkAccess.Allow, true)]
    public void Resolver_MountsOnlyForAllowAndAlwaysReadOnly(ExternalToolNetworkAccess access, bool expected)
    {
        using var fixture = new SandboxFixture();
        var values = fixture.ConfigurationValues();
        values["OpenParrot:ToolRunner:Sandbox:HostSocketDirectory"] = "/run/user/10002/audit";
        values["OpenParrot:ToolRunner:Sandbox:HostSocketPath"] = "/run/user/10002/audit/docker.sock";
        values["OpenParrot:ToolRunner:Sandbox:ResolverConfigPath"] = "/run/user/10002/audit/resolv.conf";
        var options = new GVisorSandboxOptions(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var plan = WorkerSandboxPlanner.Create(options, fixture.Request(access), fixture.Layout());
        var mounts = OptionValues(plan.ProcessArguments, "--mount");
        Assert.Equal(expected, mounts.Contains("type=bind,src=/run/user/10002/audit/resolv.conf,dst=/etc/resolv.conf,readonly"));
        AssertOption(plan.ProcessArguments, "--network", expected ? options.AllowNetwork : "none");
        AssertOption(plan.ProcessArguments, "--cap-drop", "ALL");
    }

    [Theory]
    [InlineData("/etc/resolv.conf")]
    [InlineData("/run/user/10002/other/resolv.conf")]
    [InlineData("/run/user/10002/audit/../other/resolv.conf")]
    public void Resolver_RejectsUntrustedHostMountAuthority(string path)
    {
        using var fixture = new SandboxFixture();
        var values = fixture.ConfigurationValues();
        values["OpenParrot:ToolRunner:Sandbox:HostSocketDirectory"] = "/run/user/10002/audit";
        values["OpenParrot:ToolRunner:Sandbox:HostSocketPath"] = "/run/user/10002/audit/docker.sock";
        values["OpenParrot:ToolRunner:Sandbox:ResolverConfigPath"] = path;
        Assert.Throws<InvalidOperationException>(() => new GVisorSandboxOptions(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    [Theory]
    [InlineData("nameserver 192.168.178.169\n", true)]
    [InlineData("# administrator\nnameserver 1.1.1.1\nnameserver 2606:4700:4700::1111\n", true)]
    [InlineData("nameserver 127.0.0.11\n", false)]
    [InlineData("nameserver ::1\n", false)]
    [InlineData("nameserver ::ffff:127.0.0.1\n", false)]
    [InlineData("nameserver 169.254.169.254\n", false)]
    [InlineData("nameserver 0.0.0.0\n", false)]
    [InlineData("nameserver 224.0.0.1\n", false)]
    [InlineData("nameserver fe80::1%2\n", false)]
    [InlineData("nameserver ff02::1\n", false)]
    [InlineData("nameserver resolver.example.test\n", false)]
    [InlineData("nameserver 1.1.1.1\nsearch internal.example\n", false)]
    [InlineData("nameserver 1.1.1.1\nnameserver 1.1.1.1\nnameserver 1.1.1.1\nnameserver 1.1.1.1\n", false)]
    [InlineData("", false)]
    public void Resolver_ValidatesBoundedAdministratorIpAddresses(string contents, bool valid)
    {
        using var fixture = new SandboxFixture();
        var path = Path.Combine(fixture.Root, "resolv.conf");
        File.WriteAllText(path, contents);
        if (valid) GVisorSandboxLauncher.ValidateResolverConfiguration(path);
        else Assert.Equal("sandbox_dns_invalid", Assert.Throws<WorkerPolicyException>(
            () => GVisorSandboxLauncher.ValidateResolverConfiguration(path)).Code);
    }

    [Fact]
    public void Resolver_RejectsOversizedLinkedAndGroupWritableFiles()
    {
        using var fixture = new SandboxFixture();
        var path = Path.Combine(fixture.Root, "resolv.conf");
        File.WriteAllText(path, new string('x', 1025));
        Assert.Throws<WorkerPolicyException>(() => GVisorSandboxLauncher.ValidateResolverConfiguration(path));
        File.WriteAllText(path, "nameserver 1.1.1.1\n");
        var link = Path.Combine(fixture.Root, "linked.conf");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(link, path);
            Assert.Throws<WorkerPolicyException>(() => GVisorSandboxLauncher.ValidateResolverConfiguration(link));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
            Assert.Throws<WorkerPolicyException>(() => GVisorSandboxLauncher.ValidateResolverConfiguration(path));
        }
        Assert.Throws<WorkerPolicyException>(() => GVisorSandboxLauncher.ValidateResolverConfiguration(fixture.Root));
        Assert.Throws<WorkerPolicyException>(() => GVisorSandboxLauncher.ValidateResolverConfiguration(path + ".missing"));
    }

    [Fact]
    public void GVisorPlan_RejectsPathOutsideSharedRoot()
    {
        using var fixture = new SandboxFixture();
        var error = Assert.Throws<WorkerPolicyException>(() => WorkerSandboxPlanner.Create(
            fixture.Options, fixture.Request(), fixture.Layout() with { CommandPath = "/bin/true" }));
        Assert.Equal("sandbox_path_invalid", error.Code);
        Assert.DoesNotContain("/bin/true", error.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void GVisorLauncher_RejectsLinkedMountComponents()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new SandboxFixture();
        var external = Directory.CreateTempSubdirectory("openparrot-gvisor-link-target-");
        try
        {
            var link = Path.Combine(fixture.Root, "linked-input");
            Directory.CreateSymbolicLink(link, external.FullName);
            var error = Assert.Throws<WorkerPolicyException>(() =>
                GVisorSandboxLauncher.EnsureLinkFreePath(fixture.Root, link));
            Assert.Equal("sandbox_path_invalid", error.Code);
        }
        finally
        {
            external.Delete(recursive: true);
        }
    }

    [Fact]
    public void GVisorPlan_RejectsReadOnlyWritableOverlap()
    {
        using var fixture = new SandboxFixture();
        var error = Assert.Throws<WorkerPolicyException>(() => WorkerSandboxPlanner.Create(
            fixture.Options, fixture.Request(), fixture.Layout() with { ReadOnlyDirectories = [fixture.OutputRoot] }));
        Assert.Equal("mount_path_overlap", error.Code);
    }

    [Theory]
    [InlineData("unix:///var/run/docker.sock")]
    [InlineData("tcp://docker:2375")]
    public void GVisorOptions_RejectHostOrTcpDockerAuthority(string dockerHost)
    {
        using var fixture = new SandboxFixture();
        var values = fixture.ConfigurationValues();
        values["OpenParrot:ToolRunner:Sandbox:DockerHost"] = dockerHost;
        Assert.Throws<InvalidOperationException>(() => new GVisorSandboxOptions(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    [Theory]
    [InlineData("sandbox:latest")]
    [InlineData("sandbox@sha256:abcd")]
    public void GVisorOptions_RejectUnpinnedImage(string image)
    {
        using var fixture = new SandboxFixture();
        var values = fixture.ConfigurationValues();
        values["OpenParrot:ToolRunner:Sandbox:Image"] = image;
        Assert.Throws<InvalidOperationException>(() => new GVisorSandboxOptions(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    [Fact]
    public void Worker_DefaultScratchDirectoriesDoNotCollideAfterSanitization()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tool-scratch-{Guid.NewGuid():N}");
        var commands = Path.Combine(root, "tools");
        Directory.CreateDirectory(commands);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:ToolRunner:WorkspaceRoot"] = root,
                ["OpenParrot:ToolRunner:CommandsRoot"] = commands
            }).Build();
            var policy = new WorkerPathPolicy(configuration);
            var definition = CreateDefinition();
            var first = CreateRequest(definition).Execution with { Context = CreateRequest(definition).Execution.Context with { ToolCallId = "call:a" } };
            var second = first with { ExecutionId = "tool-13", Context = first.Context with { ToolCallId = "call_a" } };
            Assert.NotEqual(policy.ResolveWritableDirectory(first, definition.Command!), policy.ResolveWritableDirectory(second, definition.Command!));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void WorkerAndLauncherSockets_RejectRelativePaths()
    {
        var worker = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:ToolRunner:WorkerSocketPath"] = "relative/worker.sock" }).Build();
        var launcher = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:ToolRunner:LauncherSocketPath"] = "relative/launcher.sock" }).Build();
        Assert.Throws<InvalidOperationException>(() => ToolRunnerSocket.Resolve(worker));
        Assert.Throws<InvalidOperationException>(() => ToolRunnerLauncherSocket.Resolve(launcher));
    }

    private static void AssertOption(IReadOnlyList<string> arguments, string option, string value)
    {
        var index = arguments.ToList().IndexOf(option);
        Assert.True(index >= 0);
        Assert.Equal(value, arguments[index + 1]);
    }

    private static IReadOnlyList<string> OptionValues(IReadOnlyList<string> arguments, string option)
        => Enumerable.Range(0, Math.Max(0, arguments.Count - 1)).Where(index => arguments[index] == option).Select(index => arguments[index + 1]).ToArray();

    private static ToolWorkerExecutionEngine CreateEngine()
    {
        var configuration = P2PolicyTestValues.ToolRunnerConfiguration();
        return new ToolWorkerExecutionEngine(configuration, NullLogger<ToolWorkerExecutionEngine>.Instance);
    }

    private static ToolWorkerExecutionRequest CreateRequest(ToolDefinition definition)
    {
        var digest = ToolRunnerDefinitionDigest.Compute(definition);
        var execution = new ToolRunnerExecutionRequest("tool-1234", definition.Name, digest, "{\"query\":\"test\"}", new ToolRunnerExecutionContext("agent-a", ChannelKind.App, "run-a", "call-a"), DateTimeOffset.UtcNow.AddMinutes(1));
        return new ToolWorkerExecutionRequest(execution, new ToolRunnerExecutionBundle(definition.Name, digest, definition, new Dictionary<string, string>(), DateTimeOffset.UtcNow, null));
    }

    private static ToolDefinition CreateDefinition() => new(
        "external-test", "test", "{\"type\":\"object\",\"required\":[\"query\"],\"properties\":{\"query\":{\"type\":\"string\"}},\"additionalProperties\":false}", "external", 30_000,
        Command: new ExternalToolCommand("test.sh", "{\"type\":\"object\"}", Sandbox: ExternalToolSandboxMode.GVisor));

    private sealed class SandboxFixture : IDisposable
    {
        public SandboxFixture()
        {
            Root = Directory.CreateTempSubdirectory("openparrot-gvisor-plan-").FullName;
            ToolRoot = Directory.CreateDirectory(Path.Combine(Root, "tools", "stage")).FullName;
            InputRoot = Directory.CreateDirectory(Path.Combine(Root, "inputs")).FullName;
            OutputRoot = Directory.CreateDirectory(Path.Combine(Root, "outputs")).FullName;
            CommandPath = Path.Combine(ToolRoot, "tool.sh");
            File.WriteAllText(CommandPath, "#!/bin/sh\n");
            Image = "registry.example.test/openparrot/tool-sandbox@sha256:" + new string('a', 64);
            Options = new GVisorSandboxOptions(new ConfigurationBuilder().AddInMemoryCollection(ConfigurationValues()).Build());
        }

        public string Root { get; }
        public string ToolRoot { get; }
        public string InputRoot { get; }
        public string OutputRoot { get; }
        public string CommandPath { get; }
        public string Image { get; }
        public GVisorSandboxOptions Options { get; }

        public Dictionary<string, string?> ConfigurationValues() => new()
        {
            ["OpenParrot:ToolRunner:WorkspaceRoot"] = Root,
            ["OpenParrot:ToolRunner:Sandbox:DockerExecutablePath"] = "/bin/true",
            ["OpenParrot:ToolRunner:Sandbox:DockerHost"] = "unix:///run/user/10001/docker.sock",
            ["OpenParrot:ToolRunner:Sandbox:Image"] = Image,
            ["OpenParrot:ToolRunner:Sandbox:AllowNetwork"] = "openparrot-tool-sandbox-egress"
        };

        public SandboxLaunchRequest Request(ExternalToolNetworkAccess access = ExternalToolNetworkAccess.None) => new(
            "execution-1", "external-test", new string('b', 64), "tool.sh", new string('c', 64), new string('a', 64),
            "sh", ["--version"], access, DateTimeOffset.UtcNow.AddMinutes(1), 64 * 1024, "{}", true);

        public SandboxExecutionLayout Layout() => new(
            CommandPath, OutputRoot, OutputRoot, [ToolRoot, InputRoot],
            new Dictionary<string, string> { ["HOME"] = OutputRoot });

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
