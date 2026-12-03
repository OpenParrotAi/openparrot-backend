using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Llm;

public sealed record LlmTurnAttempt(
    int AttemptNumber,
    LlmProviderKind Provider,
    string Model,
    bool IsSecondary);

public sealed record LlmTurnExecutionResult(
    LlmTurnResult Result,
    ProviderRuntimeSettingsRecord? ProviderRuntime,
    LlmTurnAttempt SuccessfulAttempt);

public sealed class LlmFailoverExhaustedException(
    LlmTurnAttempt primaryAttempt,
    Exception primaryFailure,
    LlmTurnAttempt secondaryAttempt,
    Exception secondaryFailure)
    : Exception(
        $"Primary LLM provider {primaryAttempt.Provider} was unavailable and secondary LLM provider " +
        $"{secondaryAttempt.Provider} also failed: {SafeFailureMessage(secondaryFailure)}",
        secondaryFailure)
{
    public LlmTurnAttempt PrimaryAttempt { get; } = primaryAttempt;
    public Exception PrimaryFailure { get; } = primaryFailure;
    public LlmTurnAttempt SecondaryAttempt { get; } = secondaryAttempt;
    public Exception SecondaryFailure { get; } = secondaryFailure;

    private static string SafeFailureMessage(Exception exception) =>
        exception is LlmProviderCallException providerFailure
            ? providerFailure.Message
            : "The secondary provider call failed.";
}

public sealed class LlmTurnFailoverExecutor(
    ILlmProviderFactory providerFactory,
    RouteSettingsClient settingsClient,
    ILogger logger)
{
    public async Task<LlmTurnExecutionResult> CompleteAsync(
        AgentRuntimeConfig agentConfig,
        LlmTurnRequest request,
        Func<LlmTurnAttempt, CancellationToken, Task>? onAttemptStarted,
        Func<LlmTurnAttempt, Exception, CancellationToken, Task>? onAttemptFailed,
        CancellationToken cancellationToken)
    {
        var primaryAttempt = new LlmTurnAttempt(1, agentConfig.Provider, agentConfig.Model, false);
        try
        {
            return await CompleteAttemptAsync(primaryAttempt, request, onAttemptStarted, cancellationToken);
        }
        catch (Exception primaryFailure) when (primaryFailure is not OperationCanceledException)
        {
            if (onAttemptFailed is not null)
            {
                await onAttemptFailed(primaryAttempt, primaryFailure, cancellationToken);
            }

            if (!IsAvailabilityFailure(primaryFailure)
                || agentConfig.SecondaryProvider is not { } secondaryProvider
                || string.IsNullOrWhiteSpace(agentConfig.SecondaryModel))
            {
                throw;
            }

            var secondaryAttempt = new LlmTurnAttempt(2, secondaryProvider, agentConfig.SecondaryModel, true);
            logger.LogWarning(
                primaryFailure,
                "Primary LLM provider {PrimaryProvider} model {PrimaryModel} was unavailable; attempting secondary provider {SecondaryProvider} model {SecondaryModel}.",
                primaryAttempt.Provider,
                primaryAttempt.Model,
                secondaryAttempt.Provider,
                secondaryAttempt.Model);

            try
            {
                return await CompleteAttemptAsync(secondaryAttempt, request, onAttemptStarted, cancellationToken);
            }
            catch (Exception secondaryFailure) when (secondaryFailure is not OperationCanceledException)
            {
                if (onAttemptFailed is not null)
                {
                    await onAttemptFailed(secondaryAttempt, secondaryFailure, cancellationToken);
                }

                throw new LlmFailoverExhaustedException(
                    primaryAttempt,
                    primaryFailure,
                    secondaryAttempt,
                    secondaryFailure);
            }
        }
    }

    public static string SafeFailureMessage(Exception exception) =>
        exception is LlmProviderCallException providerFailure
            ? providerFailure.Message
            : "LLM provider call failed.";

    private async Task<LlmTurnExecutionResult> CompleteAttemptAsync(
        LlmTurnAttempt attempt,
        LlmTurnRequest request,
        Func<LlmTurnAttempt, CancellationToken, Task>? onAttemptStarted,
        CancellationToken cancellationToken)
    {
        if (onAttemptStarted is not null)
        {
            await onAttemptStarted(attempt, cancellationToken);
        }

        var providerRuntime = settingsClient.GetProviderRuntime(attempt.Provider);
        var targetedRequest = request with
        {
            Provider = attempt.Provider,
            Model = attempt.Model
        };
        var result = await providerFactory.Resolve(attempt.Provider).CompleteTurnAsync(targetedRequest, cancellationToken);
        return new LlmTurnExecutionResult(result, providerRuntime, attempt);
    }

    private static bool IsAvailabilityFailure(Exception exception) =>
        exception is LlmProviderCallException { IsAvailabilityFailure: true }
        || exception is HttpRequestException;
}
