using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using OpenParrot.ToolRunner;
using Xunit;

namespace OpenParrot.Tests;

public sealed class SandboxReadinessTests
{
    private const string Healthy = """
        {"SecurityOptions":["name=seccomp,profile=builtin","name=rootless"],
         "Runtimes":{"runsc":{"path":"/verified/runsc"}},"CgroupVersion":"2",
         "CgroupDriver":"systemd","MemoryLimit":true,"PidsLimit":true,"CpuCfsQuota":true}
        """;

    [Fact]
    public void Readiness_RequiresRootlessRuntimeAndEnforcedLimits()
    {
        Assert.True(SandboxRuntimeProbe.AcceptsDaemon(Healthy));
        foreach (var key in new[] { "SecurityOptions", "Runtimes", "CgroupVersion", "CgroupDriver", "MemoryLimit", "PidsLimit", "CpuCfsQuota" })
        {
            var value = JsonNode.Parse(Healthy)!.AsObject();
            value.Remove(key);
            Assert.False(SandboxRuntimeProbe.AcceptsDaemon(value.ToJsonString()));
        }
        Assert.False(SandboxRuntimeProbe.AcceptsDaemon(Healthy.Replace("name=rootless", "name=not-rootless")));
        Assert.False(SandboxRuntimeProbe.AcceptsDaemon(Healthy.Replace("runsc", "runc")));
        Assert.False(SandboxRuntimeProbe.AcceptsDaemon(Healthy.Replace("true", "false")));
        Assert.False(SandboxRuntimeProbe.AcceptsDaemon("null"));
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("[{\"Name\":\"sandbox-egress\",\"Driver\":\"bridge\"}]", true)]
    [InlineData("[{\"Name\":\"other\",\"Driver\":\"bridge\"}]", false)]
    [InlineData("[{\"Name\":\"sandbox-egress\",\"Driver\":\"host\"}]", false)]
    public void Readiness_RequiresTheDedicatedBridge(string json, bool expected)
        => Assert.Equal(expected, SandboxRuntimeProbe.AcceptsNetwork(json, "sandbox-egress"));

    [Theory]
    [InlineData("/run/docker.sock")]
    [InlineData("/var/run/docker.sock")]
    [InlineData("/run/user/../docker.sock")]
    public void Options_RejectOrdinaryDaemonAliases(string path)
        => Assert.Throws<InvalidOperationException>(() => Options("/bin/sh", "unix://" + path));

    [Theory]
    [InlineData("/run/user/10002", "/run/user/10002/docker.sock")]
    [InlineData("/run/user/10002/openparrot-gvisor", "/run/user/10002/other/docker.sock")]
    [InlineData("/run/user/10002/x/../openparrot-gvisor", "/run/user/10002/openparrot-gvisor/docker.sock")]
    public void Options_RejectBroadOrInconsistentHostMounts(string directory, string socket)
        => Assert.Throws<InvalidOperationException>(() => new GVisorSandboxOptions(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:ToolRunner:Sandbox:Image"] = "sandbox@sha256:" + new string('a', 64),
                ["OpenParrot:ToolRunner:Sandbox:HostSocketDirectory"] = directory,
                ["OpenParrot:ToolRunner:Sandbox:HostSocketPath"] = socket
            }).Build()));

    [Fact]
    public async Task Diagnostics_DrainBothPipesAndBoundOutput()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = Options("/bin/sh");
        var result = await DockerDiagnostic.RunAsync(options,
            ["-c", "printf ok; printf diagnostic >&2"], CancellationToken.None);
        Assert.Equal((0, "ok"), result);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DockerDiagnostic.RunAsync(options,
            ["-c", "while :; do printf 'abcdefghijklmnopqrstuvwxyz0123456789' >&2; done"], CancellationToken.None));
    }

    [Fact]
    public async Task Diagnostics_CancelHungDaemonWithoutWaitingForItsExit()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DockerDiagnostic.RunAsync(Options("/bin/sh"),
            ["-c", "/bin/sleep 60"], timeout.Token).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Diagnostics_CancelDescendantAfterItsParentExits()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DockerDiagnostic.RunAsync(Options("/bin/sh"),
            ["-c", "/bin/sleep 60 &"], timeout.Token).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Readiness_MissingDaemonFailsClosed()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.False(await new SandboxRuntimeProbe(Options("/bin/false")).IsReadyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Readiness_RechecksAfterOutageWithoutCachingSuccess()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("openparrot-readiness-");
        try
        {
            var executable = Path.Combine(root.FullName, "docker");
            var available = Path.Combine(root.FullName, "available");
            await File.WriteAllTextAsync(executable, $$"""
                #!/bin/sh
                test -f '{{available}}' || exit 1
                case "$1" in
                  info) printf '%s' '{{Healthy}}' ;;
                  image) printf '[{}]' ;;
                  network) printf '[{"Name":"openparrot-tool-sandbox-egress","Driver":"bridge"}]' ;;
                  *) exit 9 ;;
                esac
                """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var probe = new SandboxRuntimeProbe(Options(executable));
            Assert.False(await probe.IsReadyAsync(CancellationToken.None));
            await File.WriteAllTextAsync(available, "ready");
            Assert.True(await probe.IsReadyAsync(CancellationToken.None));
            File.Delete(available);
            Assert.False(await probe.IsReadyAsync(CancellationToken.None));
            await File.WriteAllTextAsync(available, "ready");
            Assert.True(await probe.IsReadyAsync(CancellationToken.None));
        }
        finally { root.Delete(recursive: true); }
    }

    private static GVisorSandboxOptions Options(string executable, string host = "unix:///run/user/10002/openparrot-gvisor/docker.sock")
        => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:ToolRunner:Sandbox:DockerExecutablePath"] = executable,
            ["OpenParrot:ToolRunner:Sandbox:DockerHost"] = host,
            ["OpenParrot:ToolRunner:Sandbox:Image"] = "sandbox@sha256:" + new string('a', 64)
        }).Build());
}
