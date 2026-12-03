using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OpenParrot.ToolRunner;

// This probe grants no authority: execution still uses the fixed launch plan.
internal sealed class SandboxRuntimeProbe(GVisorSandboxOptions options)
{
    internal async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (!OperatingSystem.IsLinux()) return false;
            var info = await DockerDiagnostic.RunAsync(options, ["info", "--format", "{{json .}}"], deadline.Token);
            if (info.ExitCode != 0 || !AcceptsDaemon(info.Output)) return false;
            var image = await DockerDiagnostic.RunAsync(options, ["image", "inspect", options.Image], deadline.Token);
            if (image.ExitCode != 0) return false;
            var network = await DockerDiagnostic.RunAsync(options, ["network", "inspect", options.AllowNetwork], deadline.Token);
            return network.ExitCode == 0 && AcceptsNetwork(network.Output, options.AllowNetwork);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.ComponentModel.Win32Exception
                                   or InvalidOperationException or IOException or JsonException)
        {
            return false;
        }
    }

    internal static bool AcceptsDaemon(string json)
    {
        using var document = JsonDocument.Parse(json);
        var info = document.RootElement;
        return info.ValueKind == JsonValueKind.Object
            && info.TryGetProperty("SecurityOptions", out var security) && security.ValueKind == JsonValueKind.Array
            && security.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "name=rootless")
            && info.TryGetProperty("Runtimes", out var runtimes) && runtimes.ValueKind == JsonValueKind.Object
            && runtimes.TryGetProperty("runsc", out var runtime) && runtime.ValueKind == JsonValueKind.Object
            && IsString(info, "CgroupVersion", "2") && IsString(info, "CgroupDriver", "systemd")
            && IsTrue(info, "MemoryLimit") && IsTrue(info, "PidsLimit") && IsTrue(info, "CpuCfsQuota");
    }

    internal static bool AcceptsNetwork(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        var networks = document.RootElement;
        return networks.ValueKind == JsonValueKind.Array && networks.GetArrayLength() == 1
            && IsString(networks[0], "Name", name) && IsString(networks[0], "Driver", "bridge");
    }

    private static bool IsString(JsonElement value, string key, string expected)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property)
            && property.ValueKind == JsonValueKind.String && property.GetString() == expected;

    private static bool IsTrue(JsonElement value, string key)
        => value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.True;
}

internal static class DockerDiagnostic
{
    internal static async Task<(int ExitCode, string Output)> RunAsync(
        GVisorSandboxOptions options, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = new Process { StartInfo = new ProcessStartInfo
        {
            // The runtime image already includes util-linux. A separate session
            // also lets us reap descendants whose parent exited with a pipe open.
            FileName = "/usr/bin/setsid",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }};
        process.StartInfo.Environment.Clear();
        process.StartInfo.Environment["DOCKER_HOST"] = options.DockerHost;
        process.StartInfo.ArgumentList.Add("--wait");
        process.StartInfo.ArgumentList.Add(options.DockerExecutable);
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start()) return (-1, "");
        var output = ReadAsync(process.StandardOutput, deadline);
        var errors = ReadAsync(process.StandardError, deadline);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, errors);
            return (process.ExitCode, await output);
        }
        finally
        {
            _ = Kill(-process.Id, 9);
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            await deadline.CancelAsync();
            // Observe both readers even on cancellation; never log daemon output.
            try { await Task.WhenAll(output, errors); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int processGroup, int signal);

    private static async Task<string> ReadAsync(StreamReader reader, CancellationTokenSource deadline)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), deadline.Token)) != 0)
        {
            if (output.Length + count > 65_536)
            {
                await deadline.CancelAsync();
                throw new OperationCanceledException(deadline.Token);
            }
            output.Append(buffer, 0, count);
        }
        return output.ToString();
    }
}
