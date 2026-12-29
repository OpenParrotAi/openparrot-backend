using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;

namespace OpenParrot.Shared.Security;

/// <summary>Keep certificate-bound connections separate across atomic changes to the current directory link.</summary>
internal sealed class MeshCertificateGeneration(string path, Func<string, HttpMessageHandler> createHandler)
    : HttpMessageHandler
{
    private static readonly AsyncLocal<Lease?> Pinned = new();
    private readonly ConcurrentDictionary<string, Lazy<HttpMessageInvoker>> _clients = new();

    internal sealed class Lease(string path, string version, Lease? previous) : IDisposable
    {
        public string Path { get; } = path;
        public string Version { get; } = version;
        public void Dispose() => Pinned.Value = previous;
    }

    internal static Lease? Pin(IConfiguration config)
    {
        var file = OpenParrotInternalMeshTls.ClientCertificatePath(config);
        if (file is null || Current(file) is not { } target)
            return null;

        return Pinned.Value = new Lease(file, target, Pinned.Value);
    }

    internal static string? Current(string? file)
    {
        if (file is null || Path.GetDirectoryName(file) is not { } directory
            || Path.GetFileName(directory) != "current")
            return null;

        var target = new DirectoryInfo(directory).LinkTarget;
        if (target is null)
            return null;
        if (target.Length != 26 || !target.StartsWith("g-", StringComparison.Ordinal)
            || !target.Skip(2).All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Invalid mesh certificate generation.");
        return Path.Combine(Path.GetDirectoryName(directory)!, target, Path.GetFileName(file));
    }

    internal static string? Resolve(string? file) => Current(file) ?? file;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var pinned = Pinned.Value;
        var file = pinned?.Path == path ? pinned.Version : Current(path)
            ?? throw new InvalidOperationException("Missing mesh certificate generation.");
        var client = _clients.GetOrAdd(file, version =>
            new Lazy<HttpMessageInvoker>(() => new HttpMessageInvoker(createHandler(version))));
        return client.Value.SendAsync(request, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var client in _clients.Values)
                if (client.IsValueCreated)
                    client.Value.Dispose();
        }
        base.Dispose(disposing);
    }
}
