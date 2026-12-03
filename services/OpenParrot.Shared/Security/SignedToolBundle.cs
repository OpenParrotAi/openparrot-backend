using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Security;

public sealed class SignedToolBundle
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly IReadOnlyDictionary<string, ToolDefinition> _definitions;
    private readonly IReadOnlyDictionary<string, string> _files;
    private readonly string? _managedRoot;
    private readonly IHostEnvironment? _environment;
    private bool HasManagedIndex => !string.IsNullOrWhiteSpace(_managedRoot)
        && File.Exists(Path.Combine(Path.GetFullPath(_managedRoot), "index.json"));

    private SignedToolBundle(
        string root,
        IReadOnlyDictionary<string, ToolDefinition> definitions,
        IReadOnlyDictionary<string, string> files,
        string? managedRoot = null,
        IHostEnvironment? environment = null)
    {
        Root = root;
        _definitions = definitions;
        _files = files;
        _managedRoot = managedRoot;
        _environment = environment;
    }

    public string Root { get; }
    public IReadOnlyCollection<ToolDefinition> Definitions => HasManagedIndex
        ? ReadManagedPackages().Select(entry => LoadManaged(entry).Find(entry.Name)!).ToArray()
        : _definitions.Values.ToArray();
    public static SignedToolBundle DevelopmentEmpty { get; } = new(
        string.Empty,
        new Dictionary<string, ToolDefinition>(),
        new Dictionary<string, string>());
    public ToolDefinition? Find(string name)
    {
        var managed = ReadManagedPackages().FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
        return managed is null
            ? HasManagedIndex ? null : _definitions.GetValueOrDefault(name)
            : LoadManaged(managed).Find(name);
    }

    public IReadOnlyCollection<ManagedToolPackage> ManagedPackages => ReadManagedPackages();
    public string? GetManagedRevision(string name) =>
        ReadManagedPackages().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.Revision;
    public ToolOperatorConstraints? GetConstraints(string name) =>
        ReadManagedPackages().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.Constraints;

    public static void ValidateConstraints(ToolDefinition definition, ToolOperatorConstraints? constraints)
    {
        if (constraints is null) return;
        if (constraints.TimeoutMs is { } timeout && (timeout <= 0 || timeout > definition.TimeoutMs))
            throw new InvalidOperationException("The timeout may only be reduced.");
        if (constraints.MaxOutputBytes is { } output && (output <= 0
            || definition.Command?.MaxOutputBytes is { } signedOutput && output > signedOutput))
            throw new InvalidOperationException("The output limit may only be reduced.");
        if (constraints.NetworkAccess is { } network
            && network != definition.Command?.NetworkAccess && network != ExternalToolNetworkAccess.None)
            throw new InvalidOperationException("The network mode may only be disabled.");
        if (constraints.AllowedAgents is { } agents && definition.AllowedAgents is { Count: > 0 } signedAgents
            && agents.Except(signedAgents, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidOperationException("The agent restriction may not expand the signed allowance.");
        if (constraints.AllowedChannels is { } channels && definition.AllowedChannels is { Count: > 0 } signedChannels
            && channels.Except(signedChannels).Any())
            throw new InvalidOperationException("The channel restriction may not expand the signed allowance.");
    }

    public bool IsExecutable(string name)
    {
        var entry = ReadManagedPackages().FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        return entry is null ? !HasManagedIndex && _definitions.ContainsKey(name)
            : entry.Enabled && !entry.SignerRevoked && IsSignerTrusted(entry);
    }

    public string GetFileDigest(string toolName, string relativePath)
    {
        var entry = ReadManagedPackages().FirstOrDefault(item => string.Equals(item.Name, toolName, StringComparison.OrdinalIgnoreCase));
        if (entry is null && HasManagedIndex) throw new InvalidOperationException("The tool is not installed.");
        return entry is null ? GetFileDigest(relativePath) : LoadManaged(entry).GetFileDigest(relativePath);
    }
    public string GetFileDigest(string relativePath)
    {
        var path = NormalizeRelativePath(relativePath);
        return _files.TryGetValue(path, out var digest)
            ? digest
            : throw new InvalidOperationException("The requested tool entrypoint is not in the signed bundle.");
    }

    public static SignedToolBundle Load(IConfiguration configuration, IHostEnvironment environment,
        bool requireCurrentCertificate = true)
    {
        var rootValue = configuration["OpenParrot:Tools:SignedBundleRoot"];
        var certificateValue = configuration["OpenParrot:Tools:SigningCertificatePath"];
        if (string.IsNullOrWhiteSpace(rootValue) || string.IsNullOrWhiteSpace(certificateValue))
        {
            if (environment.IsProduction())
            {
                throw new InvalidOperationException(
                    "OpenParrot:Tools:SignedBundleRoot and OpenParrot:Tools:SigningCertificatePath are required in Production.");
            }
            return new SignedToolBundle(string.Empty,
                new Dictionary<string, ToolDefinition>(),
                new Dictionary<string, string>(),
                configuration["OpenParrot:Tools:PackageRoot"], environment);
        }

        var root = Path.GetFullPath(rootValue);
        var manifestPath = ResolveRegularFile(root, "manifest.json");
        var signaturePath = ResolveRegularFile(root, "manifest.sig");
        var manifestBytes = File.ReadAllBytes(manifestPath);
        if (manifestBytes.Length is 0 or > 4 * 1024 * 1024)
        {
            throw new InvalidOperationException("The signed tool manifest is empty or exceeds its size limit.");
        }
        var signature = Convert.FromBase64String(File.ReadAllText(signaturePath).Trim());
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(Path.GetFullPath(certificateValue));
        if (requireCurrentCertificate && (certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow
            || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            )
        {
            throw new InvalidOperationException("The tool signing certificate is not currently valid.");
        }
        using var rsa = certificate.GetRSAPublicKey()
            ?? throw new InvalidOperationException("The tool signing certificate must contain an RSA public key.");
        if (!rsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
        {
            throw new InvalidOperationException("The signed tool manifest signature is invalid.");
        }

        var manifest = JsonSerializer.Deserialize<ToolBundleManifest>(manifestBytes, JsonOptions)
            ?? throw new InvalidOperationException("The signed tool manifest is invalid.");
        if (manifest.Version != 1 || manifest.Tools.Count > 256 || manifest.Files.Count > 4096)
        {
            throw new InvalidOperationException("The signed tool manifest version or entry count is invalid.");
        }

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in manifest.Files.Concat(manifest.Tools.Select(static tool => new ToolBundleFile(tool.DefinitionPath, tool.Sha256))))
        {
            var digest = NormalizeDigest(entry.Sha256);
            if (!files.TryAdd(NormalizeRelativePath(entry.Path), digest))
            {
                throw new InvalidOperationException($"Duplicate signed tool bundle path '{entry.Path}'.");
            }
            var path = ResolveRegularFile(root, entry.Path);
            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actual),
                    System.Text.Encoding.ASCII.GetBytes(digest)))
            {
                throw new InvalidOperationException($"Signed tool bundle hash mismatch for '{entry.Path}'.");
            }
        }

        var definitions = new Dictionary<string, ToolDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Tools)
        {
            var definition = JsonSerializer.Deserialize<ToolDefinition>(
                File.ReadAllBytes(ResolveRegularFile(root, entry.DefinitionPath)),
                JsonOptions) ?? throw new InvalidOperationException($"Tool definition '{entry.DefinitionPath}' is invalid.");
            if (!definition.IsExternal() || definition.Command is null || definition.Command.InheritEnvironment)
            {
                throw new InvalidOperationException($"Signed tool '{definition.Name}' is not a permitted external definition.");
            }
            if (!definitions.TryAdd(definition.Name, definition))
            {
                throw new InvalidOperationException($"Duplicate signed tool name '{definition.Name}'.");
            }
        }

        return new SignedToolBundle(root, definitions, files,
            configuration["OpenParrot:Tools:PackageRoot"], environment);
    }

    public void VerifyDefinition(ToolDefinition definition, string expectedDigest)
    {
        var managed = ReadManagedPackages().FirstOrDefault(entry => string.Equals(entry.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
        if (managed is not null)
        {
            if (!managed.Enabled || managed.SignerRevoked || !IsSignerTrusted(managed))
                throw new InvalidOperationException("The managed tool is disabled or its signer is revoked.");
            LoadManaged(managed).VerifyDefinition(definition, expectedDigest);
            return;
        }
        if (HasManagedIndex) throw new InvalidOperationException("The tool is not installed.");
        if (string.IsNullOrEmpty(Root)) return;
        var authoritative = Find(definition.Name)
            ?? throw new InvalidOperationException("The tool is not present in the signed bundle.");
        var actual = ToolRunnerDefinitionDigest.Compute(authoritative);
        if (!string.Equals(actual, expectedDigest, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(actual, ToolRunnerDefinitionDigest.Compute(definition), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The tool definition does not match the signed bundle.");
        }
    }

    /// <summary>
    /// Re-verifies and copies the authoritative bundle into an execution-private
    /// directory. The worker mounts this stage read-only and deletes it after the
    /// process exits, preventing a shared-path replacement race between
    /// verification and execution.
    /// </summary>
    public string? StageVerifiedFiles(string workspaceRoot, string? toolName = null)
    {
        if (toolName is not null)
        {
            var managed = ReadManagedPackages().FirstOrDefault(entry => string.Equals(entry.Name, toolName, StringComparison.OrdinalIgnoreCase));
            if (managed is not null)
            {
                if (!managed.Enabled || managed.SignerRevoked || !IsSignerTrusted(managed))
                    throw new InvalidOperationException("The managed tool is disabled or its signer is revoked.");
                return LoadManaged(managed).StageVerifiedFiles(workspaceRoot);
            }
            if (HasManagedIndex) throw new InvalidOperationException("The tool is not installed.");
        }
        if (string.IsNullOrEmpty(Root)) return null;

        var parent = Path.Combine(Path.GetFullPath(workspaceRoot), ".tool-bundle-stage");
        Directory.CreateDirectory(parent);
        var parentInfo = new DirectoryInfo(parent);
        if (parentInfo.LinkTarget is not null || (parentInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The signed tool staging directory must not be a link.");
        var stage = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var pair in _files.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                var source = ResolveRegularFile(Root, pair.Key);
                var destination = ResolveStagePath(stage, pair.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, overwrite: false);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
                }

                using var copied = File.OpenRead(destination);
                var copiedDigest = Convert.ToHexString(SHA256.HashData(copied)).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(
                        System.Text.Encoding.ASCII.GetBytes(copiedDigest),
                        System.Text.Encoding.ASCII.GetBytes(pair.Value)))
                {
                    throw new InvalidOperationException($"Signed tool bundle changed while staging '{pair.Key}'.");
                }
            }
            return stage;
        }
        catch
        {
            CleanupStage(stage);
            throw;
        }
    }

    public static void CleanupStage(string? stage)
    {
        if (!string.IsNullOrWhiteSpace(stage) && Directory.Exists(stage))
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    private static string ResolveRegularFile(string root, string relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        var segments = normalized.Split('/');
        var fullPath = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        if (!fullPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !File.Exists(fullPath)
            || File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException($"Tool bundle file '{relativePath}' is missing or unsafe.");
        }
        return fullPath;
    }

    private static string ResolveStagePath(string stage, string relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        var fullPath = Path.GetFullPath(Path.Combine(stage, Path.Combine(normalized.Split('/'))));
        var normalizedStage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stage));
        if (!fullPath.StartsWith(normalizedStage + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Tool bundle staging path escaped its execution root.");
        }
        return fullPath;
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException("Tool bundle paths must be relative.");
        }
        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(static segment => segment is "." or ".."))
        {
            throw new InvalidOperationException("Tool bundle path traversal is not allowed.");
        }
        return string.Join('/', segments);
    }

    private static string NormalizeDigest(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || normalized.Any(static c => !Uri.IsHexDigit(c)))
        {
            throw new InvalidOperationException("Tool bundle SHA-256 digest is invalid.");
        }
        return normalized;
    }

    private IReadOnlyCollection<ManagedToolPackage> ReadManagedPackages()
    {
        if (string.IsNullOrWhiteSpace(_managedRoot)) return [];
        var indexPath = Path.Combine(Path.GetFullPath(_managedRoot), "index.json");
        if (!File.Exists(indexPath)) return [];
        var index = JsonSerializer.Deserialize<ManagedToolIndex>(File.ReadAllBytes(indexPath), JsonOptions)
            ?? throw new InvalidOperationException("The managed tool index is invalid.");
        if (index.Packages.Count > 256 || index.Packages.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() > 1))
            throw new InvalidOperationException("The managed tool index contains duplicate or excessive entries.");
        return index.Packages;
    }

    private SignedToolBundle LoadManaged(ManagedToolPackage entry)
    {
        if (_environment is null || string.IsNullOrWhiteSpace(_managedRoot))
            throw new InvalidOperationException("The managed tool catalog is unavailable.");
        var revision = NormalizeDigest(entry.Revision);
        var fingerprint = NormalizeDigest(entry.SignerFingerprint);
        var root = Path.GetFullPath(_managedRoot);
        var bundlePath = Path.Combine(root, "revisions", revision);
        var manifestPath = Path.Combine(bundlePath, "manifest.json");
        if (!File.Exists(manifestPath)
            || !string.Equals(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(manifestPath))).ToLowerInvariant(),
                revision, StringComparison.Ordinal))
            throw new InvalidOperationException("The managed package revision does not match its manifest.");
        var certificatePath = Path.Combine(root, "signers", fingerprint + ".crt");
        using (var certificate = X509CertificateLoader.LoadCertificateFromFile(certificatePath))
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant(),
                    fingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("The managed tool signer fingerprint is invalid.");
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Tools:SignedBundleRoot"] = bundlePath,
            ["OpenParrot:Tools:SigningCertificatePath"] = certificatePath
        }).Build();
        var bundle = Load(configuration, _environment, requireCurrentCertificate: false);
        var definition = bundle.Find(entry.Name);
        if (definition is null || !string.Equals(definition.Name, entry.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The managed package does not contain the expected tool.");
        return bundle;
    }

    private bool IsSignerTrusted(ManagedToolPackage entry)
    {
        if (string.IsNullOrWhiteSpace(_managedRoot)) return false;
        var signersPath = Path.Combine(Path.GetFullPath(_managedRoot), "signers.json");
        if (!File.Exists(signersPath)) return false;
        using var document = JsonDocument.Parse(File.ReadAllBytes(signersPath));
        var now = DateTimeOffset.UtcNow;
        return document.RootElement.EnumerateArray().Any(signer =>
            signer.GetProperty("fingerprint").GetString() == entry.SignerFingerprint
            && !signer.GetProperty("revoked").GetBoolean()
            && signer.GetProperty("notBefore").GetDateTimeOffset() <= now
            && signer.GetProperty("notAfter").GetDateTimeOffset() > now);
    }

    public sealed record ManagedToolPackage(
        string Name,
        string Revision,
        string SignerFingerprint,
        string SignerName,
        bool Enabled,
        bool SignerRevoked,
        DateTimeOffset InstalledAt,
        ToolOperatorConstraints? Constraints = null);

    public sealed record ToolOperatorConstraints(
        int? TimeoutMs = null,
        int? MaxOutputBytes = null,
        ExternalToolNetworkAccess? NetworkAccess = null,
        IReadOnlyList<string>? AllowedAgents = null,
        IReadOnlyList<ChannelKind>? AllowedChannels = null);

    public sealed record ManagedToolIndex(IReadOnlyList<ManagedToolPackage> Packages);

    private sealed record ToolBundleManifest(
        int Version,
        IReadOnlyList<ToolBundleTool> Tools,
        IReadOnlyList<ToolBundleFile> Files);
    private sealed record ToolBundleTool(string DefinitionPath, string Sha256);
    private sealed record ToolBundleFile(string Path, string Sha256);
}
