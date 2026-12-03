using OpenParrot.Monitor.Services;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
builder.Services.AddHttpClient(DockerProxyClient.ClientName, client =>
    client.BaseAddress = new Uri((builder.Configuration["OpenParrot:Monitoring:DockerProxyBaseUrl"] ?? "http://localhost:2375").TrimEnd('/') + "/"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MonitorCollectionHealth>();
builder.Services.AddSingleton<DockerProxyClient>();
builder.Services.AddSingleton<MonitorSettingsClient>();
builder.Services.AddHostedService<MonitorCollectorService>();

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotEndpointPolicyEnforcement();
app.MapGet("/healthz", (MonitorCollectionHealth health) =>
{
    var snapshot = health.Snapshot();
    return Results.Json(snapshot, statusCode: snapshot.Healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
}).WithOpenParrot(m => { m.Summary = "Check Monitor health"; m.Public = true; });
app.ValidateOpenParrotEndpointPolicies();
app.Run();

public partial class Program;
