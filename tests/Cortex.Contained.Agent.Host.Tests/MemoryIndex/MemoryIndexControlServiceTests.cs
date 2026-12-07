using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class MemoryIndexControlServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    private readonly IMemoryIndexStore store = Substitute.For<IMemoryIndexStore>();
    private readonly IStorageState storage = Substitute.For<IStorageState>();

    public MemoryIndexControlServiceTests() => this.storage.CanServeWithoutWaiting.Returns(true);

    private MemoryIndexControlService Service(ILogger<MemoryIndexControlService>? logger = null) =>
        new(this.store, new FakeTimeProvider(Now), logger ?? NullLogger<MemoryIndexControlService>.Instance, this.storage);

    [Fact]
    public async Task Clear_InvalidatesTheRichPrompt_EvenWhenTheStoreFails()
    {
        var generation = new RichPromptGeneration();
        var service = new MemoryIndexControlService(this.store, new FakeTimeProvider(Now), NullLogger<MemoryIndexControlService>.Instance, this.storage, generation);
        this.store.ClearMemoryIndexAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new IOException("locked")));

        Assert.Equal(0, await service.ClearAsync(MemoryIndexClearReasons.MemoryReset, CancellationToken.None));

        Assert.Equal(1, generation.Current);
    }

    [Fact]
    public async Task Get_LatestNightly_MapsTheView()
    {
        this.store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>())
            .Returns(new MemoryIndexVersion(4, "- Food: coffee habits", "fp", 12, Now, MemoryIndexSources.Nightly));

        var view = await this.Service().GetAsync(CancellationToken.None);

        Assert.True(view.Available);
        Assert.Equal(4, view.Version);
        Assert.Equal("- Food: coffee habits", view.Content);
        Assert.Equal(12, view.MemoryCount);
        Assert.Equal(Now, view.BuiltAt);
    }

    [Fact]
    public async Task Get_EmptyNightlyVersion_IsAnEmptyView_NotABuiltOne()
    {
        this.store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>())
            .Returns(new MemoryIndexVersion(7, string.Empty, "fp", 0, Now, MemoryIndexSources.Nightly));

        var view = await this.Service().GetAsync(CancellationToken.None);

        Assert.True(view.Available);
        Assert.Equal(0, view.Version);
        Assert.Equal(string.Empty, view.Content);
        Assert.Equal(0, view.MemoryCount);
        Assert.Null(view.BuiltAt);
    }

    [Fact]
    public async Task Get_NothingStoredOrMarker_IsAnEmptyView()
    {
        MemoryIndexVersion?[] versions = [null, new MemoryIndexVersion(6, string.Empty, null, 0, Now, MemoryIndexSources.Cleared)];

        foreach (var version in versions)
        {
            this.store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns(version);

            var view = await this.Service().GetAsync(CancellationToken.None);

            Assert.True(view.Available);
            Assert.Equal(0, view.Version);
            Assert.Equal(string.Empty, view.Content);
            Assert.Equal(0, view.MemoryCount);
            Assert.Null(view.BuiltAt);
        }
    }

    [Fact]
    public async Task Get_StorageLocked_IsUnavailable_WithoutReading()
    {
        this.storage.CanServeWithoutWaiting.Returns(false);

        var view = await this.Service().GetAsync(CancellationToken.None);

        Assert.False(view.Available);
        await this.store.DidNotReceive().GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Clear_PassesTheReasonAndTheTime()
    {
        this.store.ClearMemoryIndexAsync(MemoryIndexClearReasons.Import, Now, Arg.Any<CancellationToken>()).Returns(2);

        Assert.Equal(2, await this.Service().ClearAsync(MemoryIndexClearReasons.Import, CancellationToken.None));
    }

    [Fact]
    public async Task Clear_StoreFails_ReturnsZero_AndLogsOnlyTheErrorType()
    {
        var logger = new CapturingLogger<MemoryIndexControlService>();
        this.store.ClearMemoryIndexAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new InvalidOperationException("disk full at /app/state")));

        Assert.Equal(0, await this.Service(logger).ClearAsync(MemoryIndexClearReasons.MemoryReset, CancellationToken.None));

        var message = Assert.Single(logger.Messages);
        Assert.Contains("InvalidOperationException", message, StringComparison.Ordinal);
        Assert.Contains("memory_reset", message, StringComparison.Ordinal);
        Assert.DoesNotContain("disk full", message, StringComparison.Ordinal);
    }
}
