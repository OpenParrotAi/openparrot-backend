using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Tools.Question;

/// <summary>
/// Emits the two run-stream events the platform uses to surface a
/// <c>user_question</c> to in-stream clients and to notification surfaces.
/// </summary>
public interface IQuestionEventPublisher
{
    void PublishQuestion(AgentQuestionPayload payload);

    void PublishNotification(AgentQuestionNotificationPayload payload);
}

public sealed class QuestionEventPublisher : IQuestionEventPublisher
{
    private readonly IRunEventHub? _hub;

    public QuestionEventPublisher(IRunEventHub? hub)
    {
        _hub = hub;
    }

    public void PublishQuestion(AgentQuestionPayload payload)
    {
        _hub?.Publish(payload.RunId, new RunEvent("agent.question", payload, DateTimeOffset.UtcNow));
    }

    public void PublishNotification(AgentQuestionNotificationPayload payload)
    {
        _hub?.Publish(payload.RunId, new RunEvent("agent.question.notification", payload, DateTimeOffset.UtcNow));
    }
}
