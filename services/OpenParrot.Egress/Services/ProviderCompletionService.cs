using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public sealed class ProviderCompletionService(
    ISettingsRuntimeClient settings,
    ProviderConnectionScope connectionScope,
    IEnumerable<ILlmProviderClient> providers,
    IConfiguration configuration)
{
    public async Task<EgressProviderCompletionResponse> CompleteAsync(
        EgressProviderCompletionRequest request,
        CancellationToken cancellationToken)
    {
        var turn = request.Turn;
        try
        {
            var connection = await settings.GetProviderConnectionAsync(turn.Provider, cancellationToken);
            ValidateConnection(connection);
            using var scope = connectionScope.Push(connection);
            var providerClient = providers.FirstOrDefault(candidate => candidate.Provider == turn.Provider)
                ?? throw EgressFailures.Configuration(
                    "provider_unsupported",
                    "The requested provider is not supported by the outbound broker.");
            var result = await providerClient.CompleteTurnAsync(turn, cancellationToken);
            return new EgressProviderCompletionResponse(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (EgressOperationException ex)
        {
            return new EgressProviderCompletionResponse(null, ex.Failure);
        }
        catch (Exception ex) when (EgressFailures.ContainsProviderOriginPolicyException(ex))
        {
            return new EgressProviderCompletionResponse(null, new EgressFailure(
                "provider_origin_denied",
                EgressFailureKind.Policy,
                "The provider destination was denied by outbound policy."));
        }
        catch (LlmProviderCallException ex)
        {
            var kind = ex.FailureKind switch
            {
                LlmProviderFailureKind.Availability => EgressFailureKind.Availability,
                LlmProviderFailureKind.Configuration => EgressFailureKind.Configuration,
                LlmProviderFailureKind.Request => EgressFailureKind.Request,
                _ => EgressFailureKind.Response
            };
            return new EgressProviderCompletionResponse(null, new EgressFailure(
                Code: "provider_call_failed",
                Kind: kind,
                Message: kind switch
                {
                    EgressFailureKind.Availability => "The provider is temporarily unavailable.",
                    EgressFailureKind.Configuration => "The provider is not configured for this request.",
                    EgressFailureKind.Request => "The provider rejected the request.",
                    _ => "The provider returned an unusable response."
                },
                StatusCode: ex.StatusCode is null ? null : (int)ex.StatusCode.Value));
        }
        catch (HttpRequestException)
        {
            return new EgressProviderCompletionResponse(null, new EgressFailure(
                "provider_unavailable",
                EgressFailureKind.Availability,
                "The provider could not be reached through the outbound broker."));
        }
        catch (Exception)
        {
            return new EgressProviderCompletionResponse(null, new EgressFailure(
                "provider_response_invalid",
                EgressFailureKind.Response,
                "The provider returned an unusable response."));
        }
    }

    internal void ValidateConnection(ProviderRuntimeConnectionRecord connection)
    {
        if (connection.ApiKeyState == ProviderCredentialState.ReentryRequired)
        {
            throw EgressFailures.Configuration(
                "provider_credential_reentry_required",
                "The provider credential must be re-entered before it can be used.");
        }
        if (connection.ApiKeyState == ProviderCredentialState.Present
            != !string.IsNullOrWhiteSpace(connection.ApiKey))
        {
            throw EgressFailures.Configuration(
                "provider_credential_state_invalid",
                "The provider credential state is inconsistent and cannot be used.");
        }

        try
        {
            var canonicalOrigin = ProviderOriginPolicy.GetCanonicalOrigin(connection.BaseUrl);
            if (!string.Equals(canonicalOrigin, connection.CredentialOrigin, StringComparison.Ordinal))
            {
                throw new ProviderOriginPolicyException(
                    "The provider credential is not bound to the configured origin.");
            }
            if (!ProviderOriginPolicy.IsProviderOriginApproved(connection.Provider, connection.BaseUrl, configuration))
            {
                throw new ProviderOriginPolicyException(
                    "The provider origin is not approved by the administrator.");
            }
            ProviderOriginPolicy.EnsureCredentialTransport(
                connection.Provider,
                connection.BaseUrl,
                !string.IsNullOrWhiteSpace(connection.ApiKey),
                configuration);
        }
        catch (ProviderOriginPolicyException ex)
        {
            throw EgressFailures.Policy(
                "provider_origin_denied",
                "The provider destination or credential transport was denied by policy.",
                ex);
        }
    }
}
