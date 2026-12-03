using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed record ToolPackageMultipartRequest(IFormFile Package);

internal sealed class ToolPackageAdminEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        if (!NativeExternalTools.IsAvailable) return;

        var admin = routes.MapGroup("/api/admin/settings");
        admin.MapPost("/tool-packages/uploads", async (HttpContext ctx, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AdminAuthorizationHelpers.Authorize(ctx, config, OpenParrotCapabilities.ToolsWrite);
            if (denied is not null) return denied;
            if (!ctx.Request.HasFormContentType) return Results.BadRequest(new { error = "A multipart package upload is required." });
            var form = await ctx.Request.ReadFormAsync(ct);
            var package = form.Files.GetFile("package");
            if (package is null || form.Files.Count != 1 || package.Length is 0 or > 67108864)
                return Results.BadRequest(new { error = "Choose one ZIP package of at most 64 MiB." });
            await using var buffer = new MemoryStream();
            await package.CopyToAsync(buffer, ct);
            var (status, body) = await gateway.ForwardToolPackageUploadAsync(
                Path.GetFileName(package.FileName), buffer.ToArray(), ct);
            return Results.Content(body, "application/json", statusCode: status);
        })
            .WithMetadata(new RequestSizeLimitAttribute(68L * 1024 * 1024))
            .Accepts<ToolPackageMultipartRequest>("multipart/form-data")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status415UnsupportedMediaType)
            .WithName("AdminStageToolPackage").WithOpenParrot(Describe("Verify a signed tool package", OpenParrotCapabilities.ToolsWrite));
        admin.MapGet("/tool-packages/uploads/{uploadId}", (HttpContext ctx, string uploadId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolsRead, HttpMethod.Get,
                "/api/settings/tool-packages/uploads/" + Uri.EscapeDataString(uploadId), null, ct))
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .WithName("AdminGetStagedToolPackage").WithOpenParrot(Describe("Get signed package preview", OpenParrotCapabilities.ToolsRead));
        admin.MapPost("/tool-packages/installations", (HttpContext ctx, JsonElement body, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolsWrite, HttpMethod.Post,
                "/api/settings/tool-packages/installations", body, ct))
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict)
            .WithName("AdminInstallToolPackage").WithOpenParrot(Describe("Install signed tool package", OpenParrotCapabilities.ToolsWrite));
        admin.MapGet("/tool-signers", (HttpContext ctx, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolSignersManage, HttpMethod.Get,
                "/api/settings/tool-signers", null, ct))
            .WithName("AdminListToolSigners").WithOpenParrot(Describe("List tool signers", OpenParrotCapabilities.ToolSignersManage));
        admin.MapPost("/tool-signers", (HttpContext ctx, JsonElement body, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolSignersManage, HttpMethod.Post,
                "/api/settings/tool-signers", body, ct))
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict)
            .WithName("AdminAddToolSigner").WithOpenParrot(Describe("Trust tool signer", OpenParrotCapabilities.ToolSignersManage));
        admin.MapPost("/tool-signers/{fingerprint}/revoke", (HttpContext ctx, string fingerprint, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolSignersManage, HttpMethod.Post,
                "/api/settings/tool-signers/" + Uri.EscapeDataString(fingerprint) + "/revoke", null, ct))
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .WithName("AdminRevokeToolSigner").WithOpenParrot(Describe("Revoke tool signer", OpenParrotCapabilities.ToolSignersManage));
        admin.MapGet("/tools/{name}/configuration", (HttpContext ctx, string name, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolsConfigure, HttpMethod.Get,
                "/api/settings/tools/" + Uri.EscapeDataString(name) + "/configuration", null, ct))
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .WithName("AdminGetToolConfiguration").WithOpenParrot(Describe("Get tool configuration", OpenParrotCapabilities.ToolsConfigure));
        admin.MapPut("/tools/{name}/configuration", (HttpContext ctx, string name, JsonElement body, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolsConfigure, HttpMethod.Put,
                "/api/settings/tools/" + Uri.EscapeDataString(name) + "/configuration", body, ct))
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .WithName("AdminPutToolConfiguration").WithOpenParrot(Describe("Update tool configuration", OpenParrotCapabilities.ToolsConfigure));
        admin.MapGet("/tools/{name}/dependencies", (HttpContext ctx, string name, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            Forward(ctx, gateway, config, OpenParrotCapabilities.ToolsRead, HttpMethod.Get,
                "/api/settings/tools/" + Uri.EscapeDataString(name) + "/dependencies", null, ct))
            .WithName("AdminGetToolDependencies").WithOpenParrot(Describe("Get tool dependencies", OpenParrotCapabilities.ToolsRead));
    }

    private static async Task<IResult> Forward(HttpContext context, AgentSettingsGateway gateway,
        IConfiguration configuration, string capability, HttpMethod method, string path,
        JsonElement? body, CancellationToken ct)
    {
        var denied = AdminAuthorizationHelpers.Authorize(context, configuration, capability);
        if (denied is not null) return denied;
        var (status, content) = await gateway.ForwardToolManagementAsync(method, path, body, ct);
        return Results.Content(content, "application/json", statusCode: status);
    }

    private static Action<OpenParrotOperationMetadata> Describe(string summary, string capability) => m =>
    {
        m.Summary = summary;
        m.Tags = ["tools"];
        m.RequiredScopes.Add(capability);
    };
}
