using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using OpenParrot.Connect.Services;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Filesystem;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Skills;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);
var sessionJsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
sessionJsonOptions.Converters.Add(new JsonStringEnumConverter());
var capacityPolicy = new OpenParrotCapacityPolicyOptions(builder.Configuration);

// Add services to the container.
builder.Services.AddHttpClient();
builder.Services.AddSingleton(capacityPolicy);
builder.Services.AddSingleton(AccessTokenLiveStateOptions.Load(builder.Configuration));
builder.Services.AddSingleton<IAccessTokenLiveStateClient, IdentityAccessTokenLiveStateClient>();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
builder.Services.AddEndpointModules(typeof(Program).Assembly);
builder.Services.AddSingleton<AgentSettingsGateway>();
builder.Services.AddSingleton<AttachmentFileStore>();
builder.Services.AddSingleton<IUserLifecycleClient, UserLifecycleClient>();
builder.Services.AddSingleton<AttachmentRetentionPruner>();
builder.Services.AddHostedService<AttachmentRetentionCleanupService>();
builder.Services.AddSingleton<IRootedFileSystem, RootedFileSystem>();
builder.Services.AddSingleton<WorkspaceGateway>();
builder.Services.AddSingleton<WorkflowResultGateway>();
builder.Services.AddSingleton<ConnectIngressRateLimiter>();
builder.Services.AddSingleton<TelegramAgentCatalog>();
builder.Services.AddSingleton<TelegramInboundOffsetStore>();
builder.Services.AddSingleton<TelegramDeliveryQueue>();
builder.Services.AddSingleton<TelegramDeliveryService>();
builder.Services.AddSingleton<TelegramAttachmentService>();
builder.Services.AddSingleton<OpenParrot.Connect.Services.TelegramPendingQuestionCache>(sp =>
    new OpenParrot.Connect.Services.TelegramPendingQuestionCache(
        sp.GetRequiredService<ILogger<OpenParrot.Connect.Services.TelegramPendingQuestionCache>>()));
builder.Services.AddSingleton<OpenParrot.Connect.Services.ITelegramPendingQuestionCache>(sp =>
    sp.GetRequiredService<OpenParrot.Connect.Services.TelegramPendingQuestionCache>());
builder.Services.AddSingleton<OpenParrot.Connect.Services.ConnectQuestionContextCache>(sp =>
    new OpenParrot.Connect.Services.ConnectQuestionContextCache(
        sp.GetRequiredService<ILogger<OpenParrot.Connect.Services.ConnectQuestionContextCache>>()));
builder.Services.AddSingleton<OpenParrot.Connect.Services.IConnectQuestionContextCache>(sp =>
    sp.GetRequiredService<OpenParrot.Connect.Services.ConnectQuestionContextCache>());
builder.Services.AddSingleton<OpenParrot.Connect.Services.TelegramAnswerPoster>();
builder.Services.AddHostedService<TelegramPollingService>();
builder.Services.AddHostedService(static serviceProvider => serviceProvider.GetRequiredService<TelegramDeliveryService>());
builder.Services.AddSingleton<EmailAccountCatalog>();
builder.Services.AddSingleton<EmailDeliveryQueue>();
builder.Services.AddSingleton<EmailDeliveryService>();
builder.Services.AddSingleton<EgressChannelClient>();
builder.Services.AddHostedService<EmailPollingService>();
builder.Services.AddHostedService(static sp => sp.GetRequiredService<EmailDeliveryService>());
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var openApiEnabled = builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
if (openApiEnabled)
{
    builder.Services.AddOpenParrotSwagger("OpenParrot.Connect", "v1",
        "The sole external API ingress for the OpenParrot platform. Proxies authenticated requests " +
        "to Identity, Settings, Route, and Session; owns the Telegram and Email channel integrations; " +
        "and serves the user-facing admin, statistics, and SSE stream endpoints. Every route here is " +
        "documented including the ones that proxy to a backend service (tags indicate the proxy target).");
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
        c.SwaggerEndpoint("/openapi/v1.json", "OpenParrot.Connect v1");
        c.RoutePrefix = "swagger";
    });
}

// Configure the HTTP request pipeline.
app.UseForwardedHeaders();
OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);
app.UseOpenParrotRequestCapacity(capacityPolicy);
app.UseOpenParrotAuthRequestBodyLimit(capacityPolicy);
app.UseOpenParrotBoundedProblemResponses(capacityPolicy);
app.Use(async (httpContext, next) =>
{
    var path = httpContext.Request.Path;
    if (!path.StartsWithSegments("/api")
        || path.Equals("/api/client-compatibility", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase))
    {
        await next(httpContext);
        return;
    }

    var appVersions = httpContext.Request.Headers[ClientCompatibility.AppVersionHeader];
    var contractHeaders = httpContext.Request.Headers[ClientCompatibility.ApiContractsHeader];
    var decision = appVersions.Count <= 1 && contractHeaders.Count <= 1
        ? ClientCompatibility.Evaluate(appVersions.FirstOrDefault(), contractHeaders.FirstOrDefault())
        : ClientCompatibilityDecision.Invalid;
    if (decision.State is "legacy" or "compatible")
    {
        await next(httpContext);
        return;
    }

    if (decision.State == "invalid")
    {
        await Results.Json(new
        {
            type = "https://openparrot.ai/problems/invalid-client-version",
            title = "Invalid app compatibility headers",
            status = StatusCodes.Status400BadRequest,
            code = "invalid_client_version",
            traceId = httpContext.TraceIdentifier,
        }, statusCode: StatusCodes.Status400BadRequest).ExecuteAsync(httpContext);
        return;
    }

    await Results.Json(new
    {
        type = "https://openparrot.ai/problems/client-incompatible",
        title = "OpenParrotAI app update required",
        detail = decision.Message,
        status = StatusCodes.Status409Conflict,
        code = "client_incompatible",
        backendVersion = ClientCompatibility.BackendVersion,
        apiContract = ClientCompatibility.ApiContract,
        minimumAppVersion = ClientCompatibility.MinimumAppVersion,
        traceId = httpContext.TraceIdentifier,
    }, statusCode: StatusCodes.Status409Conflict).ExecuteAsync(httpContext);
});
app.UseMiddleware<AccessTokenLiveStateMiddleware>();
app.Use(async (httpContext, next) =>
{
    try
    {
        await next(httpContext);
    }
    catch (RootedFileSystemException ex) when (!httpContext.Response.HasStarted)
    {
        var mapped = WorkspaceFileService.ToWorkspaceAccessException(ex);
        app.Logger.LogWarning(
            "Rooted filesystem rejected Connect request {Method} {RequestPath} with failure {Failure}.",
            httpContext.Request.Method,
            httpContext.Request.Path,
            ex.Failure);
        await Results.Problem(statusCode: mapped.StatusCode, detail: mapped.Message).ExecuteAsync(httpContext);
    }
});
app.MapEndpointModules();
app.ValidateOpenParrotEndpointPolicies();

app.Run();

public partial class Program;
