using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddScoped<OpenParrot.Shared.Pricing.BillingCurrencyClient>();
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);

// Add services to the container.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
var sessionConnectionString = OpenParrotPostgresConnection.PrepareConnectionString(
    builder.Configuration["OpenParrot:SessionConnectionString"]
        ?? throw new InvalidOperationException("OpenParrot:SessionConnectionString must be configured."),
    builder.Configuration);
builder.Services.AddDbContext<SessionDbContext>(options => options.UseNpgsql(sessionConnectionString));
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SessionPolicyOptions>();
builder.Services.AddSingleton<AuditEventDetailsSanitizer>();
builder.Services.AddScoped<SessionStore>();
builder.Services.AddScoped<StatisticsService>();
builder.Services.AddScoped<ProviderPricingClient>();
builder.Services.AddScoped<UserUsageLimitService>();
builder.Services.AddScoped<ComputeMonitoringService>();
builder.Services.AddScoped<UserErasureHandler>();
builder.Services.AddSingleton<MonitoringSettingsClient>();
builder.Services.AddHostedService<SessionRetentionCleanupService>();
builder.Services.AddHostedService<MonitoringRetentionCleanupService>();
builder.Services.AddHostedService<MonitoringStaleCollectorService>();
builder.Services.AddEndpointModules(typeof(Program).Assembly);

var openApiEnabled = builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
if (openApiEnabled)
{
    builder.Services.AddOpenParrotSwagger("OpenParrot.Session", "v1",
        "Session, task, run, audit, notification, usage, and statistics storage for OpenParrot. " +
        "Most routes are intended for inter-service callers; only `/healthz` is public.");
}

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
_ = app.Services.GetRequiredService<SessionPolicyOptions>();
app.UseOpenParrotProblemDetails();
app.UseOpenParrotEndpointPolicyEnforcement();

if (openApiEnabled)
{
    app.UseSwagger(c => c.RouteTemplate = "openapi/{documentName}.json");
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/openapi/v1.json", "OpenParrot.Session v1");
        c.RoutePrefix = "swagger";
    });
}

OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);

await OpenParrotPostgresConnection.ValidateServerVersionAsync(sessionConnectionString);
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SessionDbContext>();
    db.Database.Migrate();
}

app.MapEndpointModules();
app.ValidateOpenParrotEndpointPolicies();

app.Run();

public partial class Program;
