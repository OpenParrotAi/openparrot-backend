using System.Text.Json.Serialization;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Http.Features;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.ToolRunner;
using OpenParrot.Shared.Configuration;

NativeExternalTools.RequireAvailable();

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
var role = ToolRunnerRole.Resolve(builder.Configuration, args);
var toolRunnerPolicy = new OpenParrotToolRunnerPolicyOptions(builder.Configuration);
builder.Services.AddSingleton(toolRunnerPolicy);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = checked(
    toolRunnerPolicy.EnvelopeBytes + toolRunnerPolicy.InputArchiveBytes + toolRunnerPolicy.MultipartOverheadBytes));
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = checked(
    toolRunnerPolicy.EnvelopeBytes + toolRunnerPolicy.InputArchiveBytes + toolRunnerPolicy.MultipartOverheadBytes));

if (role == ToolRunnerProcessRole.Controller)
{
    OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
    OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
    OpenParrotInternalMeshTls.ConfigureServer(builder);
    OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
    builder.Services.AddSingleton<IToolRunnerSettingsClient, ToolRunnerSettingsClient>();
    builder.Services.AddSingleton<IToolWorkerClient, ToolWorkerClient>();
    builder.Services.AddSingleton(SignedToolBundle.Load(builder.Configuration, builder.Environment));
    builder.Services.AddSingleton<ToolRunnerExecutionStateStore>();
    builder.Services.AddSingleton<ToolRunnerExecutionCoordinator>();

    var openApiEnabled = builder.Environment.IsDevelopment()
        || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
    if (openApiEnabled)
    {
        builder.Services.AddOpenParrotSwagger(
            "OpenParrot.ToolRunner",
            "v1",
            "Internal controller for isolated external-tool executions. The outbound worker is reachable only over its protected Unix socket.");
    }

    if (string.IsNullOrWhiteSpace(builder.Configuration["urls"])
        && !OpenParrotInternalMeshTls.Enabled(builder.Configuration))
    {
        builder.WebHost.UseUrls("http://localhost:5097");
    }
}
else if (role == ToolRunnerProcessRole.Worker)
{
    var socketPath = ToolRunnerSocket.ResolveAndPrepare(builder.Configuration);
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenUnixSocket(socketPath, listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1;
        });
    });
    builder.Services.AddSingleton<ISandboxLauncherClient, GVisorSandboxLauncherClient>();
    builder.Services.AddSingleton<ToolWorkerExecutionEngine>();
    builder.Services.AddSingleton(SignedToolBundle.Load(builder.Configuration, builder.Environment));
    builder.Services.AddHostedService<ToolRunnerSocketPermissionService>();
}
else
{
    var socketPath = ToolRunnerLauncherSocket.ResolveAndPrepare(builder.Configuration);
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenUnixSocket(socketPath, listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1;
        });
    });
    builder.Services.AddSingleton(SignedToolBundle.Load(builder.Configuration, builder.Environment));
    builder.Services.AddSingleton<GVisorSandboxLauncher>();
    builder.Services.AddHostedService<ToolRunnerSocketPermissionService>();
}

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotProblemDetails();
app.UseOpenParrotEndpointPolicyEnforcement();

if (role == ToolRunnerProcessRole.Controller && !app.Environment.IsDevelopment())
{
    // Fail startup before accepting requests if the controller-only durable
    // execution ledger is unavailable or misconfigured.
    _ = app.Services.GetRequiredService<ToolRunnerExecutionStateStore>();
}

if (role == ToolRunnerProcessRole.Controller)
{
    var openApiEnabled = builder.Environment.IsDevelopment()
        || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
    if (openApiEnabled)
    {
        app.UseSwagger(c => c.RouteTemplate = "openapi/{documentName}.json");
        app.UseSwaggerUI(c =>
        {
            c.SwaggerEndpoint("/openapi/v1.json", "OpenParrot.ToolRunner v1");
            c.RoutePrefix = "swagger";
        });
    }

    OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);

    app.MapGet("/healthz", () => Results.Ok(new { status = "ok", role = "controller" }))
        .WithName("ToolRunnerHealth")
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Check ToolRunner controller health";
            metadata.Tags.Add("health");
            metadata.Public = true;
    });
    RequireInternalService(
        app.MapPost("/api/tool-runner/executions", async (
            HttpRequest httpRequest,
            ToolRunnerExecutionCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            if (!httpRequest.HasFormContentType)
            {
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            }
            var form = await httpRequest.ReadFormAsync(cancellationToken);
            var envelope = form["envelope"].ToString();
            if (string.IsNullOrWhiteSpace(envelope) || System.Text.Encoding.UTF8.GetByteCount(envelope) > toolRunnerPolicy.EnvelopeBytes)
            {
                return Results.BadRequest(new { error = "The signed execution envelope is missing or too large." });
            }
            ToolRunnerExecutionRequest? request;
            try { request = JsonSerializer.Deserialize<ToolRunnerExecutionRequest>(envelope, ToolRunnerJson.Options); }
            catch (JsonException) { return Results.BadRequest(new { error = "The signed execution envelope is invalid." }); }
            var validation = ToolRunnerRequestValidator.Validate(request);
            if (validation is not null)
            {
                return Results.BadRequest(new { error = validation });
            }
            byte[]? archive = null;
            var input = form.Files.GetFile("inputArchive");
            if (input is not null)
            {
                if (input.Length is <= 0 || input.Length > toolRunnerPolicy.InputArchiveBytes) return Results.BadRequest(new { error = "The input archive exceeds its size limit." });
                await using var source = input.OpenReadStream();
                using var target = new MemoryStream();
                await source.CopyToAsync(target, cancellationToken);
                archive = target.ToArray();
            }
            var result = await coordinator.ExecuteAsync(request!, archive, cancellationToken);
            byte[]? outputArchive = null;
            if (result.OutputArchiveBase64 is not null)
            {
                outputArchive = Convert.FromBase64String(result.OutputArchiveBase64);
            }
            var publicResult = result with { OutputArchiveBase64 = null, OutputArchiveSha256 = null };
            using var multipart = new MultipartFormDataContent($"openparrot-{Guid.NewGuid():N}");
            multipart.Add(new StringContent(JsonSerializer.Serialize(publicResult, ToolRunnerJson.Options)), "result");
            if (outputArchive is not null)
            {
                var archiveContent = new ByteArrayContent(outputArchive);
                archiveContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tar");
                archiveContent.Headers.Add("X-OpenParrot-SHA256", result.OutputArchiveSha256);
                multipart.Add(archiveContent, "outputArchive", "outputs.tar");
            }
            using var responseBuffer = new MemoryStream();
            await multipart.CopyToAsync(responseBuffer, cancellationToken);
            if (responseBuffer.Length > toolRunnerPolicy.ResponseEnvelopeBytes)
            {
                return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Tool output too large", extensions: new Dictionary<string, object?> { ["code"] = "tool_response_too_large" });
            }
            return Results.Bytes(responseBuffer.ToArray(), multipart.Headers.ContentType!.ToString());
        }),
        OpenParrotCapabilities.ToolRunnerInvoke,
        OpenParrotServicePrincipals.Route)
        .WithName("ExecuteExternalTool")
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Execute an external tool in the isolated worker";
            metadata.Tags.Add("executions");
            metadata.RequiredScopes.Add(OpenParrotCapabilities.ToolRunnerInvoke);
            metadata.Internal = true;
        });
}
else if (role == ToolRunnerProcessRole.Worker)
{
    app.MapGet("/healthz", () => Results.Ok(new { status = "ok", role = "worker" }))
        .MarkOpenParrotLocalTransport();
    app.MapPost("/api/worker/executions", async (
        ToolWorkerExecutionRequest request,
        ToolWorkerExecutionEngine engine,
        CancellationToken cancellationToken) =>
    {
        var validation = ToolRunnerRequestValidator.Validate(request.Execution);
        if (validation is not null)
        {
            return Results.BadRequest(new { error = validation });
        }

        return Results.Ok(await engine.ExecuteAsync(request, cancellationToken));
    }).MarkOpenParrotLocalTransport();
}
else
{
    app.MapGet("/healthz", () => Results.Ok(new { status = "ok", role = "launcher", runtime = "runsc" }))
        .MarkOpenParrotLocalTransport();
    app.MapGet("/readyz", async (GVisorSandboxLauncher launcher, CancellationToken cancellationToken) =>
        await launcher.IsReadyAsync(cancellationToken)
            ? Results.Ok(new { status = "ready", role = "launcher", runtime = "runsc" })
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable))
        .MarkOpenParrotLocalTransport();
    app.MapPost("/api/launcher/executions", async (
        SandboxLaunchRequest request,
        GVisorSandboxLauncher launcher,
        CancellationToken cancellationToken) =>
        Results.Ok(await launcher.ExecuteAsync(request, cancellationToken)))
        .MarkOpenParrotLocalTransport();
}

app.ValidateOpenParrotEndpointPolicies();

static RouteHandlerBuilder RequireInternalService(
    RouteHandlerBuilder endpoint,
    string capability,
    string allowedService)
{
    endpoint.WithMetadata(new OpenParrotExecutableAuthorizationPolicy(
        "internal-service-capability",
        [capability],
        AdminOnly: false,
        AllowedInternalServices: [allowedService]));

    return endpoint.AddEndpointFilter(async (context, next) =>
    {
        var httpContext = context.HttpContext;
        var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var failure = OpenParrotSecurity.Authorize(httpContext, configuration, capability);
        if (failure is not null)
        {
            return failure;
        }

        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind != OpenParrotPrincipalKind.Internal
            || !string.Equals(principal.PrincipalName, allowedService, StringComparison.OrdinalIgnoreCase))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await next(context);
    });
}

app.Run();

public partial class Program;

file static class ToolRunnerJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
}
