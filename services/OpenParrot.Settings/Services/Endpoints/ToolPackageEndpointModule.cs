using OpenParrot.Shared.Endpoints;
using Microsoft.AspNetCore.Mvc;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed record ToolPackageMultipartRequest(IFormFile Package);

internal sealed class ToolPackageEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        if (!NativeExternalTools.IsAvailable) return;

        routes.MapPost("/api/settings/tool-packages/uploads", async (HttpRequest request, ToolPackageManager manager, CancellationToken ct) =>
            await Safe(async () =>
            {
                if (!request.HasFormContentType) return Results.BadRequest(new { error = "A multipart package upload is required." });
                var form = await request.ReadFormAsync(ct);
                var package = form.Files.GetFile("package");
                if (package is null || form.Files.Count != 1 || package.Length is 0 or > 67108864)
                    return Results.BadRequest(new { error = "Choose one ZIP package of at most 64 MiB." });
                await using var buffer = new MemoryStream();
                await package.CopyToAsync(buffer, ct);
                return Results.Ok(await manager.StageBytesAsync(Path.GetFileName(package.FileName), buffer.ToArray(), ct));
            }))
            .Accepts<ToolPackageMultipartRequest>("multipart/form-data")
            .Produces<ToolPackagePreview>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status415UnsupportedMediaType)
            .RequireSettingsCapability(OpenParrotCapabilities.ToolsWrite, adminOnly: true)
            .WithMetadata(new RequestSizeLimitAttribute(68L * 1024 * 1024))
            .WithName("app.StageToolPackage")
            .WithOpenParrot(m => { m.Summary = "Verify a signed tool package"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolsWrite); });

        routes.MapGet("/api/settings/tool-packages/uploads/{uploadId}", async (string uploadId, ToolPackageManager manager, CancellationToken ct) =>
            await Safe(async () => await manager.GetPreviewAsync(uploadId, ct) is { } preview ? Results.Ok(preview) : Results.NotFound()))
            .Produces<ToolPackagePreview>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .RequireSettingsCapability(OpenParrotCapabilities.ToolsRead, adminOnly: true)
            .WithName("app.GetStagedToolPackage")
            .WithOpenParrot(m => { m.Summary = "Get verified package preview"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolsRead); });

        routes.MapPost("/api/settings/tool-packages/installations", async (
            ToolPackageInstall request, ToolPackageManager manager, SettingsStore store, CancellationToken ct) =>
            await Safe(async () =>
            {
                var preview = await manager.GetPreviewAsync(request.UploadId, ct)
                    ?? throw new ArgumentException("Upload not found or expired.");
                var previous = await store.GetToolAsync(preview.Name, ct);
                var installed = await manager.InstallAsync(request, ct);
                var current = await store.GetToolAsync(preview.Name, ct)
                    ?? throw new InvalidOperationException("Installed tool is unavailable.");
                await store.ReconcileExternalToolRuntimeConfigAsync(preview.Name,
                    previous?.Definition, current.Definition, ct);
                return Results.Ok(installed);
            }))
            .Produces<SignedToolBundle.ManagedToolPackage>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict)
            .RequireSettingsCapability(OpenParrotCapabilities.ToolsWrite, adminOnly: true)
            .WithName("app.InstallToolPackage")
            .WithOpenParrot(m => { m.Summary = "Install a verified signed package"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolsWrite); });

        routes.MapGet("/api/settings/tool-signers", async (ToolPackageManager manager, CancellationToken ct) =>
            Results.Ok(await manager.ListSignersAsync(ct)))
            .RequireSettingsCapability(OpenParrotCapabilities.ToolSignersManage, adminOnly: true)
            .WithName("app.ListToolSigners")
            .WithOpenParrot(m => { m.Summary = "List trusted tool signers"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolSignersManage); });

        routes.MapPost("/api/settings/tool-signers", async (ToolSignerCreate request, ToolPackageManager manager, CancellationToken ct) =>
            await Safe(async () => Results.Ok(await manager.AddSignerAsync(request, ct))))
            .Produces<ToolSignerRecord>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict)
            .RequireSettingsCapability(OpenParrotCapabilities.ToolSignersManage, adminOnly: true)
            .WithName("app.AddToolSigner")
            .WithOpenParrot(m => { m.Summary = "Trust a tool signer"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolSignersManage); });

        routes.MapPost("/api/settings/tool-signers/{fingerprint}/revoke", async (string fingerprint, ToolPackageManager manager, CancellationToken ct) =>
            await Safe(async () => Results.Ok(await manager.RevokeSignerAsync(fingerprint, ct))))
            .Produces<ToolSignerRecord>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .RequireSettingsCapability(OpenParrotCapabilities.ToolSignersManage, adminOnly: true)
            .WithName("app.RevokeToolSigner")
            .WithOpenParrot(m => { m.Summary = "Revoke a tool signer"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolSignersManage); });

        routes.MapGet("/api/settings/tools/{name}/configuration", (string name, SignedToolBundle bundle) =>
        {
            var package = bundle.ManagedPackages.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            return package is null ? Results.NotFound() : Results.Ok(package);
        })
            .Produces<SignedToolBundle.ManagedToolPackage>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .RequireSettingsCapability(OpenParrotCapabilities.ToolsConfigure, adminOnly: true)
            .WithName("app.GetManagedToolConfiguration")
            .WithOpenParrot(m => { m.Summary = "Get managed tool configuration"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolsConfigure); });

        routes.MapPut("/api/settings/tools/{name}/configuration", async (
            string name, ToolConfigurationUpdate request, ToolPackageManager manager, SettingsStore store,
            SignedToolBundle bundle, IConfiguration configuration, CancellationToken ct) =>
            await Safe(async () =>
            {
                if (request.Enabled)
                {
                    if (!bool.TryParse(configuration["OpenParrot:Tools:AllowSettingsExternalTools"], out var allowed) || !allowed)
                        return Results.BadRequest(new { error = "External tools are disabled by deployment policy." });
                    var tool = await store.GetToolAsync(name, ct);
                    if (tool?.Definition.RuntimeConfigSchema is { } schema && schema.Count > 0)
                    {
                        var values = await store.GetExternalToolRuntimeConfigAsync(name, ct);
                        if (schema.Any(field => field.Required && string.IsNullOrWhiteSpace(field.DefaultValue)
                            && !(field.Type == OpenParrot.Shared.Llm.ExternalToolRuntimeConfigFieldType.Secret
                                ? values?.SecretKeys.Contains(field.Key) == true
                                : values?.Values.TryGetValue(field.Key, out var value) == true && !string.IsNullOrWhiteSpace(value))))
                            return Results.BadRequest(new { error = "Required runtime settings are missing." });
                    }
                    if (bundle.ManagedPackages.FirstOrDefault(x => x.Name == name)?.SignerRevoked == true)
                        return Results.BadRequest(new { error = "The signer is revoked." });
                }
                return Results.Ok(await manager.SetConfigurationAsync(name, request, ct));
            }))
            .Produces<SignedToolBundle.ManagedToolPackage>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .RequireSettingsCapability(OpenParrotCapabilities.ToolsConfigure, adminOnly: true)
            .WithName("app.PutManagedToolConfiguration")
            .WithOpenParrot(m => { m.Summary = "Configure managed tool activation"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolsConfigure); });

        routes.MapGet("/api/settings/tools/{name}/dependencies", async (string name, SettingsStore store, CancellationToken ct) =>
            Results.Ok(await store.GetToolDependenciesAsync(name, ct)))
            .RequireSettingsCapability(OpenParrotCapabilities.ToolsRead, adminOnly: true)
            .WithName("app.GetToolDependencies")
            .WithOpenParrot(m => { m.Summary = "List tool deletion dependencies"; m.Tags = ["tools"]; m.RequiredScopes.Add(OpenParrotCapabilities.ToolsRead); });
    }

    private static async Task<IResult> Safe(Func<Task<IResult>> operation)
    {
        try { return await operation(); }
        catch (FileNotFoundException) { return Results.NotFound(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (FormatException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }
}
