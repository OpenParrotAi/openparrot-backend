using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Connect.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class TelegramInboundOffsetStoreTests
{
    [Fact]
    public async Task AdvanceOffsetAsync_PersistsHighestOffset()
    {
        var path = Path.Combine(Path.GetTempPath(), $"openparrot-offsets-{Guid.NewGuid():N}.json");
        try
        {
            var store = CreateStore(path);
            await store.AdvanceOffsetAsync("jarvis-telegram", 42, CancellationToken.None);
            await store.AdvanceOffsetAsync("jarvis-telegram", 12, CancellationToken.None);

            var reloaded = CreateStore(path);
            var offset = await reloaded.GetOffsetAsync("jarvis-telegram", CancellationToken.None);

            Assert.Equal(42, offset);
        }
        finally
        {
            DeleteMatching(path);
        }
    }

    [Fact]
    public async Task GetOffsetAsync_QuarantinesCorruptFileAndRecoversFromZero()
    {
        var path = Path.Combine(Path.GetTempPath(), $"openparrot-offsets-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, "{ not-json", CancellationToken.None);

            var store = CreateStore(path);
            var offset = await store.GetOffsetAsync("jarvis-telegram", CancellationToken.None);
            await store.AdvanceOffsetAsync("jarvis-telegram", 9, CancellationToken.None);

            var reloaded = CreateStore(path);

            Assert.Equal(0, offset);
            Assert.Equal(9, await reloaded.GetOffsetAsync("jarvis-telegram", CancellationToken.None));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, $"{Path.GetFileName(path)}.corrupt.*"));
        }
        finally
        {
            DeleteMatching(path);
        }
    }

    private static TelegramInboundOffsetStore CreateStore(string path)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Telegram:InboundOffsetPath"] = path
            })
            .Build();

        return new TelegramInboundOffsetStore(config, NullLogger<TelegramInboundOffsetStore>.Instance);
    }

    private static void DeleteMatching(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(directory, $"{Path.GetFileName(path)}*"))
        {
            File.Delete(file);
        }
    }
}