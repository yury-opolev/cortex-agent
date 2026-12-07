using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Storage;

public sealed class MessageStoreSourceLookupTests : IAsyncDisposable, IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"srclookup-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public MessageStoreSourceLookupTests()
    {
        Directory.CreateDirectory(this.dir);
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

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
    }

    [Fact]
    public void SourceInfoSql_RendererLookup_HasNoPerRowAggregate()
    {
        Assert.DoesNotContain("COUNT", MessageStore.SourceInfoSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetSourceInfoAsync_ManyIdsOnALargeChannel_StaysFast()
    {
        var rows = Enumerable.Range(0, 20_000).Select(i => new MessageRecord
        {
            UserId = "u",
            ChannelId = "big",
            Role = i % 2 == 0 ? "user" : "assistant",
            Content = "invented " + i,
            Timestamp = T0.AddSeconds(i),
            Category = i % 7 == 0 ? MessageCategory.Internal : MessageCategory.Normal,
        }).ToList();
        await this.store.BulkInsertAsync(rows);
        var ids = Enumerable.Range(1, 1000).Select(i => (long)(i * 19)).ToList();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = await this.store.GetSourceInfoAsync(ids, CancellationToken.None);
        watch.Stop();

        Assert.Equal(1000, found.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"lookup took {watch.Elapsed}");
    }

    [Fact]
    public async Task LocateInHistoryAsync_VisibleMessage_CountsNewerVisibleRowsOfItsChannel()
    {
        var first = await this.store.SaveMessageAsync("u", "ch-a", "user", "invented one", T0);
        await this.store.SaveMessageAsync("assistant", "ch-a", "assistant", "invented two", T0.AddMinutes(1));
        await this.store.SaveMessageAsync("u", "ch-a", "user", "hidden", T0.AddMinutes(2), category: MessageCategory.Internal);
        await this.store.SaveMessageAsync("u", "ch-b", "user", "other channel", T0.AddMinutes(3));

        Assert.Equal(1, await this.store.LocateInHistoryAsync("ch-a", first, CancellationToken.None));
        Assert.Null(await this.store.LocateInHistoryAsync("ch-b", first, CancellationToken.None));
        Assert.Null(await this.store.LocateInHistoryAsync("ch-a", 9999, CancellationToken.None));
    }
}
