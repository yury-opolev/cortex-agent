using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Storage;

public sealed class MessageStoreSourceLookupTests : IAsyncDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"srclookup-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public MessageStoreSourceLookupTests()
    {
        Directory.CreateDirectory(this.dir);
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(this.dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public async Task GetSourceInfoAsync_StoredAndMissingIds_ReturnsMetadataOfStoredOnly()
    {
        var first = await this.store.SaveMessageAsync("u", "ch-a", "user", "invented one", T0);
        await this.store.SaveMessageAsync("assistant", "ch-a", "assistant", "invented two", T0.AddMinutes(1));
        await this.store.SaveMessageAsync("u", "ch-a", "user", "hidden", T0.AddMinutes(2), category: MessageCategory.Internal);
        await this.store.SaveMessageAsync("u", "ch-b", "user", "other channel", T0.AddMinutes(3));

        var found = await this.store.GetSourceInfoAsync([first, 9999], CancellationToken.None);

        var info = Assert.Single(found).Value;
        Assert.Equal(first, info.Id);
        Assert.Equal("user", info.Role);
        Assert.Equal("ch-a", info.ChannelId);
        Assert.Equal(T0, info.Timestamp);
        Assert.Equal(1, info.NewerVisibleInChannel);
    }
}
