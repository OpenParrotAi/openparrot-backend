using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Settings.Services;
using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
var auditOutboxPolicy = OpenParrotAuditOutboxPolicyOptions.Load(builder.Configuration);
builder.Services.AddSingleton(auditOutboxPolicy);
builder.Services.AddSingleton(TimeProvider.System);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
_ = ProviderOriginPolicy.ReadAllowedOrigins(builder.Configuration);
_ = ProviderOriginPolicy.ReadInsecureCredentialOrigins(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var settingsConnectionString = OpenParrotPostgresConnection.PrepareConnectionString(
    builder.Configuration["OpenParrot:SettingsConnectionString"]
        ?? throw new InvalidOperationException("OpenParrot:SettingsConnectionString must be configured."),
    builder.Configuration);
builder.Services.AddDbContext<SettingsDbContext>(options => options.UseNpgsql(settingsConnectionString));
builder.Services.AddScoped<UserErasureHandler>();
builder.Services.AddHttpClient();
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);

var settingsWrappingCertificate = SettingsKeyWrapping.LoadCertificate(builder.Configuration, builder.Environment);

// The Data Protection key ring lives in the Settings database so it is captured by the
// same logical backup as the secrets it protects and is shared across replicas. To harden a raw DB
// backup against disclosure, an operator can additionally wrap the keys with a certificate via
// OpenParrot:Settings:ProtectionCertificatePath (see docs/backup-and-restore.md).
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("OpenParrot.Settings")
    .PersistKeysToDbContext<SettingsDbContext>();
if (settingsWrappingCertificate is not null)
{
    dataProtection.ProtectKeysWithCertificate(settingsWrappingCertificate);
}

builder.Services.AddSingleton<SettingsSecretProtector>();
builder.Services.AddSingleton(NativeExternalTools.IsAvailable
    ? SignedToolBundle.Load(builder.Configuration, builder.Environment)
    : SignedToolBundle.DevelopmentEmpty);
if (NativeExternalTools.IsAvailable)
    builder.Services.AddSingleton<ToolPackageManager>();
builder.Services.AddSingleton<ProviderModelDiscoveryService>();
builder.Services.AddScoped<SettingsStore>();
builder.Services.AddScoped<ProjectStore>();
builder.Services.AddHostedService<ProjectIndexWorker>();
builder.Services.AddHostedService<SettingsSecurityAuditOutboxRelay>();
builder.Services.AddEndpointModules(typeof(Program).Assembly);

var openApiEnabled = builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
if (openApiEnabled)
{
    builder.Services.AddOpenParrotSwagger("OpenParrot.Settings", "v1",
        "Source-of-truth for agents, providers, channels, jobs, skills, tools, MCP servers, and " +
        "personal vaults. The `/api/settings/runtime/*` group is internal-only: it serves " +
        "JIT credentials only to their purpose-scoped Egress service over the internal mTLS mesh.");
}

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotProblemDetails();
app.UseOpenParrotEndpointPolicyEnforcement();

if (openApiEnabled)
{
    app.UseSwagger(c => c.RouteTemplate = "openapi/{documentName}.json");
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/openapi/v1.json", "OpenParrot.Settings v1");
        c.RoutePrefix = "swagger";
    });
}

OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);

await OpenParrotPostgresConnection.ValidateServerVersionAsync(settingsConnectionString);
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
    var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
    await SettingsDatabaseInitialization.MigrateAsync(db, CancellationToken.None);
    if (SettingsKeyWrapping.RunMaintenanceAsync(
            args,
            builder.Configuration,
            db,
            scope.ServiceProvider,
            settingsWrappingCertificate,
            CancellationToken.None).GetAwaiter().GetResult())
    {
        return;
    }
    if (args.Contains("migrate-structural-isolation", StringComparer.OrdinalIgnoreCase))
    {
        if (settingsWrappingCertificate is null)
        {
            throw new InvalidOperationException("The structural isolation migration requires a Settings wrapping certificate.");
        }
        var keyManager = scope.ServiceProvider.GetRequiredService<IKeyManager>();
        var now = DateTimeOffset.UtcNow;
        keyManager.CreateNewKey(now.AddSeconds(-1), now.AddDays(90));
        store.ReprotectAllSecretsForStructuralIsolationAsync(CancellationToken.None).GetAwaiter().GetResult();
        var unwrappedKeys = db.DataProtectionKeys
            .Where(key => key.Xml == null || !key.Xml.Contains("encryptedSecret"))
            .ToList();
        db.DataProtectionKeys.RemoveRange(unwrappedKeys);
        db.SaveChanges();
    }
    SettingsKeyWrapping.ValidateKeyRingAsync(
        db,
        settingsWrappingCertificate is not null,
        CancellationToken.None).GetAwaiter().GetResult();
    store.DeleteBuiltInToolRecordsAsync(CancellationToken.None).GetAwaiter().GetResult();
    store.QuarantineLegacyMcpConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult();
    store.MigrateLegacyTelegramConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult();
    store.MigrateLegacyEmailBindingsAsync(CancellationToken.None).GetAwaiter().GetResult();
    store.MigrateLegacyAgentMemoryToUserScopeAsync(CancellationToken.None).GetAwaiter().GetResult();
    db.Database.ExecuteSqlRaw("UPDATE \"Skills\" SET \"Availability\" = 'User' WHERE \"OwnerUserId\" IS NOT NULL AND (\"Availability\" IS NULL OR \"Availability\" = 'Global')");
}

if (NativeExternalTools.IsAvailable && !string.IsNullOrWhiteSpace(builder.Configuration["OpenParrot:Tools:PackageRoot"]))
{
    await app.Services.GetRequiredService<ToolPackageManager>().ListSignersAsync(CancellationToken.None);
}

if (args.Contains("migrate-structural-isolation", StringComparer.OrdinalIgnoreCase))
{
    return;
}

app.MapEndpointModules();
app.ValidateOpenParrotEndpointPolicies();

app.Run();

public partial class Program;
