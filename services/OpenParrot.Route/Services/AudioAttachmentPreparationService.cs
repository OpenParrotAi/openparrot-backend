using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services;

public interface IAudioAttachmentPreparationService
{
    Task<IReadOnlyList<MessageAttachment>?> PrepareAsync(AgentRuntimeConfig agentConfig, IReadOnlyList<MessageAttachment>? attachments, CancellationToken cancellationToken);
}

public sealed class AudioAttachmentPreparationService(
    IAudioTranscriptionEngine transcriptionEngine,
    ILogger<AudioAttachmentPreparationService> logger) : IAudioAttachmentPreparationService
{
    public AudioAttachmentPreparationService(ILogger<AudioAttachmentPreparationService> logger)
        : this(new DisabledAudioTranscriptionEngine(), logger)
    {
    }

    public Task<IReadOnlyList<MessageAttachment>?> PrepareAsync(AgentRuntimeConfig agentConfig, IReadOnlyList<MessageAttachment>? attachments, CancellationToken cancellationToken)
    {
        return PrepareCoreAsync(agentConfig, attachments, cancellationToken);
    }

    private async Task<IReadOnlyList<MessageAttachment>?> PrepareCoreAsync(AgentRuntimeConfig agentConfig, IReadOnlyList<MessageAttachment>? attachments, CancellationToken cancellationToken)
    {
        if (attachments is not { Count: > 0 })
        {
            return attachments;
        }

        var pendingTranscripts = attachments
            .Where(attachment => LlmAttachmentSupport.IsAudio(attachment))
            .Where(attachment => RequiresTranscript(agentConfig.Provider, attachment))
            .Where(attachment => string.IsNullOrWhiteSpace(attachment.TranscriptText))
            .ToArray();

        if (pendingTranscripts.Length == 0)
        {
            return attachments;
        }

        var updated = new List<MessageAttachment>(attachments.Count);
        foreach (var attachment in attachments)
        {
            if (!pendingTranscripts.Contains(attachment))
            {
                updated.Add(attachment);
                continue;
            }

            var transcript = await transcriptionEngine.TryTranscribeAsync(attachment, cancellationToken);
            if (transcript is null)
            {
                logger.LogDebug(
                    "Audio attachment {Attachment} for provider {Provider} model {Model} still requires transcript preparation, but the configured engine produced no transcript.",
                    DescribeAttachment(attachment),
                    agentConfig.Provider,
                    agentConfig.Model);
            }

            updated.Add(transcript is null
                ? attachment
                : attachment with
                {
                    TranscriptText = transcript.Text,
                    TranscriptLanguage = string.IsNullOrWhiteSpace(attachment.TranscriptLanguage)
                        ? transcript.Language
                        : attachment.TranscriptLanguage
                });
        }

        return updated;
    }

    private static string DescribeAttachment(MessageAttachment attachment)
    {
        return string.IsNullOrWhiteSpace(attachment.FileName)
            ? attachment.AttachmentId
            : attachment.FileName;
    }

    private static bool RequiresTranscript(LlmProviderKind provider, MessageAttachment attachment)
    {
        if (!LlmAttachmentSupport.IsAudio(attachment))
        {
            return false;
        }

        return provider switch
        {
            LlmProviderKind.OpenAI => LlmAttachmentSupport.TryGetOpenAiAudioFormat(attachment) is null,
            _ => true
        };
    }
}
