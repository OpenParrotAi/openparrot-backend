using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

public interface IAudioTranscriptionEngine
{
    Task<AudioTranscriptionResult?> TryTranscribeAsync(MessageAttachment attachment, CancellationToken cancellationToken);
}

public sealed record AudioTranscriptionResult(string Text, string? Language = null);

public sealed class DisabledAudioTranscriptionEngine : IAudioTranscriptionEngine
{
    public Task<AudioTranscriptionResult?> TryTranscribeAsync(MessageAttachment attachment, CancellationToken cancellationToken)
    {
        return Task.FromResult<AudioTranscriptionResult?>(null);
    }
}
