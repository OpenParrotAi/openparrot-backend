using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/admin/users/*</c> admin routes. Mostly identity-proxy
/// forwards; the agent-assignments endpoints call the local
/// <see cref="AgentSettingsGateway"/>; the password-resets endpoint
/// additionally queues a reset email via the system SMTP account.
/// </summary>
internal sealed class AdminUsersEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        MapUserCrudEndpoints(routes);
        MapUserAgentAssignmentEndpoints(routes);
        MapUserAvatarEndpoints(routes);
        MapUserPasswordResetEndpoint(routes);
        MapUserSessionEndpoints(routes);
        MapUserUsageLimitEndpoints(routes);
    }

    private static void MapUserCrudEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/users", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Get,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users",
                forwardBody: false,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyListUsers")
        .WithOpenParrot(m =>
        {
            m.Summary = "List users";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapPost("/api/admin/users", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users",
                forwardBody: true,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyCreateUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "List users";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapMethods("/api/admin/users/{userId}", new[] { "PATCH" }, async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Patch,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}",
                forwardBody: true,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyUpdateUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapDelete("/api/admin/users/{userId}", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Delete,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}",
                forwardBody: false,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyDeleteUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }

    private static void MapUserAgentAssignmentEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/users/{userId}/agents", async (
            HttpContext httpContext,
            string userId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);
            if (authResult is not null)
            {
                return authResult;
            }

            try
            {
                return Results.Ok(await gateway.GetUserAgentAssignmentsAsync(userId, ct));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("GetUserAgentAssignments")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId agents";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapPut("/api/admin/users/{userId}/agents", async (
            HttpContext httpContext,
            string userId,
            UserAgentAssignmentsUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            try
            {
                return Results.Ok(await gateway.ReplaceUserAgentAssignmentsAsync(userId, request, ct));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("ReplaceUserAgentAssignments")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId agents";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }

    private static void MapUserUsageLimitEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/users/{userId}/usage-limit", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/usage-limits/users/{Uri.EscapeDataString(userId)}";
            return await ForwardingHelpers.ForwardSessionGetAsync<UserUsageLimitStatus>(httpClientFactory, config, url, ct);
        })
        .WithName("GetAdminUserUsageLimit")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get user usage limit";
            m.Tags = new List<string> { "users", "usage-limits" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapPut("/api/admin/users/{userId}/usage-limit", async (
            HttpContext httpContext,
            string userId,
            UserUsageLimitUpsert request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/usage-limits/users/{Uri.EscapeDataString(userId)}";
            return await ForwardingHelpers.ForwardSessionWriteAsync<UserUsageLimitUpsert, UserUsageLimitStatus>(
                httpClientFactory,
                config,
                HttpMethod.Put,
                url,
                request,
                ct);
        })
        .WithName("UpsertAdminUserUsageLimit")
        .WithOpenParrot(m =>
        {
            m.Summary = "Set user usage limit";
            m.Tags = new List<string> { "users", "usage-limits" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapPost("/api/admin/users/{userId}/usage-limit/reset", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/usage-limits/users/{Uri.EscapeDataString(userId)}/reset";
            return await ForwardingHelpers.ForwardSessionWriteAsync<object, UserUsageLimitStatus>(
                httpClientFactory,
                config,
                HttpMethod.Post,
                url,
                new { },
                ct);
        })
        .WithName("ResetAdminUserUsageLimit")
        .WithOpenParrot(m =>
        {
            m.Summary = "Reset user usage limit";
            m.Tags = new List<string> { "users", "usage-limits" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }

    private static void MapUserAvatarEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/users/{userId}/avatar", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Get,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/avatar",
                forwardBody: false,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyGetUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId avatar";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapPut("/api/admin/users/{userId}/avatar", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Put,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/avatar",
                forwardBody: true,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyPutUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId avatar";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapDelete("/api/admin/users/{userId}/avatar", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Delete,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/avatar",
                forwardBody: false,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyDeleteUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId avatar";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }

    private static void MapUserPasswordResetEndpoint(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/admin/users/{userId}/password-resets", async (
            HttpContext httpContext,
            string userId,
            PasswordResetIssueRequest? request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            EmailAccountCatalog emailAccountCatalog,
            EmailDeliveryQueue deliveryQueue,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var account = await emailAccountCatalog.GetAccountAsync(PasswordResetHelpers.SystemEmailAccountId, ct);
            if (account is null || !account.Enabled || string.IsNullOrWhiteSpace(account.SmtpHost) || string.IsNullOrWhiteSpace(account.FromAddress))
            {
                return Results.BadRequest(new { error = "Configure the system password reset SMTP account before sending reset instructions." });
            }

            var identityClient = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var identityResponse = await identityClient.PostAsJsonAsync(
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/password-resets",
                request ?? new PasswordResetIssueRequest(),
                ForwardingHelpers.CreateSessionJsonOptions(),
                ct);
            if (!identityResponse.IsSuccessStatusCode)
            {
                return await IdentityProxyHelpers.ForwardIdentityErrorAsync(identityResponse, ct);
            }

            var issued = await identityResponse.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(ForwardingHelpers.CreateSessionJsonOptions(), ct);
            if (issued is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Identity service returned an empty password reset response");
            }

            var deliveryId = Guid.NewGuid().ToString("N");
            await deliveryQueue.QueueAsync(new QueuedEmailDelivery(deliveryId, new EmailOutboundMessage(
                AgentId: "system",
                AccountId: PasswordResetHelpers.SystemEmailAccountId,
                To: [issued.Email],
                Cc: null,
                Subject: "Reset your OpenParrot password",
                BodyText: PasswordResetHelpers.BuildText(issued.DisplayName, issued.Token, issued.ExpiresAt),
                BodyHtml: PasswordResetHelpers.BuildHtml(issued.DisplayName, issued.Token, issued.ExpiresAt),
                AttachmentPaths: null,
                InReplyToMessageId: null,
                BypassAgentRoutingValidation: true), DateTimeOffset.UtcNow), ct);

            return Results.Accepted(
                $"/api/admin/users/{Uri.EscapeDataString(userId)}/password-resets/{deliveryId}",
                new PasswordResetDispatchResponse(issued.UserId, issued.Email, issued.ExpiresAt, deliveryId));
        })
        .WithName("IssuePasswordReset")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId password-resets";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }

    private static void MapUserSessionEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/users/{userId}/sessions", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            bool? includeRevoked,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var target = $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/sessions";
            if (includeRevoked == true)
            {
                target += "?includeRevoked=true";
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Get,
                target,
                forwardBody: false,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyListUserSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId sessions";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapDelete("/api/admin/users/{userId}/sessions/{sessionId}", async (
            HttpContext httpContext,
            string userId,
            string sessionId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Delete,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/sessions/{Uri.EscapeDataString(sessionId)}",
                forwardBody: false,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyRevokeUserSession")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId sessions sessionId";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapDelete("/api/admin/users/{userId}/sessions", async (
            HttpContext httpContext,
            string userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Delete,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/sessions",
                forwardBody: false,
                requireInternalKey: true,
                ct: ct);
        })
        .WithName("ProxyRevokeAllUserSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId sessions";
            m.Tags = new List<string>
            {
                "users",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }
}
