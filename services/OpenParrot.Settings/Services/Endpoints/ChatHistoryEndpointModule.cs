using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns chat-history warning settings.
/// </summary>
internal sealed class ChatHistoryEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/chat-history", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.GetChatHistorySettingsAsync(cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ChatHistorySettingsRead, adminOnly: true)
        .WithName("app.GetChatHistorySettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get chat history settings";
            m.Tags = new List<string> { "chat-history" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ChatHistorySettingsRead);
        });

        routes.MapPut("/api/settings/chat-history", async (
            ChatHistorySettingsUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.UpsertChatHistorySettingsAsync(request, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ChatHistorySettingsWrite, adminOnly: true)
        .WithName("app.PutChatHistorySettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Update chat history settings";
            m.Tags = new List<string> { "chat-history" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ChatHistorySettingsWrite);
        });

        routes.MapGet("/api/settings/runtime/chat-history", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.GetChatHistorySettingsAsync(cancellationToken));
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.ChatHistoryRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetRuntimeChatHistorySettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime chat history settings";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ChatHistoryRuntimeRead);
        });
    }
}
