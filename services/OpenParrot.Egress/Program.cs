using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using OpenParrot.Egress.Llm;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);
var egressPolicy = new EgressPolicyOptions(builder.Configuration);
builder.Services.AddSingleton(egressPolicy);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = egressPolicy.RequestBodyBytes);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = egressPolicy.RequestBodyBytes);

builder.Services.AddHttpClient();
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
builder.Services.AddSingleton<IOutboundDnsResolver, SystemOutboundDnsResolver>();
builder.Services.AddSingleton<OutboundHttpClientFactory>();
builder.Services.AddSingleton<IOutboundHttpClientFactory>(sp => sp.GetRequiredService<OutboundHttpClientFactory>());
builder.Services.AddSingleton<ProviderConnectionScope>();
builder.Services.AddSingleton<IProviderOutboundClientFactory, ProviderOutboundClientFactory>();
builder.Services.AddSingleton<SettingsRuntimeClient>();
builder.Services.AddSingleton<ISettingsRuntimeClient>(sp => sp.GetRequiredService<SettingsRuntimeClient>());
builder.Services.AddSingleton<ProviderDiscoveryService>();
builder.Services.AddSingleton<ProviderCompletionService>();
builder.Services.AddSingleton<ProjectEmbeddingService>();
builder.Services.AddSingleton<WebFetchService>();
builder.Services.AddSingleton<WebSearchService>();
builder.Services.AddSingleton<McpBroker>();
builder.Services.AddSingleton<EmailChannelBroker>();
builder.Services.AddSingleton<TelegramChannelBroker>();
builder.Services.AddSingleton<ILlmProviderClient, OpenAiProviderClient>();
builder.Services.AddSingleton<ILlmProviderClient, ClaudeProviderClient>();
builder.Services.AddSingleton<ILlmProviderClient, GeminiProviderClient>();
builder.Services.AddSingleton<ILlmProviderClient, LMStudioProviderClient>();
builder.Services.AddSingleton<ILlmProviderClient, OllamaProviderClient>();
builder.Services.AddSingleton<ILlmProviderClient, OpenRouterProviderClient>();

var openApiEnabled = builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
if (openApiEnabled)
{
    builder.Services.AddOpenParrotSwagger(
        "OpenParrot.Egress",
        "v1",
        "Purpose-scoped outbound broker for provider completion/discovery and built-in web tools.");
}

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotProblemDetails();
app.UseOpenParrotEndpointPolicyEnforcement();
_ = ProviderOriginPolicy.ReadAllowedOrigins(app.Configuration);
_ = ProviderOriginPolicy.ReadInsecureCredentialOrigins(app.Configuration);

if (openApiEnabled)
{
    app.UseSwagger(c => c.RouteTemplate = "openapi/{documentName}.json");
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/openapi/v1.json", "OpenParrot.Egress v1");
        c.RoutePrefix = "swagger";
    });
}

OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "egress" }))
    .WithName("EgressHealth")
    .WithOpenParrot(metadata =>
    {
        metadata.Summary = "Check Egress service health";
        metadata.Tags.Add("health");
        metadata.Public = true;
    });

RequireInternalService(app.MapPost("/api/egress/projects/embed", async (ProjectEmbedRequest request, ProjectEmbeddingService service, CancellationToken ct) =>
    Results.Ok(await service.EmbedAsync(request, ct))), OpenParrotCapabilities.ProjectEmbed, OpenParrotServicePrincipals.Settings)
    .WithName("EmbedProjectText").WithOpenParrot(m => { m.Summary = "Embed bounded text using a configured local model"; m.Internal = true; m.RequiredScopes.Add(OpenParrotCapabilities.ProjectEmbed); });

RequireInternalService(
    app.MapPost("/api/egress/providers/discovery", async (
        EgressProviderDiscoveryRequest request,
        ProviderDiscoveryService discovery,
        CancellationToken cancellationToken) =>
    {
        try
        {
            return Results.Ok(new EgressProviderDiscoveryResponse(
                await discovery.DiscoverAsync(request, cancellationToken)));
        }
        catch (EgressOperationException ex)
        {
            return Results.Ok(new EgressProviderDiscoveryResponse([], ex.Failure));
        }
    }),
    OpenParrotCapabilities.EgressProviderDiscover,
    OpenParrotServicePrincipals.Settings)
    .WithName("DiscoverProviderModels")
    .WithOpenParrot(metadata =>
    {
        metadata.Summary = "Discover models at an approved provider origin";
        metadata.Tags.Add("providers");
        metadata.RequiredScopes.Add(OpenParrotCapabilities.EgressProviderDiscover);
        metadata.Internal = true;
    });

RequireInternalService(
    app.MapPost("/api/egress/channels/email/poll", async (
        EgressEmailPollRequest request,
        EmailChannelBroker broker,
        CancellationToken cancellationToken) => Results.Ok(await broker.PollAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressEmailPoll,
    OpenParrotServicePrincipals.Connect)
    .WithName("PollEmailChannel")
    .WithOpenParrot(m => { m.Summary = "Poll a configured email account"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressEmailPoll); m.Internal = true; });

RequireInternalService(
    app.MapPost("/api/egress/channels/email/send", async (
        EgressEmailSendRequest request,
        EmailChannelBroker broker,
        CancellationToken cancellationToken) => Results.Ok(await broker.SendAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressEmailSend,
    OpenParrotServicePrincipals.Connect,
    OpenParrotServicePrincipals.Route)
    .WithName("SendEmailChannel")
    .WithOpenParrot(m => { m.Summary = "Send through a configured email account"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressEmailSend); m.Internal = true; });

RequireInternalService(
    app.MapPost("/api/egress/channels/email/fetch", async (
        EgressEmailFetchRequest request,
        EmailChannelBroker broker,
        CancellationToken cancellationToken) => Results.Ok(await broker.FetchAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressEmailPoll,
    OpenParrotServicePrincipals.Connect)
    .WithName("FetchEmailChannel")
    .WithOpenParrot(m => { m.Summary = "Fetch bounded messages from a configured email account"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressEmailPoll); m.Internal = true; });

RequireInternalService(
    app.MapPost("/api/egress/channels/email/mark", async (
        EgressEmailMarkRequest request,
        EmailChannelBroker broker,
        CancellationToken cancellationToken) => Results.Ok(await broker.MarkAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressEmailPoll,
    OpenParrotServicePrincipals.Connect)
    .WithName("MarkEmailChannel")
    .WithOpenParrot(m => { m.Summary = "Update a message read state"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressEmailPoll); m.Internal = true; });

RequireInternalService(
    app.MapPost("/api/egress/channels/email/test", async (
        EgressEmailTestRequest request,
        EmailChannelBroker broker,
        CancellationToken cancellationToken) => Results.Ok(await broker.TestAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressEmailTest,
    OpenParrotServicePrincipals.Connect)
    .WithName("TestEmailChannel")
    .WithOpenParrot(m => { m.Summary = "Test supplied email connection settings"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressEmailTest); m.Internal = true; });

RequireInternalService(
    app.MapPost("/api/egress/providers/complete", async (
        EgressProviderCompletionRequest request,
        ProviderCompletionService completion,
        CancellationToken cancellationToken) =>
        Results.Ok(await completion.CompleteAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressProviderComplete,
    OpenParrotServicePrincipals.Route)
    .WithName("CompleteProviderTurn")
    .WithOpenParrot(metadata =>
    {
        metadata.Summary = "Complete a secret-free turn through the configured provider";
        metadata.Tags.Add("providers");
        metadata.RequiredScopes.Add(OpenParrotCapabilities.EgressProviderComplete);
        metadata.Internal = true;
    });

RequireInternalService(app.MapPost("/api/egress/channels/telegram/send", async (EgressTelegramSendRequest request, TelegramChannelBroker broker, CancellationToken ct) => Results.Ok(await broker.SendAsync(request, ct))), OpenParrotCapabilities.EgressTelegramSend, OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Route)
    .WithName("SendTelegramChannel").WithOpenParrot(m => { m.Summary = "Send through a configured Telegram channel"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressTelegramSend); m.Internal = true; });
RequireInternalService(app.MapPost("/api/egress/channels/telegram/poll", async (EgressTelegramPollRequest request, TelegramChannelBroker broker, CancellationToken ct) => Results.Ok(await broker.PollAsync(request, ct))), OpenParrotCapabilities.EgressTelegramPoll, OpenParrotServicePrincipals.Connect)
    .WithName("PollTelegramChannel").WithOpenParrot(m => { m.Summary = "Poll a configured Telegram channel"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressTelegramPoll); m.Internal = true; });
RequireInternalService(app.MapPost("/api/egress/channels/telegram/action", async (EgressTelegramActionRequest request, TelegramChannelBroker broker, CancellationToken ct) => Results.Ok(await broker.ActionAsync(request, ct))), OpenParrotCapabilities.EgressTelegramSend, OpenParrotServicePrincipals.Connect)
    .WithName("TelegramChatAction").WithOpenParrot(m => { m.Summary = "Set a Telegram chat action"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressTelegramSend); m.Internal = true; });
RequireInternalService(app.MapPost("/api/egress/channels/telegram/callback", async (EgressTelegramCallbackRequest request, TelegramChannelBroker broker, CancellationToken ct) => Results.Ok(await broker.CallbackAsync(request, ct))), OpenParrotCapabilities.EgressTelegramSend, OpenParrotServicePrincipals.Connect)
    .WithName("AnswerTelegramCallback").WithOpenParrot(m => { m.Summary = "Answer a Telegram callback"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressTelegramSend); m.Internal = true; });
RequireInternalService(app.MapPost("/api/egress/channels/telegram/edit", async (EgressTelegramEditRequest request, TelegramChannelBroker broker, CancellationToken ct) => Results.Ok(await broker.EditAsync(request, ct))), OpenParrotCapabilities.EgressTelegramSend, OpenParrotServicePrincipals.Connect)
    .WithName("EditTelegramMessage").WithOpenParrot(m => { m.Summary = "Edit a Telegram message"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressTelegramSend); m.Internal = true; });
RequireInternalService(app.MapPost("/api/egress/channels/telegram/file", async (EgressTelegramFileRequest request, TelegramChannelBroker broker, CancellationToken ct) => Results.Ok(await broker.DownloadAsync(request, ct))), OpenParrotCapabilities.EgressTelegramPoll, OpenParrotServicePrincipals.Connect)
    .WithName("DownloadTelegramFile").WithOpenParrot(m => { m.Summary = "Download a bounded Telegram file"; m.Tags.Add("channels"); m.RequiredScopes.Add(OpenParrotCapabilities.EgressTelegramPoll); m.Internal = true; });

RequireInternalService(
    app.MapPost("/api/egress/web/fetch", async (
        EgressWebFetchRequest request,
        WebFetchService fetch,
        CancellationToken cancellationToken) =>
        Results.Ok(await fetch.FetchAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressWebFetch,
    OpenParrotServicePrincipals.Route)
    .WithName("FetchPublicWebResource")
    .WithOpenParrot(metadata =>
    {
        metadata.Summary = "Fetch a bounded public web resource";
        metadata.Tags.Add("web");
        metadata.RequiredScopes.Add(OpenParrotCapabilities.EgressWebFetch);
        metadata.Internal = true;
    });

RequireInternalService(
    app.MapPost("/api/egress/search", async (
        EgressWebSearchRequest request,
        WebSearchService search,
        CancellationToken cancellationToken) =>
        Results.Ok(await search.SearchAsync(request, cancellationToken))),
    OpenParrotCapabilities.EgressWebSearch,
    OpenParrotServicePrincipals.Route)
    .WithName("SearchPublicWeb")
    .WithOpenParrot(metadata =>
    {
        metadata.Summary = "Search through a fixed built-in provider";
        metadata.Tags.Add("web");
        metadata.RequiredScopes.Add(OpenParrotCapabilities.EgressWebSearch);
        metadata.Internal = true;
    });

RequireInternalService(app.MapPost("/api/egress/mcp/discover", async (McpDiscoverRequest request, McpBroker broker, CancellationToken ct) =>
    Results.Ok(await broker.DiscoverAsync(request, ct))), OpenParrotCapabilities.EgressMcpDiscover, OpenParrotServicePrincipals.Settings)
    .WithName("EgressDiscoverMcpTools").WithOpenParrot(m => { m.Summary = "Discover tools at a configured MCP endpoint"; m.Internal = true; m.RequiredScopes.Add(OpenParrotCapabilities.EgressMcpDiscover); });
RequireInternalService(app.MapPost("/api/egress/mcp/call", async (McpCallRequest request, McpBroker broker, CancellationToken ct) =>
    Results.Ok(await broker.CallAsync(request, ct))), OpenParrotCapabilities.EgressMcpCall, OpenParrotServicePrincipals.Route)
    .WithName("EgressCallMcpTool").WithOpenParrot(m => { m.Summary = "Call an approved MCP tool revision"; m.Internal = true; m.RequiredScopes.Add(OpenParrotCapabilities.EgressMcpCall); });

app.ValidateOpenParrotEndpointPolicies();

app.Run();

static RouteHandlerBuilder RequireInternalService(
    RouteHandlerBuilder endpoint,
    string capability,
    params string[] allowedServices)
{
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
        var legacyDevelopmentCaller = principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, "internal", StringComparison.OrdinalIgnoreCase)
            && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                configuration, httpContext.RequestServices.GetRequiredService<IHostEnvironment>());
        if (principal?.Kind != OpenParrotPrincipalKind.Internal
            || (!legacyDevelopmentCaller && !allowedServices.Contains(principal.PrincipalName, StringComparer.OrdinalIgnoreCase)))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await next(context);
    });
}

public partial class Program;
