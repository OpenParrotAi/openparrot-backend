namespace OpenParrot.Shared.Contracts;

public sealed record RoutedRequest(
    string RequestId,
    string AgentId,
    string QueueName,
    DateTimeOffset EnqueuedAt
);
