using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the delegation plan template routes
/// (<c>/api/workflows</c>). Connect is a proxy: it
/// resolves the effective owner / user id, performs the agent-access
/// check, and forwards the request to the Route service.
/// </summary>
internal sealed class DelegationPlanTemplateEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/workflows", async (
            HttpContext httpContext,
            string? ownerUserId,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.WorkflowsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                if (string.IsNullOrWhiteSpace(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                ownerUserId = principal.UserId;
            }

            if (string.IsNullOrWhiteSpace(ownerUserId))
            {
                return Results.BadRequest("ownerUserId is required.");
            }

            var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            var response = await client.GetAsync(
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates?ownerUserId={Uri.EscapeDataString(ownerUserId)}&visible=true",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return await ForwardingHelpers.ToForwardedResponseAsync(response, cancellationToken);
            }

            var templates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DelegationPlanTemplateDocument>>(ForwardingHelpers.CreateSessionJsonOptions(), cancellationToken)
                ?? Array.Empty<DelegationPlanTemplateDocument>();

            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                templates = templates
                    .Where(template => AgentAccessHelpers.WorkflowVisibleToUser(template, principal.UserId!))
                    .ToArray();
            }

            return Results.Ok(templates);
        })
        .WithName("ListDelegationPlanTemplatesViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "List plan-templates";
            m.Tags = new List<string>
            {
                "delegations",
                "plan-templates",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRead);
        });

        routes.MapGet("/api/workflows/{templateId}", async (
            HttpContext httpContext,
            string templateId,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.WorkflowsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var viewer = OpenParrotPrincipal.From(httpContext)?.UserId;
            var template = await ForwardingHelpers.GetRouteDelegationPlanTemplateAsync(httpClientFactory, config, templateId, viewer, cancellationToken);
            if (template is null)
            {
                return Results.NotFound();
            }

            var accessResult = await AgentAccessHelpers.EnsureDelegationTemplateAccessAsync(httpContext, gateway, template, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            return Results.Ok(template);
        })
        .WithName("GetDelegationPlanTemplateViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get plan-templates templateId";
            m.Tags = new List<string>
            {
                "delegations",
                "plan-templates",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRead);
        });

        routes.MapPut("/api/workflows/{templateId}", async (
            HttpContext httpContext,
            string templateId,
            DelegationPlanTemplateUpsertRequest request,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.WorkflowsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            var existing = await ForwardingHelpers.GetRouteDelegationPlanTemplateAsync(httpClientFactory, config, templateId, cancellationToken);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                if (string.IsNullOrWhiteSpace(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (existing is not null && !AgentAccessHelpers.WorkflowEditableByUser(existing, principal.UserId))
                {
                    return Results.NotFound();
                }
                request = request with { OwnerUserId = existing?.OwnerUserId ?? principal.UserId };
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

            var draftAccessResult = await AgentAccessHelpers.EnsureDelegationTemplateDraftAccessAsync(httpContext, gateway, request, cancellationToken);
            if (draftAccessResult is not null)
            {
                return draftAccessResult;
            }

            var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            using var message = new HttpRequestMessage(HttpMethod.Put, $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}")
            {
                Content = JsonContent.Create(request)
            };
            var response = await client.SendAsync(message, cancellationToken);
            return await ForwardingHelpers.ToForwardedResultAsync<DelegationPlanTemplateDocument>(response, cancellationToken);
        })
        .WithName("UpsertDelegationPlanTemplateViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create or update a delegation-plan template";
            m.Description = "Every nodeId must be a unique 1-64 character lowercase slug and is used verbatim as its result-folder name. outputNodeIds may select one or more workflow outputs; when omitted, finalNodeId is used for compatibility or all DAG sinks are inferred.";
            m.Tags = new List<string>
            {
                "delegations",
                "plan-templates",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsWrite);
        });

        routes.MapGet("/api/workflows/{templateId}/deletion-impact", async (
            HttpContext httpContext,
            string templateId,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.DeletionImpactRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var template = await ForwardingHelpers.GetRouteDelegationPlanTemplateAsync(httpClientFactory, config, templateId, cancellationToken);
            if (template is null)
            {
                return Results.NotFound();
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!principal.IsAdmin && !AgentAccessHelpers.WorkflowEditableByUser(template, principal.UserId))
            {
                return Results.NotFound();
            }

            var accessResult = await AgentAccessHelpers.EnsureDelegationTemplateAccessAsync(httpContext, gateway, template, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var impact = await gateway.GetWorkflowDeletionImpactAsync(principal.UserId, principal.IsAdmin, templateId, cancellationToken);
            if (impact is null)
            {
                return Results.NotFound();
            }

            var routeClient = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            using var sharesResponse = await routeClient.GetAsync(
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}/shares?ownerUserId={Uri.EscapeDataString(template.OwnerUserId)}",
                cancellationToken);
            if (!sharesResponse.IsSuccessStatusCode)
            {
                return Results.StatusCode((int)sharesResponse.StatusCode);
            }

            var shares = await sharesResponse.Content.ReadFromJsonAsync<IReadOnlyList<WorkflowShareGrant>>(cancellationToken: cancellationToken) ?? [];
            var canViewShares = principal.IsAdmin || string.Equals(principal.UserId, template.OwnerUserId, StringComparison.Ordinal);
            var references = impact.References.ToList();
            if (canViewShares)
            {
                references.AddRange(shares.Select(share => new DeletionReference(
                    DeletionReferenceKinds.WorkflowShare,
                    share.GranteeUserId,
                    $"Shared user {share.GranteeUserId}",
                    Detail: "Workflow share")));
            }

            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Ok(impact with
            {
                References = references,
                HiddenReferenceCount = impact.HiddenReferenceCount + (canViewShares ? 0 : shares.Count)
            });
        })
        .WithName("GetDelegationPlanTemplateDeletionImpact")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get live references to a workflow before deletion";
            m.Tags = new List<string> { "delegations", "plan-templates", "deletion-impact" };
            m.RequiredScopes.Add(OpenParrotCapabilities.DeletionImpactRead);
        });

        routes.MapDelete("/api/workflows/{templateId}", async (
            HttpContext httpContext,
            string templateId,
            string? ownerUserId,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.WorkflowsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var template = await ForwardingHelpers.GetRouteDelegationPlanTemplateAsync(httpClientFactory, config, templateId, cancellationToken);
            if (template is null)
            {
                return Results.NotFound();
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin
                && (string.IsNullOrWhiteSpace(principal.UserId) || !AgentAccessHelpers.WorkflowEditableByUser(template, principal.UserId)))
            {
                return Results.NotFound();
            }
            var accessResult = await AgentAccessHelpers.EnsureDelegationTemplateAccessAsync(httpContext, gateway, template, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            ownerUserId = template.OwnerUserId;

            return await ForwardingHelpers.ForwardSessionDeleteAsync(
                httpClientFactory,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}?ownerUserId={Uri.EscapeDataString(ownerUserId)}",
                cancellationToken);
        })
        .WithName("DeleteDelegationPlanTemplateViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get plan-templates templateId";
            m.Tags = new List<string>
            {
                "delegations",
                "plan-templates",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsWrite);
        });

        routes.MapGet("/api/workflows/{templateId}/runs", async (
            HttpContext httpContext,
            string templateId,
            int? limit,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.WorkflowsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var viewerUserId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
            if (string.IsNullOrWhiteSpace(viewerUserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var template = await ForwardingHelpers.GetRouteDelegationPlanTemplateAsync(
                httpClientFactory,
                config,
                templateId,
                viewerUserId,
                cancellationToken);
            if (template is null)
            {
                return Results.NotFound();
            }

            var accessResult = await AgentAccessHelpers.EnsureDelegationTemplateAccessAsync(httpContext, gateway, template, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            return await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<DelegationPlanDocument>>(
                httpClientFactory,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}/runs?ownerUserId={Uri.EscapeDataString(viewerUserId)}&limit={Math.Clamp(limit ?? 3, 1, 25)}",
                cancellationToken);
        })
        .WithName("ListDelegationPlanTemplateRunsViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get plan-templates templateId runs";
            m.Tags = new List<string>
            {
                "delegations",
                "plan-templates",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRead);
        });

        routes.MapPost("/api/workflows/{templateId}/runs", async (
            HttpContext httpContext,
            string templateId,
            DelegationPlanTemplateRunRequest request,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.WorkflowsRun);
            if (authResult is not null)
            {
                return authResult;
            }

            var viewer = OpenParrotPrincipal.From(httpContext)?.UserId;
            var template = await ForwardingHelpers.GetRouteDelegationPlanTemplateAsync(httpClientFactory, config, templateId, viewer, cancellationToken);
            if (template is null)
            {
                return Results.NotFound();
            }

            var executionAgentId = request.ExecutionAgentId ?? template.OwnerAgentId;
            request = request with { ExecutionAgentId = executionAgentId };
            var accessResult = await AgentAccessHelpers.EnsureWorkflowExecutionAccessAsync(httpContext, gateway, template, executionAgentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                if (string.IsNullOrWhiteSpace(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                request = request with { UserId = principal.UserId };
            }

            if (string.IsNullOrWhiteSpace(request.UserId))
            {
                return Results.BadRequest("userId is required.");
            }

            return await ForwardingHelpers.ForwardSessionWriteAsync<DelegationPlanTemplateRunRequest, DelegationPlanDocument>(
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}/run",
                request,
                cancellationToken,
                plan => $"/api/runs/{Uri.EscapeDataString(plan.PlanId)}");
        })
        .WithName("RunDelegationPlanTemplateViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get plan-templates templateId run";
            m.Tags = new List<string>
            {
                "delegations",
                "plan-templates",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRun);
        });

        routes.MapPost("/api/workflows/{templateId}/runs/{planId}/cancel", async (
            HttpContext httpContext,
            string templateId,
            string planId,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = ConnectAuthorizationHelpers.AuthorizePublic(httpContext, config, OpenParrotCapabilities.WorkflowsRun);
            if (authResult is not null)
            {
                return authResult;
            }

            var template = await ForwardingHelpers.GetRouteDelegationPlanTemplateAsync(httpClientFactory, config, templateId, cancellationToken);
            if (template is null)
            {
                return Results.NotFound();
            }

            var templateAccessResult = await AgentAccessHelpers.EnsureDelegationTemplateAccessAsync(httpContext, gateway, template, cancellationToken);
            if (templateAccessResult is not null)
            {
                return templateAccessResult;
            }

            var plan = await ForwardingHelpers.GetRouteDelegationPlanAsync(httpClientFactory, config, planId, cancellationToken);
            if (plan is null)
            {
                return Results.NotFound();
            }

            var planAccessResult = await AgentAccessHelpers.EnsureDelegationPlanAccessAsync(httpContext, gateway, plan, cancellationToken);
            if (planAccessResult is not null)
            {
                return planAccessResult;
            }

            if (!string.Equals(plan.OwnerUserId, template.OwnerUserId, StringComparison.Ordinal))
            {
                return Results.NotFound();
            }

            var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            using var message = new HttpRequestMessage(HttpMethod.Post, $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plans/{Uri.EscapeDataString(planId)}/cancel");
            var response = await client.SendAsync(message, cancellationToken);
            return await ForwardingHelpers.ToForwardedResultAsync<DelegationPlanDocument>(response, cancellationToken);
        })
        .WithName("CancelDelegationPlanTemplateRunViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get plan-templates templateId runs planId cancel";
            m.Tags = new List<string>
            {
                "delegations",
                "plan-templates",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRun);
        });
    }
}
