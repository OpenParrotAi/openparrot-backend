using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Filesystem;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Workspace.Services;
using OpenParrot.Shared.Configuration;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
OpenParrotSecurity.ValidateApiKeyConfiguration(builder.Configuration);
OpenParrotJwt.ValidateVerificationConfiguration(builder.Configuration);
OpenParrotInternalMeshTls.ConfigureServer(builder);
OpenParrotInternalMeshTls.AddInternalHttpClient(builder.Services);
var capacityPolicy = new OpenParrotCapacityPolicyOptions(builder.Configuration);
builder.Services.AddSingleton(capacityPolicy);
builder.Services.AddSingleton<IRootedFileSystem, RootedFileSystem>();
builder.Services.AddSingleton<WorkspaceFileService>();
builder.Services.AddSingleton<WorkspaceMetadataClient>();
builder.Services.AddSingleton<SessionRunAuthorityClient>();
builder.Services.AddSingleton<WorkspaceVaultToolService>();
builder.Services.AddSingleton<ProjectFilesService>();

var openApiEnabled = builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue("OpenParrot:OpenApi:Enabled", false);
if (openApiEnabled)
{
    builder.Services.AddOpenParrotSwagger("OpenParrot.Workspace", "v1",
        "Internal descriptor-relative storage boundary for managed user workspaces.");
}

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotProblemDetails();
app.UseOpenParrotEndpointPolicyEnforcement();
if (openApiEnabled)
{
    app.UseSwagger(c => c.RouteTemplate = "openapi/{documentName}.json");
}
OpenParrotInternalMeshTls.UseClientCertificatePrincipalResolution(app);

app.Use(async (context, next) =>
{
    await next(context);
    var operation = context.Request.RouteValues["operation"]?.ToString();
    var isReadTool = operation is "vault_info" or "vault_search" or "vault_read_note" or "vault_read_file" or "vault_list_folder";
    if (context.Response.StatusCode is >= 200 and < 300 && context.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE"
        && context.Request.Path.StartsWithSegments("/api/workspace/users") && !isReadTool
        && context.Request.RouteValues["userId"] is string userId)
    {
        try
        {
            using var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(OpenParrotSecurity.InternalClientName);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var response = await client.PostAsync((app.Configuration["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094").TrimEnd('/')
                + "/api/settings/users/" + Uri.EscapeDataString(userId) + "/projects/changed", null, timeout.Token);
            if (!response.IsSuccessStatusCode) app.Logger.LogWarning("Project indexing will reconcile a vault mutation on its next scheduled pass.");
        }
        catch (Exception) { app.Logger.LogWarning("Project indexing will reconcile a vault mutation on its next scheduled pass."); }
    }
});

app.MapPost("/api/internal/project-files/{userId}", async (HttpContext context, string userId, ProjectFileRequest request, ProjectFilesService service, CancellationToken ct) =>
{
    var denied = WorkspaceCallerPolicy.AuthorizeProjectFiles(context);
    if (denied is not null) return denied;
    try { return Results.Ok(await service.ExecuteAsync(userId, request, ct)); }
    catch (WorkspaceAccessException ex) { return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message); }
}).RequireGatewayCapability(OpenParrotCapabilities.ProjectIndexFiles, allowedInternalServices: [OpenParrotServicePrincipals.Settings])
    .WithName("ProjectIndexFiles").WithOpenParrot(m => { m.Summary = "Access bounded personal project sources"; m.Internal = true; m.RequiredScopes.Add(OpenParrotCapabilities.ProjectIndexFiles); m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Settings); });

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "workspace" }))
    .WithName("WorkspaceHealth")
    .WithOpenParrot(m => { m.Summary = "Check Workspace service health"; m.Public = true; });

app.MapPost("/api/internal/user-erasure", (
    HttpContext context, UserErasureDispatchRequest request, WorkspaceFileService files) =>
{
    var principal = OpenParrotPrincipal.From(context);
    if (principal?.Kind != OpenParrotPrincipalKind.Internal
        || !string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.Identity, StringComparison.OrdinalIgnoreCase))
        return Results.Forbid();
    files.EraseUserWorkspaces(request.UserId);
    return Results.Ok(new UserErasureDispatchResponse(true));
})
.WithName("EraseWorkspaceUserData")
.WithOpenParrot(m =>
{
    m.Summary = "Erase all managed workspace content for a user";
    m.Tags = new List<string> { "internal-erasure" };
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPut("/api/internal/users/{userId}/workspaces/{workspaceId:guid}", (
    string userId, Guid workspaceId, WorkspaceFileService files) =>
{
    try
    {
        files.ProvisionWorkspace(userId, workspaceId);
        return (IResult)Results.NoContent();
    }
    catch (WorkspaceAccessException ex)
    {
        return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message);
    }
})
.WithName("ProvisionInternalUserWorkspace")
.WithOpenParrot(m =>
{
    m.Summary = "Idempotently provision an exact user workspace root";
    m.Internal = true;
    m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Identity);
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapDelete("/api/internal/users/{userId}/workspaces/{workspaceId:guid}", (
    string userId, Guid workspaceId, WorkspaceFileService files) =>
{
    files.DeleteWorkspace(userId, workspaceId);
    return Results.NoContent();
})
.WithName("DeleteInternalUserWorkspace")
.WithOpenParrot(m =>
{
    m.Summary = "Idempotently delete an exact user workspace root";
    m.Internal = true;
    m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Identity);
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPut("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/staging", (
    HttpContext context, string userId, Guid workspaceId, WorkspaceFileService files) =>
{
    var denied = WorkspaceCallerPolicy.AuthorizeStaging(context, userId, workspaceId);
    if (denied is not null) return denied;
    try
    {
        files.ProvisionWorkspace(userId, workspaceId);
        return (IResult)Results.NoContent();
    }
    catch (WorkspaceAccessException ex)
    {
        return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message);
    }
})
.RequireGatewayCapability(
    OpenParrotCapabilities.WorkspaceStorageWrite,
    adminOnly: false)
.WithName("StageConnectUserWorkspace")
.WithOpenParrot(m =>
{
    m.Summary = "Idempotently stage exact workspace storage before metadata publication";
    m.Description = "Requires a Connect-delegated user token with exact user/workspace resources; the legacy internal key is accepted only for mesh-disabled Development local-source runs.";
    m.Internal = true;
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapDelete("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/staging", (
    HttpContext context, string userId, Guid workspaceId, WorkspaceFileService files) =>
{
    var denied = WorkspaceCallerPolicy.AuthorizeStaging(context, userId, workspaceId);
    if (denied is not null) return denied;
    files.DeleteWorkspace(userId, workspaceId);
    return Results.NoContent();
})
.RequireGatewayCapability(
    OpenParrotCapabilities.WorkspaceStorageWrite,
    adminOnly: false)
.WithName("DeleteStagedConnectUserWorkspace")
.WithOpenParrot(m =>
{
    m.Summary = "Idempotently remove exact workspace storage staged before metadata publication";
    m.Description = "Requires a Connect-delegated user token with exact user/workspace resources; the legacy internal key is accepted only for mesh-disabled Development local-source runs.";
    m.Internal = true;
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPut("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceMetadataClient metadata,
    WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    if (profile is null) return Results.NotFound();
    files.ProvisionWorkspace(ToWorkspaceProfile(profile));
    return Results.NoContent();
}).WithName("ProvisionManagedWorkspace").WithOpenParrot(m =>
{
    m.Summary = "Provision an immutable managed workspace root";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapDelete("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceMetadataClient metadata,
    WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    if (profile is null) return Results.NotFound();
    var quarantinePath = files.QuarantineWorkspace(ToWorkspaceProfile(profile));
    files.DeleteQuarantinedWorkspace(quarantinePath);
    return Results.NoContent();
}).WithName("DeleteManagedWorkspace").WithOpenParrot(m =>
{
    m.Summary = "Delete an immutable managed workspace root";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapGet("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/probe", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceMetadataClient metadata,
    WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.ProbeWorkspace(profile));
}).WithName("ProbeManagedWorkspace").WithOpenParrot(m =>
{
    m.Summary = "Probe an immutable managed workspace root";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageRead);
});

app.MapPost("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/vault-tools/{operation}", async (
    HttpContext context, string userId, Guid workspaceId, string operation, WorkspaceVaultToolRequest request,
    WorkspaceMetadataClient metadata, WorkspaceVaultToolService tools, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(
        context,
        userId,
        workspaceId,
        cancellationToken,
        requireRunAuthority: true);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    if (profile is null) return Results.NotFound();
    if (request.ProjectFolderPath is not null)
    {
        var principal = OpenParrotPrincipal.From(context);
        var legacyDevelopmentCaller = principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.LegacyInternal, StringComparison.OrdinalIgnoreCase)
            && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                context.RequestServices.GetRequiredService<IConfiguration>(), context.RequestServices.GetService<IHostEnvironment>());
        if (principal?.Kind != OpenParrotPrincipalKind.Internal
            || (!string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.Route, StringComparison.OrdinalIgnoreCase) && !legacyDevelopmentCaller)
            || !ProjectFolders.IsValid(request.ProjectFolderPath)) return Results.StatusCode(403);
    }
    try
    {
        return Results.Ok(new WorkspaceVaultToolResponse(await tools.ExecuteAsync(operation, profile, request.ArgumentsJson, cancellationToken, request.ProjectFolderPath)));
    }
    catch (WorkspaceAccessException ex)
    {
        return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "Vault tool arguments must be valid JSON." });
    }
}).WithName("ExecuteManagedWorkspaceVaultTool").WithOpenParrot(m =>
{
    m.Summary = "Execute a run-authorized vault operation inside Workspace";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapGet("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/entries", async (
    HttpContext context, string userId, Guid workspaceId, string? path,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.ListDirectory(profile, workspaceId.ToString("D"), path));
}).WithName("ListManagedWorkspaceEntries").WithOpenParrot(m =>
{
    m.Summary = "List entries in a managed workspace";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageRead);
});

app.MapGet("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/download", async (
    HttpContext context, string userId, Guid workspaceId, string path,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken ct) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, ct);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, ct);
    if (profile is null) return Results.NotFound();
    try
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var file = await files.DownloadFileAsync(profile, workspaceId.ToString("D"), path, ct);
        return Results.File(file.Bytes, "application/octet-stream", file.Name);
    }
    catch (WorkspaceAccessException ex) { return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message); }
}).Produces<Stream>(200, "application/octet-stream").ProducesProblem(413).WithName("DownloadManagedWorkspaceFile").WithOpenParrot(m =>
{
    m.Summary = "Download an original workspace file (up to 10 MiB)";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageRead);
});

app.MapGet("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/preview", async (
    HttpContext context, string userId, Guid workspaceId, string path,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.PreviewFile(profile, workspaceId.ToString("D"), path));
}).WithName("PreviewManagedWorkspaceFile").WithOpenParrot(m =>
{
    m.Summary = "Preview a file in a managed workspace";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageRead);
});

app.MapGet("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/search", async (
    HttpContext context, string userId, Guid workspaceId, string query, string? path, int? maxResults,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(await files.SearchAsync(profile, workspaceId.ToString("D"), query, maxResults, path, cancellationToken));
}).WithName("SearchManagedWorkspace").WithOpenParrot(m =>
{
    m.Summary = "Search a managed workspace";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageRead);
});

app.MapGet("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/folders", async (
    HttpContext context, string userId, Guid workspaceId, string? path, string? query, int? maxResults,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.ListFolders(profile, workspaceId.ToString("D"), query, maxResults, cancellationToken));
}).WithName("ListManagedWorkspaceFolders").WithOpenParrot(m =>
{
    m.Summary = "List folders in a managed workspace";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageRead);
});

app.MapPut("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/files", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceFileSaveRequest request,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.SaveFile(profile, workspaceId.ToString("D"), request));
}).WithName("SaveManagedWorkspaceFile").WithOpenParrot(m =>
{
    m.Summary = "Save a managed workspace file";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPost("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/files", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceFileCreateRequest request,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.CreateMarkdownFile(profile, workspaceId.ToString("D"), request));
}).WithName("CreateManagedWorkspaceFile").WithOpenParrot(m =>
{
    m.Summary = "Create a managed workspace file";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPost("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/folders", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceFolderCreateRequest request,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.CreateFolder(profile, workspaceId.ToString("D"), request));
}).WithName("CreateManagedWorkspaceFolder").WithOpenParrot(m =>
{
    m.Summary = "Create a managed workspace folder";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPost("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/entries/rename", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceEntryRenameRequest request,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.RenameEntry(profile, workspaceId.ToString("D"), request));
}).WithName("RenameManagedWorkspaceEntry").WithOpenParrot(m =>
{
    m.Summary = "Rename a managed workspace entry";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPost("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/entries/move", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceEntryMoveRequest request,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.MoveEntry(profile, workspaceId.ToString("D"), request));
}).WithName("MoveManagedWorkspaceEntry").WithOpenParrot(m =>
{
    m.Summary = "Move an entry in a managed workspace";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapDelete("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/entries", async (
    HttpContext context, string userId, Guid workspaceId, [FromBody] WorkspaceEntryDeleteRequest request,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    if (profile is null) return Results.NotFound();
    files.DeleteEntry(profile, workspaceId.ToString("D"), request);
    return Results.NoContent();
}).WithName("DeleteManagedWorkspaceEntry").WithOpenParrot(m =>
{
    m.Summary = "Delete a managed workspace entry";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPost("/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/imports/markdown", async (
    HttpContext context, string userId, Guid workspaceId, WorkspaceMarkdownImportRequest request,
    WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken cancellationToken) =>
{
    var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, cancellationToken);
    if (denied is not null) return denied;
    var profile = await metadata.GetAsync(userId, workspaceId, cancellationToken);
    return profile is null ? Results.NotFound() : Results.Ok(files.ImportMarkdownFile(profile, workspaceId.ToString("D"), request));
}).WithName("ImportManagedWorkspaceMarkdown").WithOpenParrot(m =>
{
    m.Summary = "Import Markdown into a managed workspace";
    m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceStorageWrite);
});

app.MapPictures();
app.ValidateOpenParrotEndpointPolicies();
app.Run();

static UserWorkspaceProfile ToWorkspaceProfile(UserVaultProfile profile) => new(
    profile.UserId,
    profile.WorkspaceId ?? throw new InvalidOperationException("workspaceId is required"),
    profile.DisplayName ?? "Workspace",
    profile.IsRuntimePersonalVault,
    profile.Enabled,
    profile.AccessMode,
    profile.InstructionsMarkdown,
    profile.DefaultInboxFolder,
    profile.TemplatesFolder,
    profile.AllowedWriteFolders,
    profile.DeniedFolders,
    profile.LinkStyle,
    profile.ConflictPolicy,
    profile.UpdatedAt,
    profile.AgentAccessMode);

public partial class Program;
