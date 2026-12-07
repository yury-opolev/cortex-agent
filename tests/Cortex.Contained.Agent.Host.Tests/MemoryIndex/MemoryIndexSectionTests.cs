using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class MemoryIndexSectionTests
{
    private const string Index = "- Health: gym programme\n- Food: coffee habits";
    private readonly IMemoryIndexStore store = Substitute.For<IMemoryIndexStore>();

    private static MemoryIndexVersion Nightly(string content) => new(4, content, "fp", 2, DateTimeOffset.UnixEpoch, MemoryIndexSources.Nightly);

    private MemoryIndexSection Section(IStorageState? storage = null) => new(this.store, NullLogger<MemoryIndexSection>.Instance, storage);

    [Fact]
    public void Render_NonEmpty_HeadingIntroAndTheLinesWhole()
    {
        Assert.Equal(
            "\n\n## What you have notes about\nTopics of your long-term memory; use `memory_search` for the details.\n" + Index,
            MemoryIndexRenderer.Render(Index + "\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n ")]
    public void Render_Empty_IsEmpty(string content)
    {
        Assert.Equal(string.Empty, MemoryIndexRenderer.Render(content));
    }

    [Fact]
    public async Task RenderAsync_LatestNightly_RendersIt()
    {
        this.store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns(Nightly(Index));

        Assert.Equal(MemoryIndexRenderer.Render(Index), await this.Section().RenderAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RenderAsync_NothingStoredMarkerOrEmpty_IsEmpty()
    {
        MemoryIndexVersion?[] versions =
        [
            null,
            new MemoryIndexVersion(5, string.Empty, null, 0, DateTimeOffset.UnixEpoch, MemoryIndexSources.Cleared),
            Nightly(string.Empty),
        ];

        foreach (var version in versions)
        {
            this.store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns(version);

            Assert.Equal(string.Empty, await this.Section().RenderAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task RenderAsync_StorageLocked_DoesNotRead()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);

        Assert.Equal(string.Empty, await this.Section(storage).RenderAsync(CancellationToken.None));
        await this.store.DidNotReceive().GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenderAsync_ReadFails_IsEmpty()
    {
        this.store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<MemoryIndexVersion?>(new InvalidOperationException("locked")));

        Assert.Equal(string.Empty, await this.Section().RenderAsync(CancellationToken.None));
    }
}
