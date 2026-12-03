using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Delegation;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Owns the delegation-plan-template routes:
/// <list type="bullet">
///   <item><c>GET    /api/route/plan-templates</c></item>
///   <item><c>GET    /api/route/plan-templates/{templateId}</c></item>
///   <item><c>PUT    /api/route/plan-templates/{templateId}</c></item>
///   <item><c>DELETE /api/route/plan-templates/{templateId}</c></item>
///   <item><c>GET    /api/route/plan-templates/{templateId}/runs</c></item>
///   <item><c>POST   /api/route/plan-templates/{templateId}/run</c></item>
/// </list>
/// </summary>
internal sealed class PlanTemplateEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        MapList(routes);
        MapGet(routes);
        MapUpsert(routes);
        MapDelete(routes);
        MapListRuns(routes);
        MapMaterialise(routes);
    }

    private static void MapList(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/plan-templates", async (
            HttpContext httpContext,
            string ownerUserId,
            bool visible,
            IServiceScopeFactory scopeFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.WorkflowsRead);
            if (authResult is not null) return authResult;
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                ownerUserId = principal.UserId ?? string.Empty;
                visible = true;
            }
            if (string.IsNullOrWhiteSpace(ownerUserId)) return Results.BadRequest("ownerUserId is required.");

            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var entities = visible
                ? await store.ListVisibleAsync(ownerUserId, cancellationToken)
                : await store.ListAsync(ownerUserId, cancellationToken);
            var documents = new List<DelegationPlanTemplateDocument>(entities.Count);
            foreach (var entity in entities)
            {
                documents.Add(MapTemplate(entity, await store.IsSharedWithUserAsync(entity.TemplateId, ownerUserId, cancellationToken)));
            }
            return Results.Ok(documents);
        })
        .WithName("ListRouteDelegationPlanTemplates")
        .WithOpenParrot(m =>
        {
            m.Summary = "List delegation-plan templates owned by a user";
            m.Description = "`?ownerUserId=` is required.";
            m.Tags = new List<string> { "route", "delegations", "plan-templates" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRead);
        });
    }

    private static void MapGet(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/plan-templates/{templateId}", async (
            HttpContext httpContext,
            string templateId,
            string? viewerUserId,
            IServiceScopeFactory scopeFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.WorkflowsRead);
            if (authResult is not null) return authResult;

            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var entity = await store.GetAsync(templateId, cancellationToken);
            if (entity is null) return Results.NotFound();
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                viewerUserId = principal.UserId;
                var visible = principal.IsAdmin
                    || string.Equals(entity.OwnerUserId, principal.UserId, StringComparison.Ordinal)
                    || string.Equals(entity.Availability, WorkflowAvailability.Global.ToString(), StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(principal.UserId)
                        && await store.IsSharedWithUserAsync(templateId, principal.UserId, cancellationToken));
                if (!visible) return Results.NotFound();
            }
            var shared = !string.IsNullOrWhiteSpace(viewerUserId) && await store.IsSharedWithUserAsync(templateId, viewerUserId, cancellationToken);
            return Results.Ok(MapTemplate(entity, shared));
        })
        .WithName("GetRouteDelegationPlanTemplate")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get a delegation-plan template by id";
            m.Tags = new List<string> { "route", "delegations", "plan-templates" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRead);
        });
    }

    private static void MapUpsert(IEndpointRouteBuilder routes)
    {
        routes.MapPut("/api/route/plan-templates/{templateId}", async (
            HttpContext httpContext,
            string templateId,
            DelegationPlanTemplateUpsertRequest request,
            IServiceScopeFactory scopeFactory,
            AgentRuntimeConfigResolver agentConfigResolver,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.WorkflowsWrite);
            if (authResult is not null) return authResult;
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                request = request with { OwnerUserId = principal.UserId! };
            }
            if (string.IsNullOrWhiteSpace(request.OwnerUserId) || string.IsNullOrWhiteSpace(request.OwnerAgentId) || string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.BadRequest("ownerUserId, ownerAgentId and name are required.");
            }

            var nodeNameValidationError = WorkflowNodeNameValidator.GetNamesValidationError(request.Nodes);
            if (nodeNameValidationError is not null)
            {
                return Results.BadRequest(nodeNameValidationError);
            }

            var outputResolution = DelegationPlanTemplateValidator.ResolveOutputNodes(
                request.FinalNodeId,
                request.OutputNodeIds,
                request.Nodes);
            if (!outputResolution.IsValid)
            {
                return Results.BadRequest(outputResolution.Error);
            }

            var ownerRuntimeConfig = agentConfigResolver.Resolve(request.OwnerAgentId);
            var planValidationError = DelegationPlanValidator.Validate(
                new DelegationPlanSubmission(request.Nodes ?? [], request.FinalNodeId, request.OutputNodeIds),
                request.OwnerAgentId,
                ownerRuntimeConfig.DelegationAllowlist);
            if (planValidationError is not null)
            {
                return Results.BadRequest(planValidationError);
            }

            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var existing = await store.GetAsync(templateId, cancellationToken);
            if (existing is not null && principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var ownsTemplate = string.Equals(existing.OwnerUserId, principal.UserId, StringComparison.Ordinal);
                var globallyEditable = string.Equals(existing.Availability, WorkflowAvailability.Global.ToString(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Editability, WorkflowEditability.Global.ToString(), StringComparison.OrdinalIgnoreCase);
                if (!ownsTemplate && !globallyEditable)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                if (!ownsTemplate)
                {
                    request = request with
                    {
                        OwnerUserId = existing.OwnerUserId,
                        OwnerAgentId = existing.OwnerAgentId,
                        ShortName = existing.ShortName,
                        Availability = Enum.Parse<WorkflowAvailability>(existing.Availability),
                        Editability = Enum.Parse<WorkflowEditability>(existing.Editability)
                    };
                }
            }
            var shortName = NormalizeShortName(request.ShortName ?? existing?.ShortName ?? request.Name);
            var conflicting = await store.GetByShortNameAsync(shortName, cancellationToken);
            if (conflicting is not null && !string.Equals(conflicting.TemplateId, templateId, StringComparison.Ordinal))
            {
                return Results.Conflict($"Workflow command name '{shortName}' is already in use.");
            }
            var now = DateTimeOffset.UtcNow;
            var entity = new DelegationPlanTemplateEntity
            {
                TemplateId = templateId,
                OwnerUserId = existing?.OwnerUserId ?? request.OwnerUserId,
                OwnerAgentId = request.OwnerAgentId,
                Name = request.Name,
                ShortName = shortName,
                Availability = request.Availability.ToString(),
                Editability = request.Editability.ToString(),
                Description = request.Description ?? string.Empty,
                FinalNodeId = outputResolution.OutputNodeIds.Count == 1 ? outputResolution.OutputNodeIds[0] : null,
                OutputNodeIdsJson = DelegationPlanStore.SerializeOutputNodeIds(outputResolution.OutputNodeIds),
                NodesJson = DelegationPlanTemplateStore.SerializeNodes(request.Nodes ?? []),
                LayoutJson = DelegationPlanTemplateStore.SerializeLayout(request.Layout ?? []),
                CreatedAt = existing?.CreatedAt ?? now,
                UpdatedAt = now
            };
            await store.UpsertAsync(entity, cancellationToken);
            return Results.Ok(MapTemplate(entity));
        })
        .WithName("UpsertRouteDelegationPlanTemplate")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create or update a delegation-plan template";
            m.Description = "Upserts the template identified by `templateId`. Every nodeId must be a unique 1-64 character lowercase slug and is used verbatim as its result-folder name. outputNodeIds may select one or more workflow outputs; when omitted, finalNodeId is used for compatibility or all DAG sinks are inferred.";
            m.Tags = new List<string> { "route", "delegations", "plan-templates" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsWrite);
        });
    }

    private static void MapDelete(IEndpointRouteBuilder routes)
    {
        routes.MapDelete("/api/route/plan-templates/{templateId}", async (
            HttpContext httpContext,
            string templateId,
            string ownerUserId,
            IServiceScopeFactory scopeFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.WorkflowsWrite);
            if (authResult is not null) return authResult;

            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var existing = await store.GetAsync(templateId, cancellationToken);
            if (existing is null) return Results.NotFound();
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                if (!principal.IsAdmin && !string.Equals(existing.OwnerUserId, principal.UserId, StringComparison.Ordinal))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                ownerUserId = existing.OwnerUserId;
            }
            if (string.IsNullOrWhiteSpace(ownerUserId)) return Results.BadRequest("ownerUserId is required.");
            var ok = await store.DeleteAsync(templateId, ownerUserId, cancellationToken);
            return ok ? Results.NoContent() : Results.NotFound();
        })
        .WithName("DeleteRouteDelegationPlanTemplate")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete a delegation-plan template";
            m.Description = "`?ownerUserId=` is required for ownership confirmation.";
            m.Tags = new List<string> { "route", "delegations", "plan-templates" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsWrite);
        });
    }

    private static void MapListRuns(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/plan-templates/{templateId}/runs", async (
            HttpContext httpContext,
            string templateId,
            string? ownerUserId,
            IServiceScopeFactory scopeFactory,
            IDelegationPlanDocumentBuilder planBuilder,
            IConfiguration config,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.WorkflowsRead);
            if (authResult is not null) return authResult;

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                ownerUserId = principal.UserId;
            }
            if (string.IsNullOrWhiteSpace(ownerUserId)) return Results.BadRequest("ownerUserId is required.");
            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                var template = await store.GetAsync(templateId, cancellationToken);
                if (template is null) return Results.NotFound();
                if (!principal.IsAdmin)
                {
                    var visible = string.Equals(template.OwnerUserId, principal.UserId, StringComparison.Ordinal)
                        || string.Equals(template.Availability, WorkflowAvailability.Global.ToString(), StringComparison.OrdinalIgnoreCase)
                        || await store.IsSharedWithUserAsync(templateId, principal.UserId!, cancellationToken);
                    if (!visible) return Results.NotFound();
                }
            }
            var runs = await store.ListRunsAsync(templateId, ownerUserId, Math.Clamp(limit ?? 3, 1, 25), cancellationToken);
            var docs = new List<DelegationPlanDocument>(runs.Count);
            foreach (var run in runs)
            {
                var doc = await planBuilder.BuildAsync(run.PlanId, cancellationToken);
                if (doc is not null) docs.Add(doc);
            }
            return Results.Ok(docs);
        })
        .WithName("ListRouteDelegationPlanTemplateRuns")
        .WithOpenParrot(m =>
        {
            m.Summary = "List recent runs that originated from this template";
            m.Description = "Requires `?ownerUserId=` and returns up to `?limit` (default 3, max 25) most recent plan documents for that user.";
            m.Tags = new List<string> { "route", "delegations", "plan-templates" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRead);
        });
    }

    private static void MapMaterialise(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/route/plan-templates/{templateId}/run", async (
            HttpContext httpContext,
            string templateId,
            DelegationPlanTemplateRunRequest request,
            IServiceScopeFactory scopeFactory,
            WorkflowTemplateRunner templateRunner,
            RouteUsageLimitGuard usageLimitGuard,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.WorkflowsRun);
            if (authResult is not null) return authResult;
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                request = request with { UserId = principal.UserId ?? string.Empty };
            }
            if (string.IsNullOrWhiteSpace(request.UserId)) return Results.BadRequest("userId is required.");
            try
            {
                await usageLimitGuard.EnsureNotExceededAsync(new AgentRequest(
                    AgentId: "template",
                    UserId: request.UserId,
                    Message: "workflow template run",
                    Channel: request.Channel,
                    RequestedAt: DateTimeOffset.UtcNow), cancellationToken);
            }
            catch (UsageLimitExceededException ex)
            {
                return UsageLimitExceededException.ToProblemResult(ex.Status);
            }

            using var scope = scopeFactory.CreateScope();
            var templateStore = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var template = await templateStore.GetAsync(templateId, cancellationToken);
            if (template is null) return Results.NotFound();
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var visible = string.Equals(template.OwnerUserId, principal.UserId, StringComparison.Ordinal)
                    || string.Equals(template.Availability, WorkflowAvailability.Global.ToString(), StringComparison.OrdinalIgnoreCase)
                    || await templateStore.IsSharedWithUserAsync(templateId, principal.UserId!, cancellationToken);
                if (!visible) return Results.NotFound();
            }

            try
            {
                var document = await templateRunner.RunAsync(
                    template,
                    request.UserId,
                    request.ExecutionAgentId ?? template.OwnerAgentId,
                    request.Channel,
                    request.Input,
                    request.CorrelationId,
                    request.JobId,
                    request.WorkflowResultPlanId,
                    cancellationToken);
                return Results.Ok(document);
            }
            catch (WorkflowResultAccessException ex)
            {
                return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message, extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("RunRouteDelegationPlanTemplate")
        .WithOpenParrot(m =>
        {
            m.Summary = "Materialise a plan template into a running delegation plan";
            m.Description = "Creates a fresh plan, schedules it, and returns the initial plan document. The plan " +
                            "is owned by the requesting user and the template's owning agent.";
            m.Tags = new List<string> { "route", "delegations", "plan-templates" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRun);
        });
    }

    private static DelegationPlanTemplateDocument MapTemplate(DelegationPlanTemplateEntity entity, bool isSharedWithCurrentUser = false)
    {
        var nodes = DelegationPlanTemplateStore.DeserializeNodes(entity.NodesJson);
        var outputNodeIds = DelegationPlanStore.ResolveOutputNodeIds(entity.OutputNodeIdsJson, entity.FinalNodeId, nodes);
        return new(
            TemplateId: entity.TemplateId,
            OwnerUserId: entity.OwnerUserId,
            OwnerAgentId: entity.OwnerAgentId,
            Name: entity.Name,
            Description: entity.Description,
            FinalNodeId: outputNodeIds.Count == 1 ? outputNodeIds[0] : null,
            Nodes: nodes,
            Layout: DelegationPlanTemplateStore.DeserializeLayout(entity.LayoutJson),
            CreatedAt: entity.CreatedAt,
            UpdatedAt: entity.UpdatedAt,
            ShortName: entity.ShortName,
            Availability: Enum.TryParse<WorkflowAvailability>(entity.Availability, true, out var availability) ? availability : WorkflowAvailability.User,
            Editability: Enum.TryParse<WorkflowEditability>(entity.Editability, true, out var editability) ? editability : WorkflowEditability.User,
            IsSharedWithCurrentUser: isSharedWithCurrentUser,
            OutputNodeIds: outputNodeIds);
    }

    private static string NormalizeShortName(string? value)
    {
        var raw = string.IsNullOrWhiteSpace(value) ? "workflow" : value.Trim();
        var slug = string.Concat(raw.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-'));
        slug = string.Join('-', slug.Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(slug)) throw new InvalidOperationException("Workflow shortName must include letters or digits.");
        return slug.Length <= 128 ? slug : slug[..128].TrimEnd('-');
    }
}
