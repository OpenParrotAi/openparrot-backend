using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Delegation;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Owns the delegation routes:
/// <list type="bullet">
///   <item><c>GET  /api/route/delegations/{delegationId}</c> \u2014 current status.</item>
///   <item><c>GET  /api/route/plans/{planId}</c> \u2014 plan state.</item>
///   <item><c>POST /api/route/plans/{planId}/cancel</c> \u2014 cancel a plan.</item>
/// </list>
/// </summary>
internal sealed class DelegationEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/delegations/{delegationId}", async (
            HttpContext httpContext,
            string delegationId,
            IConfiguration config,
            IDelegationStatusResolver delegationStatusResolver,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteRead);
            if (authResult is not null)
            {
                return authResult;
            }

            try
            {
                var status = await delegationStatusResolver.ResolveAsync(delegationId, cancellationToken);
                return Results.Ok(status);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Delegation request failed");
            }
        })
        .WithName("GetRouteDelegationStatus")
        .WithOpenParrot(m =>
        {
            m.Summary = "Resolve the current status of a delegation";
            m.Description = "Returns the latest delegation status, or 502 if the delegated agent is unreachable.";
            m.Tags = new List<string> { "route", "delegations" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteRead);
        });

        routes.MapGet("/api/route/plans/{planId}", async (
            HttpContext httpContext,
            string planId,
            IDelegationPlanDocumentBuilder planBuilder,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AuthorizeWorkflowOrAdmin(httpContext, config, OpenParrotCapabilities.WorkflowsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var document = await planBuilder.BuildAsync(planId, cancellationToken);
            if (document is null) return Results.NotFound();
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User
                && !principal.IsAdmin
                && !string.Equals(document.OwnerUserId, principal.UserId, StringComparison.Ordinal))
            {
                return Results.NotFound();
            }
            return Results.Ok(document);
        })
        .WithName("GetRouteDelegationPlan")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get the current state of a delegation plan";
            m.Description = "Returns the per-node statuses, edges, and final-output snapshot of the plan.";
            m.Tags = new List<string> { "route", "delegations", "plans" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRead);
        });

        routes.MapPost("/api/route/plans/{planId}/cancel", async (
            HttpContext httpContext,
            string planId,
            IServiceScopeFactory scopeFactory,
            IDelegationPlanDocumentBuilder planBuilder,
            RouteQueue queue,
            IStandaloneDelegationCoordinator standaloneDelegationCoordinator,
            IWorkflowResultStore workflowResults,
            IConfiguration config,
            ILogger<DelegationEndpointModule> logger,
            CancellationToken cancellationToken) =>
        {
            var authResult = AuthorizeWorkflowOrAdmin(httpContext, config, OpenParrotCapabilities.WorkflowsRun);
            if (authResult is not null)
            {
                return authResult;
            }

            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            var plan = await store.GetPlanAsync(planId, cancellationToken);
            if (plan is null)
            {
                return Results.NotFound();
            }
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User
                && !principal.IsAdmin
                && !string.Equals(plan.OwnerUserId, principal.UserId, StringComparison.Ordinal))
            {
                return Results.NotFound();
            }

            var planStatus = Enum.Parse<DelegationPlanStatus>(plan.Status);
            if (planStatus is not (DelegationPlanStatus.Completed or DelegationPlanStatus.Failed or DelegationPlanStatus.Cancelled))
            {
                var nodes = await store.GetNodesAsync(planId, cancellationToken);
                var queuedDelegationIds = nodes
                    .Where(n => string.Equals(n.Status, DelegationNodeStatus.Queued.ToString(), StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(n.DelegationId))
                    .Select(n => n.DelegationId!)
                    .ToArray();

                await queue.DeleteQueuedByCorrelationIdsAsync(queuedDelegationIds, cancellationToken);
                await store.CancelPlanAsync(planId, "Cancelled by user.", DateTimeOffset.UtcNow, cancellationToken);
                await workflowResults.PublishAsync(planId, cancellationToken);

                // A node's run may be waiting on a user_question (blocked in-window
                // or suspended as WaitingForInput). Cancel those questions so the
                // waiting runs finalize and a late answer cannot ghost-resume the
                // cancelled plan. Best-effort: plan cancellation itself stands.
                try
                {
                    var coordinator = scope.ServiceProvider.GetRequiredService<Tools.Question.DurableQuestionCoordinator>();
                    var cancelledQuestions = await coordinator.CancelPlanQuestionsAsync(planId, cancellationToken);
                    if (cancelledQuestions > 0)
                    {
                        logger.LogInformation(
                            "Cancelled {Count} pending question(s) while cancelling plan {PlanId}.",
                            cancelledQuestions, planId);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Cancelling pending questions for plan {PlanId} failed.", planId);
                }

                try
                {
                    var cancelledDelegations = await standaloneDelegationCoordinator.CancelForPlanAsync(planId, cancellationToken);
                    if (cancelledDelegations > 0)
                    {
                        logger.LogInformation(
                            "Cancelled {Count} standalone delegation continuation(s) while cancelling plan {PlanId}.",
                            cancelledDelegations,
                            planId);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Cancelling standalone delegations for plan {PlanId} failed.", planId);
                }
            }

            var document = await planBuilder.BuildAsync(planId, cancellationToken);
            return document is null ? Results.NotFound() : Results.Ok(document);
        })
        .WithName("CancelRouteDelegationPlan")
        .WithOpenParrot(m =>
        {
            m.Summary = "Cancel an in-flight delegation plan";
            m.Description = "Cancels the plan, removes its queued delegations, and returns the final plan document. " +
                            "Plans already in a terminal state are returned as-is.";
            m.Tags = new List<string> { "route", "delegations", "plans" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsRun);
        });
    }

    private static IResult? AuthorizeWorkflowOrAdmin(HttpContext context, IConfiguration config, string workflowCapability)
    {
        var result = OpenParrotSecurity.AuthorizeGatewayCapability(context, config, workflowCapability);
        return result is null
            ? null
            : OpenParrotSecurity.AuthorizeGatewayCapability(context, config, OpenParrotCapabilities.RouteAdmin, adminOnly: true);
    }
}
