using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Consolidation;
using Cortex.Contained.Agent.Host.Tests.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class MemoryIndexPrunerTests : IAsyncDisposable, IAsyncLifetime
{
    private const string Built = "- Health: gym programme, swimming lessons\n- Food: coffee habits";
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);
    private readonly TempMessageStore temp = new();
    private readonly FakeSource source = new();
    private readonly FakeTimeProvider time = new(Now);

    public MemoryIndexPrunerTests() => this.source.Titles.AddRange([Title("m1", "Gym programme"), Title("m2", "Coffee habits"), Title("m3", "Health tracker")]);

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.temp.DisposeAsync();

    private MessageStore Store => this.temp.Store;

    private static MemoryIndexTitle Title(string id, string title) => new(id, title);

    private MemoryIndexPruner Pruner(IMemoryIndexStore? store = null, Microsoft.Extensions.Logging.ILogger<MemoryIndexPruner>? logger = null) =>
        new(this.source, store ?? this.Store, this.time, logger ?? NullLogger<MemoryIndexPruner>.Instance);

    private Task<bool> SeedAsync(string content = Built, int version = 1, int expected = 0) =>
        this.Store.TryWriteMemoryIndexAsync(new MemoryIndexVersion(version, content, "fp-old", 3, Now.AddDays(-1), MemoryIndexSources.Nightly), expected, CancellationToken.None);

    private Task<MemoryIndexVersion?> LatestAsync() => this.Store.GetLatestMemoryIndexAsync(CancellationToken.None);

    [Fact]
    public async Task Prune_DeletedMemoryWasTheOnlySupportOfAKeyword_RemovesIt_AndKeepsTheOtherLinesByteForByte()
    {
        await this.SeedAsync();

        Assert.True(await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));

        var latest = await this.LatestAsync();
        Assert.Equal(
            new MemoryIndexVersion(2, "- Health: gym programme\n- Food: coffee habits", "fp-old", 3, Now, MemoryIndexSources.Prune),
            latest);
    }

    [Fact]
    public async Task Prune_ARemovedKeywordWithNoGroundedTopicWord_DropsTheWholeLine()
    {
        await this.SeedAsync("- Zzzz topic: swimming lessons, gym programme\n- Food: coffee habits");

        await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None);

        Assert.Equal("- Food: coffee habits", (await this.LatestAsync())!.Content);
    }

    [Fact]
    public async Task Prune_ARemovedKeywordButAGroundedTopicWord_KeepsTheLine()
    {
        await this.SeedAsync("- Gym & fitness: swimming lessons, gym programme");

        await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None);

        Assert.Equal("- Gym & fitness: gym programme", (await this.LatestAsync())!.Content);
    }

    [Fact]
    public void Prune_UngroundedTopicWithAllKeywordsSupported_StaysByteForByte()
    {
        const string content = "- Zzzz topic: gym programme";

        Assert.Equal(content, MemoryIndexPruner.Prune(content, [Title("m1", "Gym programme")]));
    }

    [Fact]
    public void Prune_DropsALineWhoseTopicNameKeepsANumberNoTitleHasAnymore()
    {
        const string content = "- RTX 5090 laptops: shopping, gaming\n- Food: coffee";

        var pruned = MemoryIndexPruner.Prune(content, [Title("m1", "Shopping for gaming"), Title("m2", "Coffee")]);

        Assert.Equal("- Food: coffee", pruned);
    }

    [Fact]
    public void Prune_KeepsDigitsThatACurrentTitleStillHas()
    {
        const string content = "- RTX 5090 laptops: shopping";

        Assert.Equal(content, MemoryIndexPruner.Prune(content, [Title("m1", "RTX 5090 shopping")]));
    }

    [Fact]
    public async Task Prune_NothingLosesSupport_WritesNothing()
    {
        await this.SeedAsync("- Health: gym programme\n- Food: coffee habits");

        Assert.False(await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));

        var latest = await this.LatestAsync();
        Assert.Equal(1, latest!.Version);
        Assert.Equal(MemoryIndexSources.Nightly, latest.Source);
    }

    [Fact]
    public async Task Prune_TitleChangeRemovesSupport_DropsTheKeyword_AndATopicLeftWithNoKeywords()
    {
        await this.SeedAsync();
        this.source.Titles[1] = Title("m2", "Coffee routines");

        await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryEdit, CancellationToken.None);

        Assert.Equal("- Health: gym programme", (await this.LatestAsync())!.Content);
    }

    [Fact]
    public async Task Prune_NothingRemains_StoresAnEmptyVersion_NotAMarker()
    {
        await this.SeedAsync();
        this.source.Titles.Clear();

        await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None);

        var latest = await this.LatestAsync();
        Assert.Equal(2, latest!.Version);
        Assert.Equal(string.Empty, latest.Content);
        Assert.Equal(0, latest.MemoryCount);
        Assert.False(latest.IsMarker);
        Assert.Equal(MemoryIndexSources.Prune, latest.Source);
    }

    [Fact]
    public async Task Prune_NoIndexMarkerOrEmptyVersion_WritesNothing()
    {
        Assert.False(await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));
        Assert.Null(await this.LatestAsync());

        await this.Store.ClearMemoryIndexAsync(MemoryIndexClearReasons.Import, Now, CancellationToken.None);
        Assert.False(await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));
        Assert.Equal(1, (await this.LatestAsync())!.Version);

        await this.Store.TryWriteMemoryIndexAsync(new MemoryIndexVersion(2, string.Empty, "fp", 0, Now, MemoryIndexSources.Nightly), 1, CancellationToken.None);
        Assert.False(await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));
        Assert.Equal(2, (await this.LatestAsync())!.Version);
    }

    [Fact]
    public async Task Prune_VersionConflict_DoesNothing()
    {
        var store = Substitute.For<IMemoryIndexStore>();
        store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>())
            .Returns(new MemoryIndexVersion(1, Built, "fp-old", 3, Now, MemoryIndexSources.Nightly));
        store.TryWriteMemoryIndexAsync(Arg.Any<MemoryIndexVersion>(), 1, Arg.Any<CancellationToken>()).Returns(false);

        Assert.False(await this.Pruner(store).PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));
    }

    [Fact]
    public async Task Prune_StoreFails_ReturnsFalse_AndLogsOnlyTheErrorType()
    {
        var logger = new CapturingLogger<MemoryIndexPruner>();
        var store = Substitute.For<IMemoryIndexStore>();
        store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<MemoryIndexVersion?>(new InvalidOperationException("locked: swimming lessons")));

        Assert.False(await this.Pruner(store, logger).PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));

        var message = Assert.Single(logger.Messages);
        Assert.Contains("InvalidOperationException", message, StringComparison.Ordinal);
        Assert.DoesNotContain("swimming", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prune_SourceFails_ReturnsFalse()
    {
        await this.SeedAsync();
        this.source.Fail = true;

        Assert.False(await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None));
        Assert.Equal(1, (await this.LatestAsync())!.Version);
    }

    [Fact]
    public async Task Prune_WritesAContentFreeEvent_WithSourcePrune()
    {
        await this.SeedAsync("- Zqtopic: zqkeyword, gym programme");
        this.source.Titles.Clear();
        this.source.Titles.Add(Title("m1", "Gym programme"));

        await this.Pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None);

        await using var connection = await this.Store.OpenReaderAsync(CancellationToken.None);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Payload FROM Events WHERE Type = 'memory_index_updated' AND json_extract(Payload, '$.source') = 'prune';";
        var payload = Assert.IsType<string>(await cmd.ExecuteScalarAsync());
        Assert.DoesNotContain("zq", payload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Prune_ConcurrentCalls_AreSerialised()
    {
        await this.SeedAsync();
        this.source.Delay = TimeSpan.FromMilliseconds(60);
        var pruner = this.Pruner();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => pruner.PruneAsync(MemoryIndexClearReasons.MemoryDelete, CancellationToken.None)));

        Assert.Equal(1, this.source.MaxConcurrent);
        Assert.Equal(2, (await this.LatestAsync())!.Version);
    }

    private sealed class FakeSource : IMemoryIndexSource
    {
        private int active;

        public List<MemoryIndexTitle> Titles { get; } = [];

        public bool Fail { get; set; }

        public TimeSpan Delay { get; set; }

        public int MaxConcurrent { get; private set; }

        public async Task<IReadOnlyList<MemoryIndexTitle>> ListTitlesAsync(CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref this.active);
            this.MaxConcurrent = Math.Max(this.MaxConcurrent, now);
            try
            {
                if (this.Delay > TimeSpan.Zero)
                {
                    await Task.Delay(this.Delay, cancellationToken);
                }

                return this.Fail ? throw new IOException("memory.db busy") : [.. this.Titles];
            }
            finally
            {
                Interlocked.Decrement(ref this.active);
            }
        }
    }
}
