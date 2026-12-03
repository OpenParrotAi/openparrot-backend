using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the public (no-auth) authentication routes:
/// <list type="bullet">
///   <item><c>POST /api/identity/auth/login</c></item>
///   <item><c>POST /api/identity/auth/refresh</c></item>
///   <item><c>POST /api/identity/auth/password-reset</c></item>
///   <item><c>POST /api/identity/auth/password-reset-requests</c></item>
/// </list>
/// Login, refresh, logout, and reset redemption are public possession-based
/// operations; reset-token issuance requires the <c>identity:write</c> scope.
/// </summary>
internal sealed class PublicAuthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/identity/auth/login", async (
            HttpContext http,
            LoginRequest request,
            UserStore users,
            AuthRateLimitService rateLimiter,
            IConfiguration configuration,
            TokenService tokens,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
            {
                return Results.BadRequest(new { error = "Email and password are required." });
            }
            if (!IdentityInputPolicy.IsEmailBounded(request.Email) || !IdentityInputPolicy.IsPasswordInputBounded(request.Password))
            {
                return Results.BadRequest(new { error = "Email or password exceeds the allowed length." });
            }

            var source = AuthRequestSecurity.ResolveIdentitySourceFingerprint(http, configuration);
            var sourceLease = await rateLimiter.AcquireAsync(AuthRateLimitPolicies.LoginSource, source, ct);
            if (ToRateLimitResult(http, sourceLease) is { } sourceLimit)
            {
                return sourceLimit;
            }

            var normalizedEmail = IdentityInputPolicy.NormalizeEmail(request.Email);
            var accountLease = await rateLimiter.AcquireAsync(AuthRateLimitPolicies.LoginSourceAccount, $"{source}:{normalizedEmail}", ct);
            if (ToRateLimitResult(http, accountLease) is { } accountLimit)
            {
                return accountLimit;
            }

            var entity = await users.FindEntityByEmailAsync(request.Email, ct);
            if (!users.VerifyPasswordForLogin(entity, request.Password))
            {
                return Results.Json(new { error = "Invalid email or password." }, statusCode: StatusCodes.Status401Unauthorized);
            }
            var response = await tokens.IssueAsync(entity!, request.DeviceName, ct);
            return Results.Ok(response);
        })
        .WithName("Login")
        .Produces<AuthTokenResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces(StatusCodes.Status429TooManyRequests)
        .Produces(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "Email/password login";
            m.Description = "Validates credentials and issues an access token + refresh token pair. " +
                            "The access token is a short-lived JWT; the refresh token is opaque and " +
                            "tied to a session family.";
            m.Tags = new List<string> { "auth" };
            m.Public = true;
        });

        routes.MapPost("/api/identity/auth/refresh", async (
            HttpContext http,
            RefreshTokenRequest request,
            AuthRateLimitService rateLimiter,
            IdentitySecurityPolicyOptions securityPolicy,
            IConfiguration configuration,
            TokenService tokens,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.RefreshToken)
                || request.RefreshToken.Trim().Length > securityPolicy.RefreshTokens.MaximumTokenLength)
            {
                return Results.Unauthorized();
            }

            var source = AuthRequestSecurity.ResolveIdentitySourceFingerprint(http, configuration);
            var sourceLease = await rateLimiter.AcquireAsync(AuthRateLimitPolicies.RefreshSource, source, ct);
            if (ToRateLimitResult(http, sourceLease) is { } sourceLimit)
            {
                return sourceLimit;
            }
            var tokenLease = await rateLimiter.AcquireAsync(AuthRateLimitPolicies.RefreshToken, request.RefreshToken.Trim(), ct);
            if (ToRateLimitResult(http, tokenLease) is { } tokenLimit)
            {
                return tokenLimit;
            }

            var refreshed = await tokens.RefreshAsync(request.RefreshToken, request.DeviceName, ct);
            if (refreshed.Status is RefreshStatus.Invalid or RefreshStatus.ReplayDetected || refreshed.Response is null)
            {
                return Results.Unauthorized();
            }
            return Results.Ok(refreshed.Response);
        })
        .WithName("RefreshToken")
        .WithOpenParrot(m =>
        {
            m.Summary = "Refresh access token";
            m.Description = "Exchanges a refresh token for a new access/refresh pair. Returns 401 on " +
                            "invalid or replay-detected tokens (replay triggers full session family revocation).";
            m.Tags = new List<string> { "auth" };
            m.Public = true;
        });

        routes.MapPost("/api/identity/auth/logout", async (
            LogoutRequest request,
            TokenService tokens,
            CancellationToken ct) =>
        {
            await tokens.RevokeByRefreshTokenAsync(request.RefreshToken, ct);
            return Results.NoContent();
        })
        .WithName("LogoutByRefreshToken")
        .WithOpenParrot(m =>
        {
            m.Summary = "Revoke the session owning a refresh token";
            m.Description = "Possession-authorized logout. Unknown or already-revoked tokens return the same empty response.";
            m.Tags = new List<string> { "auth", "sessions" };
            m.Public = true;
        });

        routes.MapPost("/api/identity/auth/password-reset", async (
            HttpContext http,
            PasswordResetRedeemRequest request,
            PasswordResetService passwordReset,
            AuthRateLimitService rateLimiter,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Token)
                || request.Token.Trim().Length > IdentityInputPolicy.MaximumTokenLength
                || request.NewPassword?.Length > IdentityInputPolicy.MaximumPasswordLength)
            {
                return Results.BadRequest(new { error = "Reset credentials exceed the allowed length." });
            }

            var source = AuthRequestSecurity.ResolveIdentitySourceFingerprint(http, configuration);
            var sourceLease = await rateLimiter.AcquireAsync(AuthRateLimitPolicies.PasswordResetRedeemSource, source, ct);
            if (ToRateLimitResult(http, sourceLease) is { } sourceLimit)
            {
                return sourceLimit;
            }

            var tokenLease = await rateLimiter.AcquireAsync(AuthRateLimitPolicies.PasswordResetRedeemToken, request.Token.Trim(), ct);
            if (ToRateLimitResult(http, tokenLease) is { } tokenLimit)
            {
                return tokenLimit;
            }

            var result = await passwordReset.RedeemAsync(request, ct);
            return result switch
            {
                PasswordResetRedeemStatus.Success => Results.NoContent(),
                PasswordResetRedeemStatus.WeakPassword => Results.BadRequest(new { error = $"Password must be between {IdentityInputPolicy.MinimumPasswordLength} and {IdentityInputPolicy.MaximumPasswordLength} characters." }),
                _ => Results.Unauthorized()
            };
        })
        .WithName("RedeemPasswordReset")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces(StatusCodes.Status429TooManyRequests)
        .Produces(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "Redeem a password-reset token";
            m.Description = "Consumes a single-use password-reset token (issued by `POST /api/identity/auth/password-reset-requests`) and sets the new password.";
            m.Tags = new List<string> { "auth" };
            m.Public = true;
        });

        routes.MapPost("/api/identity/auth/password-reset-requests", async (
            HttpContext http,
            PasswordResetRequestRequest request,
            PasswordResetService passwordReset,
            AuthRateLimitService rateLimiter,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            if (!IdentityInputPolicy.IsEmailBounded(request.Email))
            {
                return Results.NoContent();
            }

            var source = AuthRequestSecurity.ResolveIdentitySourceFingerprint(http, configuration);
            var sourceLease = await rateLimiter.AcquireAsync(AuthRateLimitPolicies.PasswordResetRequestSource, source, ct);
            if (ToRateLimitResult(http, sourceLease) is { } sourceLimit)
            {
                return sourceLimit;
            }

            var accountLease = await rateLimiter.AcquireAsync(
                AuthRateLimitPolicies.PasswordResetRequestAccount,
                IdentityInputPolicy.NormalizeEmail(request.Email),
                ct);
            if (accountLease.Decision == AuthRateLimitDecision.Unavailable)
            {
                return ToRateLimitResult(http, accountLease)!;
            }
            if (accountLease.Decision == AuthRateLimitDecision.Rejected)
            {
                return Results.NoContent();
            }

            var issued = await passwordReset.IssueForEmailAsync(request, ct);
            return issued is null ? Results.NoContent() : Results.Ok(issued);
        })
        .WithName("RequestPasswordResetByEmail")
        .Produces<PasswordResetIssueResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces(StatusCodes.Status429TooManyRequests)
        .Produces(StatusCodes.Status503ServiceUnavailable)
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithOpenParrot(m =>
        {
            m.Summary = "Issue a password-reset token for an email";
            m.Description = "Admin/operator-only endpoint: triggers the password-reset flow for an arbitrary email and returns the issued token metadata.";
            m.Tags = new List<string> { "auth", "password-reset" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }

    private static IResult? ToRateLimitResult(HttpContext http, AuthRateLimitLease lease)
    {
        if (lease.Decision == AuthRateLimitDecision.Allowed)
        {
            return null;
        }

        if (lease.Decision == AuthRateLimitDecision.Unavailable)
        {
            return Results.Json(
                new { error = "Authentication service is temporarily unavailable." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(lease.RetryAfter.TotalSeconds));
        http.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        http.Response.Headers[AuthRequestSecurity.RateLimitPolicyHeader] = lease.PolicyName;
        return Results.Json(
            new { error = "Too many authentication attempts. Try again later." },
            statusCode: StatusCodes.Status429TooManyRequests);
    }
}
