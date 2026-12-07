using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Tests.History;

/// <summary>The backfill matcher over hybrid history search.</summary>
public sealed class HistoryMemorySourceMatcherTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly FakeHistoryEmbedder embedder = new(new Dictionary<string, string> { ["train"] = "railway" });
    private readonly HistoryHarness h;
    private readonly HistoryMemorySourceMatcher matcher;

    public HistoryMemorySourceMatcherTests()
    {
        var options = new HistoryOptions { Enabled = true, TimeZone = "UTC" };
        options.Dense.Enabled = true;
        this.h = new HistoryHarness(options, this.embedder);
        this.matcher = new HistoryMemorySourceMatcher(
            new HistoryRecallService(this.h.Store, this.h.Projector, this.h.Gate, this.h.Status, this.h.Monitor, this.embedder, this.h.Time),
            this.embedder);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task FindAsync_MessageBeforeUntil_ReturnsItsUserLine()
    {
        var railway = await this.h.SayAsync("we booked the railway journey to TownB", 0);
        await this.h.SayAsync("coffee with PersonA about the budget", 200);
        await this.IndexAsync();

        var match = await this.matcher.FindAsync("\"railway\" journey booked", HistoryHarness.T0.AddDays(1), CancellationToken.None);

        Assert.NotNull(match);
        Assert.Equal(railway, match.MessageId);
        Assert.True(match.Confidence > 0);
    }

    [Fact]
    public async Task FindAsync_OnlyMessagesAfterUntil_ReturnsNull()
    {
        await this.h.SayAsync("we booked the railway journey to TownB", 600);
        await this.IndexAsync();

        Assert.Null(await this.matcher.FindAsync("railway journey", HistoryHarness.T0.AddMinutes(10), CancellationToken.None));
    }

    [Fact]
    public void ChooseHit_KeywordOnlyTopHitWithStrongSemanticHitElsewhere_NoMatch()
    {
        var hits = new[]
        {
            Hit(HistoryHitSource.Indexed, HistoryMatchKind.Keyword, null, 1),
            Hit(HistoryHitSource.Indexed, HistoryMatchKind.Semantic, 0.95, 2),
        };

        Assert.Null(HistoryMemorySourceMatcher.ChooseHit(hits));
    }

    [Fact]
    public void ChooseHit_TailHitRankedFirst_RejectedForTheIndexedHit()
    {
        var indexed = Hit(HistoryHitSource.Indexed, HistoryMatchKind.Both, 0.8, 2);

        Assert.Same(indexed, HistoryMemorySourceMatcher.ChooseHit([Hit(HistoryHitSource.Unindexed, HistoryMatchKind.Keyword, null, 1), indexed]));
        Assert.Null(HistoryMemorySourceMatcher.ChooseHit([Hit(HistoryHitSource.Unindexed, HistoryMatchKind.Keyword, null, 1)]));
    }

    [Fact]
    public async Task BestLineAsync_SegmentLines_PicksTheMostSimilarNotTheFirstUserLine()
    {
        var lines = new[]
        {
            new HistoryLine(1, "ch", HistoryHarness.T0, HistoryLineLabel.User, "good morning how are you"),
            new HistoryLine(2, "ch", HistoryHarness.T0, HistoryLineLabel.User, "my invented cat Pixel turned three"),
            new HistoryLine(3, "ch", HistoryHarness.T0, HistoryLineLabel.Assistant, "nice"),
        };

        var line = await this.matcher.BestLineAsync("invented cat Pixel is three", lines, CancellationToken.None);

        Assert.Equal(2, line!.MessageId);
    }

    [Fact]
    public async Task FindAsync_Match_ConfidenceIsTheChosenHitsOwnSimilarity()
    {
        await this.h.SayAsync("we booked the railway journey to TownB", 0);
        await this.IndexAsync();

        var match = await this.matcher.FindAsync("railway journey booked", HistoryHarness.T0.AddDays(1), CancellationToken.None);
        var search = await new HistoryRecallService(this.h.Store, this.h.Projector, this.h.Gate, this.h.Status, this.h.Monitor, this.embedder, this.h.Time)
            .SearchAsync(new HistorySearchRequest { Query = "railway journey booked", Mode = HistorySearchMode.Hybrid, Until = HistoryHarness.T0.AddDays(1) }, CancellationToken.None);

        Assert.Equal(search.Hits[0].DenseSimilarity, match!.Confidence);
    }

    private static HistoryHit Hit(HistoryHitSource source, HistoryMatchKind kind, double? similarity, long id) =>
        new("ch", [new HistoryLine(id, "ch", HistoryHarness.T0, HistoryLineLabel.User, "invented")], id, id, HistoryHarness.T0, HistoryHarness.T0, source, 1, false, HistoryCursorPosition.Start, [id])
        {
            MatchedBy = kind,
            DenseSimilarity = similarity,
        };

    private async Task IndexAsync()
    {
        await this.h.Projector.InitializeAsync(CancellationToken.None);
        await this.h.CatchUpAsync();
        this.h.Time.Advance(TimeSpan.FromMinutes(3));
        while ((await this.h.Projector.EmbedPendingAsync(CancellationToken.None)).Published > 0)
        {
        }
    }
}
