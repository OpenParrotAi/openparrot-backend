using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

public sealed record AccessTokenLiveStateOptions(int TimeoutSeconds, int RetryCount, int RetryDelayMilliseconds)
{
    public static AccessTokenLiveStateOptions Load(IConfiguration configuration)
    {
        const string prefix = "OpenParrot:Identity:AccessTokenSecurity";
        return new AccessTokenLiveStateOptions(
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:IntrospectionTimeoutSeconds", 1, 30),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:RetryCount", 1, 10),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:RetryDelayMilliseconds", 1, 30_000));
    }
}

public interface IAccessTokenLiveStateClient
{
    Task<AccessTokenIntrospectionResponse?> IntrospectAsync(
        AccessTokenIntrospectionRequest request,
        CancellationToken cancellationToken);
}

public sealed class IdentityAccessTokenLiveStateClient(
    AccessTokenLiveStateOptions options,
    IConfiguration configuration,
    IHttpClientFactory clients,
    ILogger<IdentityAccessTokenLiveStateClient> logger) : IAccessTokenLiveStateClient
{
    public async Task<AccessTokenIntrospectionResponse?> IntrospectAsync(
        AccessTokenIntrospectionRequest request,
        CancellationToken cancellationToken)
    {
        var endpoint = $"{OpenParrotSecurity.ResolveIdentityBaseUrl(configuration)}/api/identity/internal/access-token-introspection";
        for (var attempt = 1; attempt <= options.RetryCount; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
                using var response = await clients.CreateClient(OpenParrotSecurity.InternalClientName)
                    .PostAsJsonAsync(endpoint, request, timeout.Token);
                if (response.IsSuccessStatusCode)
                    return await response.Content.ReadFromJsonAsync<AccessTokenIntrospectionResponse>(cancellationToken: timeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Access-token live-state attempt {Attempt} failed.", attempt);
            }

            if (attempt < options.RetryCount)
                await Task.Delay(options.RetryDelayMilliseconds, cancellationToken);
        }
        return null;
    }
}

public sealed class AccessTokenLiveStateMiddleware(
    RequestDelegate next,
    IAccessTokenLiveStateClient liveState)
{
    public async Task InvokeAsync(HttpContext context, IConfiguration configuration)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var token = header["Bearer ".Length..].Trim();
        ClaimsPrincipal? principal;
        try
        {
            var raw = new JwtSecurityTokenHandler().ReadJwtToken(token);
            if (!string.Equals(raw.Claims.FirstOrDefault(claim => claim.Type == OpenParrotJwt.ClaimTokenUse)?.Value, OpenParrotJwt.UserTokenUse, StringComparison.Ordinal))
            {
                await next(context);
                return;
            }
            if (!OpenParrotJwt.TryValidateUser(token, configuration, out principal) || principal is null)
            {
                await WriteProblemAsync(context, StatusCodes.Status401Unauthorized, "access_token_invalid", "The access token is invalid.");
                return;
            }
        }
        catch
        {
            await WriteProblemAsync(context, StatusCodes.Status401Unauthorized, "access_token_invalid", "The access token is invalid.");
            return;
        }

        var userId = principal.FindFirst(OpenParrotJwt.ClaimUserId)?.Value;
        var version = principal.FindFirst(OpenParrotJwt.ClaimSecurityVersion)?.Value;
        var jti = principal.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;
        if (string.IsNullOrWhiteSpace(userId) || !long.TryParse(version, out var securityVersion) || string.IsNullOrWhiteSpace(jti))
        {
            await WriteProblemAsync(context, StatusCodes.Status401Unauthorized, "access_token_claims_invalid", "The access token is missing required security claims.");
            return;
        }

        var result = await liveState.IntrospectAsync(
            new AccessTokenIntrospectionRequest(userId, securityVersion, jti),
            context.RequestAborted);
        if (result?.Active == true)
        {
            await next(context);
            return;
        }
        if (result is not null)
        {
            await WriteProblemAsync(context, StatusCodes.Status401Unauthorized, "access_token_revoked", "The access token is no longer active.");
            return;
        }
        await WriteProblemAsync(context, StatusCodes.Status503ServiceUnavailable, "access_token_state_unavailable", "Access-token state cannot currently be confirmed.");
    }

    private static Task WriteProblemAsync(HttpContext context, int status, string code, string title)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        return context.Response.WriteAsJsonAsync(new
        {
            type = $"https://openparrot.ai/problems/{code}", title, status, code, traceId = context.TraceIdentifier
        });
    }
}
