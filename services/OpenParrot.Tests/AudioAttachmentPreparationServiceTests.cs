using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class AudioAttachmentPreparationServiceTests
{
    [Fact]
    public async Task PrepareAsync_AddsTranscript_ForOllamaAudio_WhenEngineReturnsOne()
    {
        var service = new AudioAttachmentPreparationService(
            new StubAudioTranscriptionEngine(new AudioTranscriptionResult("Das ist transkribiert.", "de")),
            NullLogger<AudioAttachmentPreparationService>.Instance);

        var result = await service.PrepareAsync(
            new AgentRuntimeConfig(LlmProviderKind.Ollama, "gemma4", [], 1, []),
            [new MessageAttachment("att-audio", AttachmentKind.Audio, "audio/ogg", "aGVsbG8=", "voice.ogg", 5)],
            CancellationToken.None);

        var attachment = Assert.Single(result!);
        Assert.Equal("Das ist transkribiert.", attachment.TranscriptText);
        Assert.Equal("de", attachment.TranscriptLanguage);
    }

    [Fact]
    public async Task PrepareAsync_SkipsTranscription_ForNativeOpenAiAudioFormats()
    {
        var service = new AudioAttachmentPreparationService(
            new StubAudioTranscriptionEngine(new AudioTranscriptionResult("should not be used", "de")),
            NullLogger<AudioAttachmentPreparationService>.Instance);

        var result = await service.PrepareAsync(
            new AgentRuntimeConfig(LlmProviderKind.OpenAI, "gpt-4o-mini", [], 1, []),
            [new MessageAttachment("att-audio", AttachmentKind.Audio, "audio/mpeg", "aGVsbG8=", "voice.mp3", 5)],
            CancellationToken.None);

        var attachment = Assert.Single(result!);
        Assert.Null(attachment.TranscriptText);
    }

    [Fact]
    public async Task PrepareAsync_LeavesAudioUnchanged_WhenEngineReturnsNull()
    {
        var service = new AudioAttachmentPreparationService(
            new StubAudioTranscriptionEngine(null),
            NullLogger<AudioAttachmentPreparationService>.Instance);

        var result = await service.PrepareAsync(
            new AgentRuntimeConfig(LlmProviderKind.Ollama, "gemma4", [], 1, []),
            [new MessageAttachment("att-audio", AttachmentKind.Audio, "audio/ogg", "aGVsbG8=", "voice.ogg", 5)],
            CancellationToken.None);

        var attachment = Assert.Single(result!);
        Assert.Null(attachment.TranscriptText);
        Assert.Null(attachment.TranscriptLanguage);
    }

    private sealed class StubAudioTranscriptionEngine(AudioTranscriptionResult? result) : IAudioTranscriptionEngine
    {
        public Task<AudioTranscriptionResult?> TryTranscribeAsync(MessageAttachment attachment, CancellationToken cancellationToken)
        {
            return Task.FromResult(result);
        }
    }
}
