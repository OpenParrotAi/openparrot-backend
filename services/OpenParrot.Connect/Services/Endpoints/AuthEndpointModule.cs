using System.Net;
using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/auth/*</c> routes. Two concerns:
/// <list type="bullet">
///   <item>Password reset (<c>/api/auth/password-reset*</c>) - redeem a
///         token, and request reset instructions via the system SMTP account.</item>
///   <item>Pure identity-proxy endpoints (<c>/api/auth/login</c>,
///         <c>refresh</c>, <c>whoami</c>, <c>sessions</c>) - thin
///         forwards to the Identity service.</item>
/// </list>
/// </summary>
internal sealed class AuthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        MapPasswordResetEndpoints(routes);
        MapAuthProxyEndpoints(routes);
    }

    private static void MapPasswordResetEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/auth/password-reset", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
            await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/password-reset",
                forwardBody: true,
                requireInternalKey: false,
                ct: ct,
                forwardAuthClientSource: true))
        .WithName("ProxyPasswordResetRedeem")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces(StatusCodes.Status429TooManyRequests)
        .Produces(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "List password-reset";
            m.Tags = new List<string>
            {
                "password-reset",
            };
            m.Public = true;
        });

        routes.MapPost("/api/auth/password-reset-requests", async (
            HttpContext httpContext,
            PasswordResetRequestRequest request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            EmailAccountCatalog emailAccountCatalog,
            EmailDeliveryQueue deliveryQueue,
            CancellationToken ct) =>
        {
            var neutralResponse = new PasswordResetRequestResponse("If an account exists for that email address, password reset instructions have been sent.");
            if (string.IsNullOrWhiteSpace(request.Email))
            {
                return Results.BadRequest(new { error = "Email is required." });
            }

            var identityClient = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            using var identityRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/password-reset-requests")
            {
                Content = JsonContent.Create(request, options: ForwardingHelpers.CreateSessionJsonOptions())
            };
            identityRequest.Headers.TryAddWithoutValidation(
                AuthRequestSecurity.ClientSourceHeader,
                AuthRequestSecurity.ResolveConnectSourceFingerprint(httpContext, config));
            using var identityResponse = await identityClient.SendAsync(identityRequest, ct);

            if (identityResponse.StatusCode == HttpStatusCode.TooManyRequests)
            {
                CopyRateLimitHeaders(identityResponse, httpContext.Response);
                return Results.Json(
                    new { error = "Too many password-reset requests. Try again later." },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (identityResponse.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return Results.Json(
                    new { error = "Password recovery is temporarily unavailable." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (identityResponse.StatusCode == HttpStatusCode.NoContent)
            {
                return Results.Accepted("/api/auth/password-reset-requests", neutralResponse);
            }

            if (!identityResponse.IsSuccessStatusCode)
            {
                return Results.Accepted("/api/auth/password-reset-requests", neutralResponse);
            }

            var issued = await identityResponse.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(ForwardingHelpers.CreateSessionJsonOptions(), ct);
            if (issued is null)
            {
                return Results.Accepted("/api/auth/password-reset-requests", neutralResponse);
            }

            var account = await emailAccountCatalog.GetAccountAsync(PasswordResetHelpers.SystemEmailAccountId, ct);
            if (account is null || !account.Enabled || string.IsNullOrWhiteSpace(account.SmtpHost) || string.IsNullOrWhiteSpace(account.FromAddress))
            {
                return Results.Accepted("/api/auth/password-reset-requests", neutralResponse);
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

            return Results.Accepted("/api/auth/password-reset-requests", neutralResponse);
        })
        .WithName("RequestPasswordReset")
        .Produces<PasswordResetRequestResponse>(StatusCodes.Status202Accepted)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces(StatusCodes.Status429TooManyRequests)
        .Produces(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "Request password-reset instructions";
            m.Tags = new List<string>
            {
                "password-reset-requests",
            };
            m.Public = true;
        });
    }

    private static void MapAuthProxyEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/auth/login", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
            await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/login",
                forwardBody: true,
                requireInternalKey: false,
                ct: ct,
                forwardAuthClientSource: true))
        .WithName("ProxyAuthLogin")
        .Produces<AuthTokenResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces(StatusCodes.Status429TooManyRequests)
        .Produces(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "List login";
            m.Tags = new List<string>
            {
                "login",
            };
            m.Public = true;
        });

        routes.MapPost("/api/auth/refresh", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
            await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/refresh",
                forwardBody: true,
                requireInternalKey: false,
                ct: ct,
                forwardAuthClientSource: true))
        .WithName("ProxyAuthRefresh")
        .WithOpenParrot(m =>
        {
            m.Summary = "List refresh";
            m.Tags = new List<string>
            {
                "refresh",
            };
            m.Public = true;
        });

        routes.MapPost("/api/auth/logout", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
            await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/logout",
                forwardBody: true,
                requireInternalKey: false,
                ct: ct,
                forwardAuthClientSource: true))
        .WithName("ProxyAuthLogout")
        .WithOpenParrot(m =>
        {
            m.Summary = "Revoke a refresh-token session";
            m.Tags = new List<string> { "logout" };
            m.Public = true;
        });

        routes.MapGet("/api/auth/whoami", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Get,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/whoami",
                forwardBody: false,
                requireInternalKey: false,
                forwardAuthorization: true,
                ct: ct);
        })
        .WithName("ProxyWhoami")
        .WithOpenParrot(m =>
        {
            m.Summary = "List whoami";
            m.Tags = new List<string>
            {
                "whoami",
            };
        });

        routes.MapGet("/api/auth/sessions", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            bool? includeRevoked,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentitySessionsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var target = $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/sessions";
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
                requireInternalKey: false,
                forwardAuthorization: true,
                ct: ct);
        })
        .WithName("ProxyListOwnSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "List sessions";
            m.Tags = new List<string>
            {
                "sessions",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsRead);
        });

        routes.MapDelete("/api/auth/sessions/{sessionId}", async (
            HttpContext httpContext,
            string sessionId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentitySessionsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Delete,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/sessions/{Uri.EscapeDataString(sessionId)}",
                forwardBody: false,
                requireInternalKey: false,
                forwardAuthorization: true,
                ct: ct);
        })
        .WithName("ProxyRevokeOwnSession")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get sessions sessionId";
            m.Tags = new List<string>
            {
                "sessions",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsWrite);
        });

        routes.MapDelete("/api/auth/sessions", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentitySessionsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Delete,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/auth/sessions",
                forwardBody: false,
                requireInternalKey: false,
                forwardAuthorization: true,
                ct: ct);
        })
        .WithName("ProxyRevokeAllOwnSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get sessions";
            m.Tags = new List<string>
            {
                "sessions",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsWrite);
        });
    }

    private static void CopyRateLimitHeaders(HttpResponseMessage upstream, HttpResponse downstream)
    {
        if (upstream.Headers.RetryAfter is { } retryAfter)
        {
            downstream.Headers.RetryAfter = retryAfter.Delta is { } delta
                ? Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : retryAfter.Date?.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (upstream.Headers.TryGetValues(AuthRequestSecurity.RateLimitPolicyHeader, out var policies))
        {
            downstream.Headers[AuthRequestSecurity.RateLimitPolicyHeader] = policies.FirstOrDefault();
        }
    }
}
