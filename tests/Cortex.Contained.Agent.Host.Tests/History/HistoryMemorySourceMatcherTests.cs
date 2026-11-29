using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Tests.History;

/// <summary>The backfill matcher over hybrid history search.</summary>
public sealed class HistoryMemorySourceMatcherTests : IAsyncDisposable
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
            new HistoryRecallService(this.h.Store, this.h.Projector, this.h.Gate, this.h.Status, this.h.Monitor, this.embedder, this.h.Time));
    }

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
