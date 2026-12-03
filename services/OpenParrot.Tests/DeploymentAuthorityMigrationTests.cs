using System.Diagnostics;
using System.Security.Cryptography;
using Xunit;

namespace OpenParrot.Tests;

public sealed class DeploymentAuthorityMigrationTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../"));

    [Fact]
    public async Task FreshInit_AndRepeatedAuthorityMigration_PreservePartitionedFixtureData()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-authority-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var copiedDeployments = Path.Combine(root, "deployments");
            Assert.Equal(0, (await RunAsync("/bin/cp", ["-R", Path.Combine(RepositoryRoot, "deployments"), copiedDeployments])).ExitCode);
            var command = Path.Combine(copiedDeployments, "openparrot");
            Assert.Equal(0, (await RunAsync("/bin/sh", [command, "local-images", "init"])).ExitCode);

            var scenario = Path.Combine(copiedDeployments, "local-images");
            var envPath = Path.Combine(scenario, ".env");
            var firstEnv = SHA256.HashData(await File.ReadAllBytesAsync(envPath));
            var activeKid = (await File.ReadAllTextAsync(Path.Combine(scenario, "jwt", "active-kid"))).Trim();
            var firstPrivateKey = SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(scenario, "jwt", "private", $"{activeKid}.pem")));

            Assert.Equal(0, (await RunAsync("/bin/sh", [command, "local-images", "init"])).ExitCode);
            Assert.Equal(firstEnv, SHA256.HashData(await File.ReadAllBytesAsync(envPath)));
            Assert.Equal(firstPrivateKey, SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(scenario, "jwt", "private", $"{activeKid}.pem"))));

            (string source, string destination, string content)[] fixtures =
            {
                ("workspace/agents/agent.bin", "agent-workspaces/agent.bin", "agent-data"),
                ("workspace/data/route/artifact.bin", "route-data/artifact.bin", "route-data"),
                ("workspace/tools/tool.bin", "workspace/tools/tool.bin", "tool-data"),
                ("workspace/.tool-scratch/scratch.bin", "workspace/.tool-scratch/scratch.bin", "scratch-data")
            };
            foreach (var (source, _, content) in fixtures)
            {
                var path = Path.Combine(scenario, source);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, content);
            }
            await File.WriteAllTextAsync(
                envPath,
                (await File.ReadAllTextAsync(envPath)).Replace(
                    "OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL=admin@example.invalid",
                    "OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL=admin@migration.test",
                    StringComparison.Ordinal));
            await File.AppendAllTextAsync(envPath, "\nOPENPARROT_IDENTITY_JWT_SIGNING_KEY=legacy-must-disappear\n");

            var fakeBin = Path.Combine(root, "bin");
            Directory.CreateDirectory(fakeBin);
            var fakeDocker = Path.Combine(fakeBin, "docker");
            await File.WriteAllTextAsync(fakeDocker, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(fakeDocker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var environment = new Dictionary<string, string?>
            {
                ["OPENPARROT_AUTHORITY_MIGRATION_BACKUP_CONFIRMED"] = "yes",
                ["PATH"] = $"{fakeBin}:{Environment.GetEnvironmentVariable("PATH")}" 
            };

            var firstMigration = await RunAsync("/bin/sh", [command, "local-images", "migrate-authorities"], environment);
            Assert.True(firstMigration.ExitCode == 0, firstMigration.StandardError);
            foreach (var (source, destination, content) in fixtures)
            {
                if (source != destination) Assert.False(File.Exists(Path.Combine(scenario, source)));
                var destinationPath = Path.Combine(scenario, destination);
                Assert.True(File.Exists(destinationPath));
                Assert.Equal(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)), SHA256.HashData(await File.ReadAllBytesAsync(destinationPath)));
            }
            Assert.DoesNotContain("OPENPARROT_IDENTITY_JWT_SIGNING_KEY", await File.ReadAllTextAsync(envPath), StringComparison.Ordinal);
            Assert.NotEmpty(Directory.GetFiles(scenario, ".env.pre-op10.*"));
            Assert.False(Directory.Exists(Path.Combine(scenario, "tools", "legacy-quarantine")));
            Assert.False(Directory.Exists(Path.Combine(scenario, "tool-scratch")));
            var compose = await File.ReadAllTextAsync(Path.Combine(scenario, "compose.yml"));
            Assert.DoesNotContain("/workspace/tools", compose, StringComparison.Ordinal);
            Assert.DoesNotContain("tool-scratch", compose, StringComparison.Ordinal);

            var beforeSecondMigration = fixtures.ToDictionary(
                fixture => fixture.destination,
                fixture => SHA256.HashData(File.ReadAllBytes(Path.Combine(scenario, fixture.destination))));
            var secondMigration = await RunAsync("/bin/sh", [command, "local-images", "migrate-authorities"], environment);
            Assert.True(secondMigration.ExitCode == 0, secondMigration.StandardError);
            foreach (var (_, destination, _) in fixtures)
            {
                Assert.Equal(beforeSecondMigration[destination], SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(scenario, destination))));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string StandardError)> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var standardError = process.StandardError.ReadToEndAsync();
        _ = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await standardError);
    }
}
