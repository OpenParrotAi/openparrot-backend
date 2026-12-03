using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the admin-only user CRUD routes:
/// <list type="bullet">
///   <item><c>GET    /api/identity/users</c> — list</item>
///   <item><c>GET    /api/identity/users/{userId}</c> — get</item>
///   <item><c>POST   /api/identity/users</c> — create</item>
///   <item><c>PATCH  /api/identity/users/{userId}</c> — partial update</item>
///   <item><c>DELETE /api/identity/users/{userId}</c> — delete</item>
/// </list>
/// </summary>
internal sealed class UserCrudEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/identity/users", async (
            UserStore users,
            CancellationToken ct) =>
        {
            return Results.Ok(await users.ListAsync(ct));
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityRead)
        .WithName("ListUsers")
        .WithOpenParrot(m =>
        {
            m.Summary = "List all users";
            m.Description = "Admin-only. Returns every user record including disabled and locked accounts.";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapGet("/api/identity/users/{userId}", async (
            string userId,
            UserStore users,
            CancellationToken ct) =>
        {
            var user = await users.FindByIdAsync(userId, ct);
            return user is null ? Results.NotFound() : Results.Ok(user);
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityRead)
        .WithName("GetUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get a user by id";
            m.Description = "Admin-only. Returns 404 if no user with the given id exists.";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapPost("/api/identity/users", async (
            CreateUserRequest request,
            UserStore users,
            CancellationToken ct) =>
        {
            try
            {
                var created = await users.CreateAsync(request, ct);
                return Results.Created($"/api/identity/users/{created.UserId}", created);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("CreateUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create a user";
            m.Description = "Admin-only. Returns 409 on duplicate email, 400 on validation failure.";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapPatch("/api/identity/users/{userId}", async (
            string userId,
            UpdateUserRequest request,
            UserStore users,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await users.UpdateAsync(userId, request, ct);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("UpdateUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "Partially update a user";
            m.Description = "Admin-only PATCH. Returns 404 if not found, 409 on conflict, 400 on validation failure.";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapDelete("/api/identity/users/{userId}", async (
            string userId,
            UserErasureService erasure,
            CancellationToken ct) =>
        {
            try
            {
                var job = await erasure.RequestAsync(userId, ct);
                return job is null
                    ? Results.NotFound()
                    : Results.Accepted($"/api/identity/user-erasure/{job.JobId}", job);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("DeleteUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "Start durable user erasure";
            m.Description = "Disables the account immediately and returns 202 with an idempotent erasure-job status resource.";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapGet("/api/identity/user-erasure/{jobId}", async (
            string jobId,
            UserErasureService erasure,
            CancellationToken ct) =>
        {
            var job = await erasure.GetAsync(jobId, ct);
            return job is null ? Results.NotFound() : Results.Ok(job);
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("GetUserErasureJob")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get user-erasure status";
            m.Description = "Returns the durable state, retry count, deadline, and SLA status for an erasure request.";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }
}
