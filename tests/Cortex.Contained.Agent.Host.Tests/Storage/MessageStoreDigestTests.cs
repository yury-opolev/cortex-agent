using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Storage;

public sealed class MessageStoreDigestTests : IAsyncDisposable, IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"digests-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public MessageStoreDigestTests()
    {
        this.store = new MessageStore(Path.Combine(this.tempDir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        try { Directory.Delete(this.tempDir, recursive: true); } catch { /* best effort */ }
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await this.store.OpenReaderAsync(CancellationToken.None);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task TryWriteDigestAsync_InsertThenRead_RoundTripsEveryField()
    {
        var digest = DigestTestContent.Digest(from: T0, through: T0.AddHours(1)) with
        {
            FirstEvidenceId = "ev_first",
            LastEvidenceId = "ev_last",
            Gaps = [new DigestGap(T0, T0.AddMinutes(5), 3, "merge_failed")],
        };

        Assert.True(await this.store.TryWriteDigestAsync(digest, 0, CancellationToken.None));
        var read = await this.store.GetDigestAsync("conv-1", CancellationToken.None);

        Assert.NotNull(read);
        Assert.Equal(digest.Content, read.Content);
        Assert.Equal(digest.ChannelId, read.ChannelId);
        Assert.Equal(1, read.Version);
        Assert.Equal(T0, read.CoversFromTs);
        Assert.Equal(T0.AddHours(1), read.CoversThroughTs);
        Assert.Equal("ev_first", read.FirstEvidenceId);
        Assert.Equal("ev_last", read.LastEvidenceId);
        Assert.Equal(4, read.MessageCount);
        Assert.Equal(DigestSources.Merge, read.Source);
        Assert.Equal(digest.UpdatedAt, read.UpdatedAt);
        Assert.Equal(digest.Gaps, read.Gaps);
    }

    [Fact]
    public async Task TryWriteDigestAsync_VersionConflict_ReturnsFalseAndKeepsTheRow()
    {
        await this.store.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);

        Assert.False(await this.store.TryWriteDigestAsync(DigestTestContent.Digest(content: "again"), 0, CancellationToken.None));
        Assert.False(await this.store.TryWriteDigestAsync(DigestTestContent.Digest(version: 3, content: "stale"), 2, CancellationToken.None));
        Assert.True(await this.store.TryWriteDigestAsync(DigestTestContent.Digest(version: 2, content: "next"), 1, CancellationToken.None));
        Assert.Equal("next", (await this.store.GetDigestAsync("conv-1", CancellationToken.None))!.Content);
    }

    [Fact]
    public async Task TryWriteDigestAsync_AppendsAContentFreeDigestUpdatedEvent()
    {
        await this.store.TryWriteDigestAsync(DigestTestContent.Digest(content: DigestTestContent.Valid + " zqdigestbody"), 0, CancellationToken.None);

        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'digest_updated' AND json_extract(Payload, '$.version') = 1 AND json_extract(Payload, '$.sha256') IS NOT NULL;"));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Payload LIKE '%zqdigestbody%';"));
    }

    [Fact]
    public async Task DeleteDigestAsync_AndDeleteAll_RemoveRows()
    {
        await this.store.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);
        await this.store.TryWriteDigestAsync(DigestTestContent.Digest(conversationId: "conv-2", channelId: "conv-2"), 0, CancellationToken.None);

        Assert.True(await this.store.DeleteDigestAsync("conv-1", CancellationToken.None));
        Assert.False(await this.store.DeleteDigestAsync("conv-1", CancellationToken.None));
        Assert.Equal(1, await this.store.DeleteAllDigestsAsync(CancellationToken.None));
        Assert.Null(await this.store.GetDigestAsync("conv-2", CancellationToken.None));
    }

    [Theory]
    [InlineData("conv-1", null, null, true)]
    [InlineData("other", null, null, false)]
    [InlineData("conv-1", 30, null, true)]
    [InlineData("conv-1", 90, null, false)]
    [InlineData("conv-1", null, -10, false)]
    [InlineData(null, null, null, true)]
    public async Task PurgeAsync_DeletesDigestsWhoseCoverageOverlapsTheScope(string? channel, int? fromMinutes, int? olderThanMinutes, bool deleted)
    {
        await this.store.TryWriteDigestAsync(DigestTestContent.Digest(from: T0, through: T0.AddMinutes(60)), 0, CancellationToken.None);
        var scope = new HistoryPurgeScope(
            channel,
            olderThanMinutes is { } o ? T0.AddMinutes(o) : null,
            fromMinutes is { } f ? T0.AddMinutes(f) : null);

        await this.store.PurgeAsync(new MessagePurgeRequest(scope), CancellationToken.None);

        Assert.Equal(deleted, await this.store.GetDigestAsync("conv-1", CancellationToken.None) is null);
    }

    [Fact]
    public async Task MetaFlags_RoundTrip()
    {
        Assert.False(await this.store.IsMetaFlagSetAsync("DigestMigrationV1", CancellationToken.None));

        await this.store.SetMetaFlagAsync("DigestMigrationV1", CancellationToken.None);

        Assert.True(await this.store.IsMetaFlagSetAsync("DigestMigrationV1", CancellationToken.None));
    }
}
