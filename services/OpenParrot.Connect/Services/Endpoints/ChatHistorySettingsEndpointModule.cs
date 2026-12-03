using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class ChatHistorySettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/settings/chat-history", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.ChatHistorySettingsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Get,
                $"{UrlHelpers.ResolveSettingsBaseUrl(config)}/api/settings/chat-history",
                forwardBody: false,
                requireInternalKey: true,
                ct: cancellationToken);
        })
        .WithName("ProxyGetChatHistorySettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get chat history settings";
            m.Tags = new List<string> { "chat-history" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ChatHistorySettingsRead);
        });

        routes.MapPut("/api/admin/settings/chat-history", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.ChatHistorySettingsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Put,
                $"{UrlHelpers.ResolveSettingsBaseUrl(config)}/api/settings/chat-history",
                forwardBody: true,
                requireInternalKey: true,
                ct: cancellationToken);
        })
        .WithName("ProxyPutChatHistorySettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Update chat history settings";
            m.Tags = new List<string> { "chat-history" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ChatHistorySettingsWrite);
        });
    }
}
