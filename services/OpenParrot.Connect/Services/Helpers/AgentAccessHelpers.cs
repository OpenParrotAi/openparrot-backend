using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Agent-assignment and delegation-template access helpers used by the
/// settings and admin endpoints. Pure functions that take the gateway
/// + principal and return a typed <see cref="IResult"/> short-circuit or
/// a boolean decision.
/// </summary>
internal static class AgentAccessHelpers
{
    public static async Task<IResult?> EnsureChatSessionAgentAccessAsync(HttpContext context, AgentSettingsGateway store, string agentId, CancellationToken ct)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (string.IsNullOrWhiteSpace(principal?.UserId)) return Results.Unauthorized();
        if (principal.Kind == OpenParrotPrincipalKind.Client && !OpenParrotSecurity.ClientCanAccessAgent(principal, agentId))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        var agent = await store.GetForUserAsync(principal.UserId, agentId, ct);
        if (agent is null || agent.AgentId != agentId) return Results.NotFound();
        return agent.Kind == AgentKind.UserAgent ? null : Results.BadRequest("This agent is not available for chats.");
    }

    public static async Task<HashSet<string>> GetAllowedAgentIdsAsync(
        AgentSettingsGateway store,
        string userId,
        CancellationToken cancellationToken)
    {
        var allowedAgents = await store.ListForUserAsync(userId, cancellationToken);
        return allowedAgents.Select(agent => agent.AgentId).ToHashSet(StringComparer.Ordinal);
    }

    public static async Task<HashSet<string>> GetAllowedUserAgentIdsAsync(
        AgentSettingsGateway store,
        string userId,
        CancellationToken cancellationToken)
    {
        var allowedAgents = await store.ListForUserAsync(userId, cancellationToken, AgentKind.UserAgent);
        return allowedAgents.Select(agent => agent.AgentId).ToHashSet(StringComparer.Ordinal);
    }

    public static async Task<IResult?> EnsureAssignedAgentAccessAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        string agentId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.Client)
        {
            return OpenParrotSecurity.ClientCanAccessAgent(principal, agentId)
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return null;
        }

        if (string.IsNullOrEmpty(principal.UserId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var allowedAgent = await store.GetForUserAsync(principal.UserId, agentId, cancellationToken);
        return allowedAgent is null ? Results.NotFound() : null;
    }

    public static async Task<IResult?> EnsureAssignedAgentAccessForTaskUserAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        string agentId,
        string targetUserId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.Client)
        {
            return OpenParrotSecurity.ClientCanActForUser(principal, targetUserId)
                && OpenParrotSecurity.ClientCanAccessAgent(principal, agentId)
                    ? null
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (principal?.Kind != OpenParrotPrincipalKind.User)
        {
            return null;
        }

        var effectiveUserId = principal.IsAdmin ? targetUserId : principal.UserId;
        if (string.IsNullOrWhiteSpace(effectiveUserId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var allowedAgent = await store.GetForUserAsync(effectiveUserId, agentId, cancellationToken);
        return allowedAgent is null ? Results.NotFound() : null;
    }

    public static async Task<IResult?> EnsureUserAgentAccessAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        string agentId,
        CancellationToken cancellationToken,
        bool forbiddenWhenUnassigned = false)
    {
        AgentConfiguration? agent;
        try
        {
            agent = await store.GetAsync(agentId, cancellationToken);
        }
        catch (AgentSettingsAccessException)
        {
            // A denied delegated Settings lookup is a denied ingress request, not a
            // server error. Do not reveal the upstream error or enqueue any work.
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (AgentConfigurationValidationException)
        {
            return null;
        }

        if (agent is null)
        {
            return Results.NotFound();
        }

        if (agent.Kind != AgentKind.UserAgent)
        {
            return Results.BadRequest(new { error = "Backoffice agents are not available for chats, tasks, or jobs." });
        }

        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.Client)
        {
            return OpenParrotSecurity.ClientCanAccessAgent(principal, agentId)
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
        {
            if (string.IsNullOrEmpty(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var allowedAgent = await store.GetForUserAsync(principal.UserId, agentId, cancellationToken);
            return allowedAgent is null
                ? (forbiddenWhenUnassigned ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.NotFound())
                : null;
        }

        return null;
    }

    public static async Task<IResult?> EnsureUserAgentAccessForTaskUserAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        string agentId,
        string targetUserId,
        CancellationToken cancellationToken)
    {
        var assignedAccess = await EnsureAssignedAgentAccessForTaskUserAsync(httpContext, store, agentId, targetUserId, cancellationToken);
        if (assignedAccess is not null)
        {
            return assignedAccess;
        }

        AgentConfiguration? agent;
        try
        {
            agent = await store.GetAsync(agentId, cancellationToken);
        }
        catch (AgentConfigurationValidationException)
        {
            return null;
        }

        if (agent is null)
        {
            return Results.NotFound();
        }

        return agent.Kind == AgentKind.UserAgent ? null : Results.BadRequest(new { error = "Backoffice agents are not available for chats, tasks, or jobs." });
    }

    public static bool DelegationTemplateOwnerAllowed(
        DelegationPlanTemplateDocument template,
        HashSet<string> allowedUserAgentIds)
    {
        return allowedUserAgentIds.Contains(template.OwnerAgentId);
    }

    public static bool WorkflowVisibleToUser(DelegationPlanTemplateDocument template, string userId)
        => string.Equals(template.OwnerUserId, userId, StringComparison.Ordinal)
            || template.Availability == WorkflowAvailability.Global
            || template.IsSharedWithCurrentUser;

    public static bool WorkflowEditableByUser(DelegationPlanTemplateDocument template, string userId)
        => string.Equals(template.OwnerUserId, userId, StringComparison.Ordinal)
            || (template.Availability == WorkflowAvailability.Global && template.Editability == WorkflowEditability.Global);

    public static async Task<IResult?> EnsureWorkflowExecutionAccessAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        DelegationPlanTemplateDocument template,
        string executionAgentId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
        {
            if (string.IsNullOrWhiteSpace(principal.UserId) || !WorkflowVisibleToUser(template, principal.UserId)) return Results.NotFound();
            var allowed = await GetAllowedUserAgentIdsAsync(store, principal.UserId, cancellationToken);
            if (!allowed.Contains(executionAgentId)) return Results.NotFound();
        }

        var executionAgent = await store.GetAsync(executionAgentId, cancellationToken);
        if (executionAgent is null) return Results.NotFound();
        var targetError = DelegationPlanTemplateValidator.GetNodeTargetValidationError(
            executionAgentId, template.Nodes, executionAgent.DelegationAllowlist ?? []);
        return targetError is null ? null : Results.BadRequest(targetError);
    }

    public static async Task<IResult?> EnsureDelegationTemplateAccessAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        DelegationPlanTemplateDocument template,
        CancellationToken cancellationToken,
        bool enforceDelegationAllowlist = false)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
        {
            if (string.IsNullOrWhiteSpace(principal.UserId) || !WorkflowVisibleToUser(template, principal.UserId))
            {
                return Results.NotFound();
            }
        }

        if (enforceDelegationAllowlist) return await EnsureWorkflowExecutionAccessAsync(httpContext, store, template, template.OwnerAgentId, cancellationToken);

        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return null;
        }

        return null;
    }

    public static async Task<IResult?> EnsureDelegationTemplateDraftAccessAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        DelegationPlanTemplateUpsertRequest request,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin && string.IsNullOrWhiteSpace(principal.UserId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var (ownerError, owner) = await ResolveWorkflowOwnerAsync(store, request.OwnerAgentId, cancellationToken);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var allowlistError = DelegationPlanTemplateValidator.GetNodeTargetValidationError(
            request.OwnerAgentId,
            request.Nodes,
            owner!.DelegationAllowlist ?? []);
        if (allowlistError is not null)
        {
            return Results.BadRequest(allowlistError);
        }

        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return null;
        }

        var allowedUserAgentIds = await GetAllowedUserAgentIdsAsync(store, principal.UserId!, cancellationToken);
        return allowedUserAgentIds.Contains(request.OwnerAgentId) ? null : Results.NotFound();
    }

    public static async Task<IResult?> EnsureDelegationPlanAccessAsync(
        HttpContext httpContext,
        AgentSettingsGateway store,
        DelegationPlanDocument plan,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
        {
            if (string.IsNullOrWhiteSpace(principal.UserId) || !string.Equals(principal.UserId, plan.OwnerUserId, StringComparison.Ordinal))
            {
                return Results.NotFound();
            }
        }

        var (ownerError, _) = await ResolveWorkflowOwnerAsync(store, plan.OwnerAgentId, cancellationToken);
        if (ownerError is not null)
        {
            return ownerError;
        }

        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return null;
        }

        var allowedUserAgentIds = await GetAllowedUserAgentIdsAsync(store, principal.UserId!, cancellationToken);
        return allowedUserAgentIds.Contains(plan.OwnerAgentId) ? null : Results.NotFound();
    }

    private static async Task<(IResult? Error, AgentConfiguration? Owner)> ResolveWorkflowOwnerAsync(
        AgentSettingsGateway store,
        string ownerAgentId,
        CancellationToken cancellationToken)
    {
        var ownerAgent = await store.GetAsync(ownerAgentId, cancellationToken);
        if (ownerAgent is null)
        {
            return (Results.NotFound(), null);
        }

        return ownerAgent.Kind == AgentKind.UserAgent
            ? (null, ownerAgent)
            : (Results.BadRequest(new { error = "Workflow owner agent must be a User Agent." }), null);
    }
}
