namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Helpers used by the identity-proxy endpoints (login, logout, password
/// reset, web auth). Kept as pure static helpers in Phase A; they wrap the
/// underlying <c>OpenParrotSecurity</c> primitives in Connect-specific
/// response shapes.
/// </summary>
internal static class IdentityProxyHelpers
{
    public static async Task<IResult> ForwardIdentityErrorAsync(HttpResponseMessage response, CancellationToken ct) =>
        Results.Text(
            await response.Content.ReadAsStringAsync(ct),
            response.Content.Headers.ContentType?.ToString() ?? "application/json",
            statusCode: (int)response.StatusCode);

    public static IResult IdentityServiceUnreachable(HttpRequestException ex) =>
        Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "Identity service unreachable");
}
