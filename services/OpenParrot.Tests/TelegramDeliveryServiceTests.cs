using OpenParrot.Connect.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class TelegramDeliveryServiceTests
{
    [Fact]
    public void SplitTextIntoTelegramChunks_LeavesShortMessagesUntouched()
    {
        const string text = "short telegram message";

        var chunks = TelegramDeliveryService.SplitTextIntoTelegramChunks(text);

        Assert.Single(chunks);
        Assert.Equal(text, chunks[0]);
    }

    [Fact]
    public void SplitTextIntoTelegramChunks_SplitsLongMessagesWithinTelegramLimit()
    {
        var text = string.Join("\n\n", Enumerable.Repeat(new string('A', 600), 8));

        var chunks = TelegramDeliveryService.SplitTextIntoTelegramChunks(text);

        Assert.True(text.Length > 4096);
        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1, 4096));
        Assert.Equal(text, string.Join("\n\n", chunks));
    }
}
