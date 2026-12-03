using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Tools;

namespace OpenParrot.Settings.Services;

public sealed record ToolSignerRecord(string Fingerprint, string Name, string CertificatePem,
    DateTimeOffset NotBefore, DateTimeOffset NotAfter, bool Revoked = false);
public sealed record ToolSignerCreate(string Name, string CertificatePem);
public sealed record ToolPackageUpload(string FileName, string Base64Data);
public sealed record ToolPackagePreview(string UploadId, string Name, string Revision,
    string SignerName, string SignerFingerprint, bool IsUpdate, string Description,
    int TimeoutMs, string NetworkAccess, IReadOnlyList<string> RuntimeFields, DateTimeOffset ExpiresAt);
public sealed record ToolPackageInstall(string UploadId, bool AcceptRightsExpansion = false);
public sealed record ToolConfigurationUpdate(bool Enabled, string ExpectedRevision,
    SignedToolBundle.ToolOperatorConstraints? Constraints = null);

/// <summary>Only Settings can publish managed package files and the active index.</summary>
public sealed class ToolPackageManager(IConfiguration configuration, IHostEnvironment environment)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true
    };
    private const int UploadLimit = 64 * 1024 * 1024;
    private const long ExpandedLimit = 256L * 1024 * 1024;
    private string Root => Path.GetFullPath(configuration["OpenParrot:Tools:PackageRoot"]
        ?? throw new InvalidOperationException("OpenParrot:Tools:PackageRoot is required to manage tool packages."));
    private string IndexPath => Path.Combine(Root, "index.json");
    private string SignersPath => Path.Combine(Root, "signers.json");

    public async Task<IReadOnlyList<ToolSignerRecord>> ListSignersAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try { Initialize(); return ReadSigners(); }
        finally { Gate.Release(); }
    }

    public async Task<ToolSignerRecord> AddSignerAsync(ToolSignerCreate request, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Initialize();
            if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 100)
                throw new ArgumentException("Signer name is required and must be at most 100 characters.");
            using var cert = X509Certificate2.CreateFromPem(request.CertificatePem);
            if (cert.GetRSAPublicKey() is null) throw new ArgumentException("An RSA certificate is required.");
            if (cert.NotBefore.ToUniversalTime() > DateTime.UtcNow || cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
                throw new ArgumentException("The certificate is not currently valid.");
            var fingerprint = Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
            var signers = ReadSigners().ToList();
            if (signers.Any(x => x.Fingerprint == fingerprint)) throw new InvalidOperationException("Signer already exists.");
            var signer = new ToolSignerRecord(fingerprint, request.Name.Trim(), cert.ExportCertificatePem(),
                cert.NotBefore.ToUniversalTime(), cert.NotAfter.ToUniversalTime());
            var certPath = Path.Combine(Root, "signers", fingerprint + ".crt");
            Directory.CreateDirectory(Path.GetDirectoryName(certPath)!);
            File.WriteAllText(certPath, signer.CertificatePem);
            signers.Add(signer);
            WriteAtomic(SignersPath, signers);
            return signer;
        }
        finally { Gate.Release(); }
    }

    public async Task<ToolSignerRecord> RevokeSignerAsync(string fingerprint, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Initialize();
            var signers = ReadSigners().ToList();
            var index = signers.FindIndex(x => x.Fingerprint == fingerprint);
            if (index < 0) throw new KeyNotFoundException("Signer not found.");
            signers[index] = signers[index] with { Revoked = true };
            WriteAtomic(SignersPath, signers);
            var packages = ReadIndex().Packages.Select(x => x.SignerFingerprint == fingerprint
                ? x with { SignerRevoked = true } : x).ToArray();
            WriteAtomic(IndexPath, new SignedToolBundle.ManagedToolIndex(packages));
            return signers[index];
        }
        finally { Gate.Release(); }
    }

    public Task<ToolPackagePreview> StageAsync(ToolPackageUpload upload, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(upload.Base64Data) || upload.Base64Data.Length > ((UploadLimit + 2) / 3) * 4 + 4)
            throw new ArgumentException("Tool package exceeds the 64 MiB upload limit.");
        return StageBytesAsync(upload.FileName, Convert.FromBase64String(upload.Base64Data), ct);
    }

    public async Task<ToolPackagePreview> StageBytesAsync(string fileName, byte[] bytes, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Initialize();
            if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a ZIP package.");
            if (bytes.Length is 0 or > UploadLimit) throw new ArgumentException("Tool package exceeds the 64 MiB upload limit.");
            var uploadId = Guid.NewGuid().ToString("N");
            var uploadRoot = Path.Combine(Root, "uploads", uploadId);
            var bundleRoot = Path.Combine(uploadRoot, "bundle");
            Directory.CreateDirectory(bundleRoot);
            try
            {
                using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
                if (archive.Entries.Count > 4100) throw new ArgumentException("Too many package entries.");
                long expanded = 0;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in archive.Entries)
                {
                    var path = entry.FullName.Replace('\\', '/');
                    var parts = path.Split('/');
                    if (parts.Length == 0 || parts.Any(x => x is "." or "..")
                        || path.StartsWith('/') || path.Contains(':') || !seen.Add(path)
                        || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
                        throw new ArgumentException("The package contains an unsafe or duplicate path.");
                    if (path.EndsWith('/'))
                    {
                        if (parts.SkipLast(1).Any(x => x.Length == 0)) throw new ArgumentException("Unsafe archive directory.");
                        continue;
                    }
                    if (parts.Any(x => x.Length == 0)) throw new ArgumentException("Unsafe archive path.");
                    if (path is not ("manifest.json" or "manifest.sig")
                        && !path.StartsWith("definitions/", StringComparison.Ordinal)
                        && !path.StartsWith("files/", StringComparison.Ordinal))
                        throw new ArgumentException("The package contains an unexpected file.");
                    expanded = checked(expanded + entry.Length);
                    if (expanded > ExpandedLimit) throw new ArgumentException("Expanded package exceeds 256 MiB.");
                    var destination = Path.Combine(bundleRoot, Path.Combine(parts));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using (var output = File.Create(destination))
                    using (var input = entry.Open())
                    {
                        var chunk = new byte[64 * 1024];
                        long actual = 0;
                        int read;
                        while ((read = input.Read(chunk)) > 0)
                        {
                            actual = checked(actual + read);
                            if (actual > entry.Length || expanded - entry.Length + actual > ExpandedLimit)
                                throw new ArgumentException("Expanded package exceeds its declared size or 256 MiB.");
                            output.Write(chunk, 0, read);
                        }
                        if (actual != entry.Length) throw new ArgumentException("Archive entry length changed.");
                    }
                    if (!OperatingSystem.IsWindows() && path.StartsWith("files/", StringComparison.Ordinal))
                    {
                        var executable = (entry.ExternalAttributes >> 16 & 0b001_001_001) != 0;
                        File.SetUnixFileMode(destination, executable ? UnixFileMode.UserRead | UnixFileMode.UserExecute
                            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                            : UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    }
                }
                var manifestPath = Path.Combine(bundleRoot, "manifest.json");
                var manifest = File.ReadAllBytes(manifestPath);
                using (var document = JsonDocument.Parse(manifest))
                {
                    var signedPaths = new HashSet<string>(StringComparer.Ordinal) { "manifest.json", "manifest.sig" };
                    foreach (var item in document.RootElement.GetProperty("tools").EnumerateArray())
                        signedPaths.Add(item.GetProperty("definitionPath").GetString()!);
                    foreach (var item in document.RootElement.GetProperty("files").EnumerateArray())
                        signedPaths.Add(item.GetProperty("path").GetString()!);
                    if (!seen.Where(x => !x.EndsWith('/')).ToHashSet(StringComparer.Ordinal).SetEquals(signedPaths))
                        throw new ArgumentException("The package contains unsigned files or omits signed files.");
                }
                var revision = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant();
                var eligible = ReadSigners().Where(x => !x.Revoked
                    && x.NotBefore <= DateTimeOffset.UtcNow && x.NotAfter > DateTimeOffset.UtcNow).ToArray();
                ToolSignerRecord? signer = null;
                SignedToolBundle? verified = null;
                foreach (var candidate in eligible)
                {
                    try
                    {
                        verified = Verify(bundleRoot, Path.Combine(Root, "signers", candidate.Fingerprint + ".crt"));
                        signer = candidate;
                        break;
                    }
                    catch (CryptographicException) { }
                    catch (InvalidOperationException) { }
                }
                if (signer is null || verified is null) throw new ArgumentException("No trusted signer validates this package.");
                var definition = verified.Definitions.SingleOrDefault()
                    ?? throw new ArgumentException("A package must contain exactly one tool.");
                if (BuiltInToolCatalog.CreateDictionary().ContainsKey(definition.Name))
                    throw new ArgumentException("The tool name collides with a built-in tool.");
                if (definition.Command is null || definition.Command.Sandbox != OpenParrot.Shared.Llm.ExternalToolSandboxMode.GVisor)
                    throw new ArgumentException("The tool must use the gVisor sandbox.");
                _ = verified.GetFileDigest(definition.Command.Path);
                var existing = ReadIndex().Packages.FirstOrDefault(x => string.Equals(x.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
                if (existing is not null && existing.SignerName != signer.Name)
                    throw new ArgumentException("Updates must be signed by the same publisher.");
                var preview = new ToolPackagePreview(uploadId, definition.Name, revision,
                    signer.Name, signer.Fingerprint, existing is not null,
                    definition.Description, definition.TimeoutMs, definition.Command.NetworkAccess.ToString(),
                    definition.RuntimeConfigSchema?.Select(x => x.Label).ToArray() ?? [],
                    DateTimeOffset.UtcNow.AddHours(24));
                WriteAtomic(Path.Combine(uploadRoot, "preview.json"), preview);
                return preview;
            }
            catch
            {
                Directory.Delete(uploadRoot, recursive: true);
                throw;
            }
        }
        finally { Gate.Release(); }
    }

    public async Task<ToolPackagePreview?> GetPreviewAsync(string uploadId, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Initialize();
            var path = PreviewPath(uploadId);
            if (!File.Exists(path)) return null;
            var preview = JsonSerializer.Deserialize<ToolPackagePreview>(File.ReadAllBytes(path), JsonOptions);
            return preview?.ExpiresAt > DateTimeOffset.UtcNow ? preview : null;
        }
        finally { Gate.Release(); }
    }

    public async Task<SignedToolBundle.ManagedToolPackage> InstallAsync(ToolPackageInstall request, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Initialize();
            var previewPath = PreviewPath(request.UploadId);
            var preview = JsonSerializer.Deserialize<ToolPackagePreview>(File.ReadAllBytes(previewPath), JsonOptions)
                ?? throw new ArgumentException("Upload not found.");
            if (preview.ExpiresAt <= DateTimeOffset.UtcNow) throw new ArgumentException("Upload expired.");
            var signer = ReadSigners().SingleOrDefault(x => x.Fingerprint == preview.SignerFingerprint && !x.Revoked
                && x.NotBefore <= DateTimeOffset.UtcNow && x.NotAfter > DateTimeOffset.UtcNow)
                ?? throw new ArgumentException("The signer is no longer trusted.");
            var uploadRoot = Path.GetDirectoryName(previewPath)!;
            var bundleRoot = Path.Combine(uploadRoot, "bundle");
            var verified = Verify(bundleRoot, Path.Combine(Root, "signers", signer.Fingerprint + ".crt"));
            var definition = verified.Definitions.Single();
            var revision = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(bundleRoot, "manifest.json")))).ToLowerInvariant();
            if (revision != preview.Revision || definition.Name != preview.Name)
                throw new ArgumentException("The uploaded package changed.");
            var index = ReadIndex().Packages.ToList();
            var previous = index.FirstOrDefault(x => string.Equals(x.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
            if (previous is not null)
            {
                if (previous.SignerName != signer.Name) throw new ArgumentException("Publisher changed.");
                if (previous.Revision == revision) return previous;
                var old = Verify(Path.Combine(Root, "revisions", previous.Revision),
                    Path.Combine(Root, "signers", previous.SignerFingerprint + ".crt")).Find(definition.Name)
                    ?? throw new InvalidOperationException("The existing tool revision is missing.");
                if (ExpandsRights(old, definition) && !request.AcceptRightsExpansion)
                    throw new ArgumentException("The update expands execution rights and requires explicit acceptance.");
                index.Remove(previous);
            }
            var destination = Path.Combine(Root, "revisions", revision);
            if (!Directory.Exists(destination)) Directory.Move(bundleRoot, destination);
            var retainedConstraints = previous?.Constraints;
            try { SignedToolBundle.ValidateConstraints(definition, retainedConstraints); }
            catch (InvalidOperationException) { retainedConstraints = null; }
            var installed = new SignedToolBundle.ManagedToolPackage(definition.Name, revision,
                signer.Fingerprint, signer.Name, false, false, DateTimeOffset.UtcNow, retainedConstraints);
            index.Add(installed);
            WriteAtomic(IndexPath, new SignedToolBundle.ManagedToolIndex(index));
            return installed;
        }
        finally { Gate.Release(); }
    }

    public async Task<SignedToolBundle.ManagedToolPackage> SetEnabledAsync(string name, bool enabled, string expectedRevision, CancellationToken ct)
        => await SetConfigurationAsync(name, new ToolConfigurationUpdate(enabled, expectedRevision), ct);

    public async Task<SignedToolBundle.ManagedToolPackage> SetConfigurationAsync(string name,
        ToolConfigurationUpdate request, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Initialize();
            var index = ReadIndex().Packages.ToList();
            var position = index.FindIndex(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (position < 0) throw new KeyNotFoundException("Tool not found.");
            var existing = index[position];
            if (existing.Revision != request.ExpectedRevision) throw new InvalidOperationException("Tool revision changed.");
            if (request.Enabled && (existing.SignerRevoked || !ReadSigners().Any(x =>
                    x.Fingerprint == existing.SignerFingerprint && !x.Revoked
                    && x.NotBefore <= DateTimeOffset.UtcNow && x.NotAfter > DateTimeOffset.UtcNow)))
                throw new InvalidOperationException("The signer is revoked or expired.");
            var constraints = request.Constraints ?? existing.Constraints;
            var definition = Verify(Path.Combine(Root, "revisions", existing.Revision),
                Path.Combine(Root, "signers", existing.SignerFingerprint + ".crt")).Find(name)
                ?? throw new InvalidOperationException("The signed tool is missing.");
            SignedToolBundle.ValidateConstraints(definition, constraints);
            index[position] = existing with { Enabled = request.Enabled, Constraints = constraints };
            WriteAtomic(IndexPath, new SignedToolBundle.ManagedToolIndex(index));
            return index[position];
        }
        finally { Gate.Release(); }
    }

    public async Task DeleteAsync(string name, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Initialize();
            var index = ReadIndex().Packages.Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            WriteAtomic(IndexPath, new SignedToolBundle.ManagedToolIndex(index));
        }
        finally { Gate.Release(); }
    }

    private SignedToolBundle Verify(string bundleRoot, string certificatePath)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Tools:SignedBundleRoot"] = bundleRoot,
            ["OpenParrot:Tools:SigningCertificatePath"] = certificatePath
        }).Build();
        return SignedToolBundle.Load(config, environment);
    }

    private static bool ExpandsRights(OpenParrot.Shared.Llm.ToolDefinition old,
        OpenParrot.Shared.Llm.ToolDefinition next)
    {
        static int NetworkRank(OpenParrot.Shared.Llm.ExternalToolNetworkAccess mode) => mode switch
        {
            OpenParrot.Shared.Llm.ExternalToolNetworkAccess.Allow => 2,
            OpenParrot.Shared.Llm.ExternalToolNetworkAccess.Loopback => 1,
            _ => 0
        };
        static bool Broadens<T>(IReadOnlyList<T>? before, IReadOnlyList<T>? after) =>
            before is { Count: > 0 } && (after is not { Count: > 0 } || after.Except(before).Any());
        return next.TimeoutMs > old.TimeoutMs
            || NetworkRank(next.Command!.NetworkAccess) > NetworkRank(old.Command!.NetworkAccess)
            || (next.Command.MaxOutputBytes ?? int.MaxValue) > (old.Command.MaxOutputBytes ?? int.MaxValue)
            || Broadens(old.AllowedAgents, next.AllowedAgents)
            || Broadens(old.AllowedChannels, next.AllowedChannels);
    }

    private void Initialize()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(Root, "uploads"));
        Directory.CreateDirectory(Path.Combine(Root, "revisions"));
        Directory.CreateDirectory(Path.Combine(Root, "signers"));
        if (!File.Exists(IndexPath)) WriteAtomic(IndexPath, new SignedToolBundle.ManagedToolIndex([]));
        if (!File.Exists(SignersPath)) WriteAtomic(SignersPath, Array.Empty<ToolSignerRecord>());
        var initialCert = configuration["OpenParrot:Tools:SigningCertificatePath"];
        if (!string.IsNullOrWhiteSpace(initialCert) && File.Exists(initialCert) && ReadSigners().Count == 0)
        {
            using var cert = X509CertificateLoader.LoadCertificateFromFile(initialCert);
            var fingerprint = Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
            var signer = new ToolSignerRecord(fingerprint, "Deployment signer", cert.ExportCertificatePem(),
                cert.NotBefore.ToUniversalTime(), cert.NotAfter.ToUniversalTime());
            File.WriteAllText(Path.Combine(Root, "signers", fingerprint + ".crt"), signer.CertificatePem);
            WriteAtomic(SignersPath, new[] { signer });
        }
        var current = ReadIndex();
        var legacyRoot = configuration["OpenParrot:Tools:SignedBundleRoot"];
        var migrationMarker = Path.Combine(Root, "legacy-import.complete");
        if (current.Packages.Count == 0 && !File.Exists(migrationMarker) && !string.IsNullOrWhiteSpace(legacyRoot)
            && File.Exists(Path.Combine(legacyRoot, "manifest.json")))
        {
            var legacy = Verify(legacyRoot, initialCert
                ?? throw new InvalidOperationException("The legacy signing certificate is missing."));
            if (legacy.Definitions.Count > 0)
            {
                var revision = Convert.ToHexString(SHA256.HashData(
                    File.ReadAllBytes(Path.Combine(legacyRoot, "manifest.json")))).ToLowerInvariant();
                var destination = Path.Combine(Root, "revisions", revision);
                if (!Directory.Exists(destination))
                {
                    Directory.CreateDirectory(destination);
                    foreach (var file in Directory.EnumerateFiles(legacyRoot, "*", SearchOption.AllDirectories))
                    {
                        var relative = Path.GetRelativePath(legacyRoot, file);
                        var target = Path.Combine(destination, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(file, target);
                        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(file));
                    }
                }
                var signer = ReadSigners().Single();
                WriteAtomic(IndexPath, new SignedToolBundle.ManagedToolIndex(legacy.Definitions.Select(definition =>
                    new SignedToolBundle.ManagedToolPackage(definition.Name, revision, signer.Fingerprint,
                        signer.Name, true, false, DateTimeOffset.UtcNow)).ToArray()));
            }
            File.WriteAllText(migrationMarker, DateTimeOffset.UtcNow.ToString("O"));
        }
        foreach (var directory in Directory.EnumerateDirectories(Path.Combine(Root, "uploads")))
        {
            var previewPath = Path.Combine(directory, "preview.json");
            if (File.Exists(previewPath))
            {
                var preview = JsonSerializer.Deserialize<ToolPackagePreview>(File.ReadAllBytes(previewPath), JsonOptions);
                if (preview?.ExpiresAt > DateTimeOffset.UtcNow) continue;
            }
            if (Directory.GetCreationTimeUtc(directory) < DateTime.UtcNow.AddHours(-24))
                Directory.Delete(directory, recursive: true);
        }
    }
    private IReadOnlyList<ToolSignerRecord> ReadSigners() =>
        JsonSerializer.Deserialize<ToolSignerRecord[]>(File.ReadAllBytes(SignersPath), JsonOptions) ?? [];
    private SignedToolBundle.ManagedToolIndex ReadIndex() =>
        JsonSerializer.Deserialize<SignedToolBundle.ManagedToolIndex>(File.ReadAllBytes(IndexPath), JsonOptions)
        ?? throw new InvalidOperationException("Tool package index is invalid.");
    private string PreviewPath(string uploadId)
    {
        if (uploadId.Length != 32 || uploadId.Any(x => !Uri.IsHexDigit(x)))
            throw new ArgumentException("Invalid upload id.");
        return Path.Combine(Root, "uploads", uploadId, "preview.json");
    }
    private static void WriteAtomic<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
