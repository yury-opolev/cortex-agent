using Cortex.Contained.Agent.Host.Agent.Context.Digest;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class InMemoryConversationDigestStoreTests
{
    private readonly InMemoryConversationDigestStore store = new();

    [Fact]
    public async Task TryWrite_InsertThenAdvance_ReadsTheLatestVersion()
    {
        Assert.True(await this.store.TryWriteDigestAsync(DigestTestContent.Digest(version: 1), 0, CancellationToken.None));
        Assert.True(await this.store.TryWriteDigestAsync(DigestTestContent.Digest(version: 2, content: "v2"), 1, CancellationToken.None));

        var read = await this.store.GetDigestAsync("conv-1", CancellationToken.None);

        Assert.Equal(2, read!.Version);
        Assert.Equal("v2", read.Content);
    }

    [Fact]
    public async Task TryWrite_StaleExpectedVersion_ReturnsFalseAndKeepsTheRow()
    {
        await this.store.TryWriteDigestAsync(DigestTestContent.Digest(version: 1), 0, CancellationToken.None);

        Assert.False(await this.store.TryWriteDigestAsync(DigestTestContent.Digest(version: 1, content: "other"), 0, CancellationToken.None));
        Assert.Equal(DigestTestContent.Valid, (await this.store.GetDigestAsync("conv-1", CancellationToken.None))!.Content);
    }

    [Fact]
    public async Task DeleteAndFlags_Work()
    {
        await this.store.TryWriteDigestAsync(DigestTestContent.Digest(version: 1), 0, CancellationToken.None);

        Assert.True(await this.store.DeleteDigestAsync("conv-1", CancellationToken.None));
        Assert.Null(await this.store.GetDigestAsync("conv-1", CancellationToken.None));
        Assert.False(await this.store.IsMetaFlagSetAsync("k", CancellationToken.None));
        await this.store.SetMetaFlagAsync("k", CancellationToken.None);
        Assert.True(await this.store.IsMetaFlagSetAsync("k", CancellationToken.None));
    }
}
