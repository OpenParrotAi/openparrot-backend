using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Identity.Services;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var connectionString = OpenParrotPostgresConnection.PrepareConnectionString(
    builder.Configuration["OpenParrot:IdentityConnectionString"]
        ?? throw new InvalidOperationException("OpenParrot:IdentityConnectionString must be configured."),
    builder.Configuration);
builder.Services.AddDbContext<IdentityDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddHttpClient();
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
builder.Services.AddSingleton(SessionPolicyOptions.Load(builder.Configuration));
var identitySecurityPolicy = IdentitySecurityPolicyOptions.Load(builder.Configuration);
builder.Services.AddSingleton(identitySecurityPolicy);
var authBodyBytes = OpenParrotPolicyConfiguration.RequiredInt64(builder.Configuration, "OpenParrot:Limits:Http:AuthBodyBytes", 1);
var authBodyCeilingBytes = OpenParrotPolicyConfiguration.RequiredInt64(builder.Configuration, "OpenParrot:Limits:Http:AuthBodyCeilingBytes", 1);
OpenParrotPolicyConfiguration.RequireLessThanOrEqual("OpenParrot:Limits:Http:AuthBodyBytes", authBodyBytes,
    "OpenParrot:Limits:Http:AuthBodyCeilingBytes", authBodyCeilingBytes);
builder.Services.AddSingleton(AuthRateLimitOptions.Load(builder.Configuration));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<JwtTokenIssuer>();
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddScoped<UserStore>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<PasswordResetService>();
builder.Services.AddScoped<AuthRateLimitService>();
builder.Services.AddScoped<IAccessTokenStateService, AccessTokenStateService>();
builder.Services.AddScoped<UserErasureService>();
builder.Services.AddSingleton<IdentitySecurityCleanupService>();
builder.Services.AddHostedService(static services => services.GetRequiredService<IdentitySecurityCleanupService>());
builder.Services.AddHostedService<RefreshTokenCleanupService>();
builder.Services.AddHostedService<PersonalVaultProvisioningWorker>();
builder.Services.AddHostedService<UserErasureWorker>();
builder.Services.AddHostedService<SecurityAuditOutboxRelay>();
builder.Services.AddEndpointModules(typeof(Program).Assembly);

var openApiEnabled = builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
if (openApiEnabled)
{
    builder.Services.AddOpenParrotSwagger("OpenParrot.Identity", "v1",
        "Authentication, user management, and session lifecycle for the OpenParrot platform. " +
        "All `/api/identity/users/...` and `/api/identity/auth/sessions` routes require a Bearer " +
        "JWT issued by `POST /api/identity/auth/login`. `/api/identity/internal/token` is the " +
        "inter-service mTLS-gated token issuer.");
}

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotProblemDetails();
app.UseOpenParrotEndpointPolicyEnforcement();
_ = app.Services.GetRequiredService<JwtTokenIssuer>();

if (openApiEnabled)
{
    app.UseSwagger(c => c.RouteTemplate = "openapi/{documentName}.json");
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/openapi/v1.json", "OpenParrot.Identity v1");
        c.RoutePrefix = "swagger";
    });
}

OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);
app.UseOpenParrotAuthRequestBodyLimit(authBodyBytes);

await OpenParrotPostgresConnection.ValidateServerVersionAsync(connectionString);
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
    db.Database.Migrate();
}
await AdminSeeder.SeedAsync(app.Services);

app.MapEndpointModules();
app.ValidateOpenParrotEndpointPolicies();

app.Run();

public partial class Program;
