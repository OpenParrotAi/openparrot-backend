using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the admin password-management routes:
/// <list type="bullet">
///   <item><c>POST /api/identity/users/{userId}/password</c> — admin password change</item>
///   <item><c>POST /api/identity/users/{userId}/password-resets</c> — admin issue reset token</item>
/// </list>
/// </summary>
internal sealed class UserPasswordEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/identity/users/{userId}/password", async (
            string userId,
            ChangePasswordRequest request,
            UserStore users,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await users.ChangePasswordAsync(userId, request.NewPassword, ct);
                return updated ? Results.NoContent() : Results.NotFound();
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("ChangeUserPassword")
        .WithOpenParrot(m =>
        {
            m.Summary = "Admin-set a user's password";
            m.Description = "Admin-only. Bypasses the old-password check and revokes the user's refresh sessions.";
            m.Tags = new List<string> { "users", "password" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapPost("/api/identity/users/{userId}/password-resets", async (
            string userId,
            PasswordResetIssueRequest? body,
            PasswordResetService passwordReset,
            CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await passwordReset.IssueAsync(userId, body ?? new PasswordResetIssueRequest(), ct));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("IssueUserPasswordReset")
        .WithOpenParrot(m =>
        {
            m.Summary = "Issue a password-reset token for a specific user";
            m.Description = "Admin-only. The token is returned in the response (and may be dispatched via " +
                            "the Connect service's outbound email queue when email is configured).";
            m.Tags = new List<string> { "users", "password-reset" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }
}
