using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Tests.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.RichPrompt;

public sealed class RichPromptSnapshotTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 23, 30, 0, TimeSpan.Zero);
    private readonly FakeRichPromptSource source = new();
    private readonly RichPromptGeneration generation = new();
    private readonly RichPromptSnapshot snapshot;

    public RichPromptSnapshotTests()
    {
        this.source.Memories.AddRange([new RichPromptMemory("gym", "Gym plan"), new RichPromptMemory("food", "Coffee habits")]);
        this.source.Skills.Add(new RichPromptSkill("focus", "Turn off notifications."));
        this.snapshot = this.Snapshot(NullLogger<RichPromptSnapshot>.Instance);
    }

    public void Dispose() => this.snapshot.Dispose();

    private RichPromptSnapshot Snapshot(ILogger<RichPromptSnapshot> logger, TimeZoneInfo? zone = null) =>
        new(this.source, this.generation, new FakeTimeProvider(Now), zone ?? TimeZoneInfo.Utc, logger);

    [Fact]
    public async Task GetAsync_BuildsOnce_AndServesTheSameBytesUntilInvalidated()
    {
        var first = await this.snapshot.GetAsync(CancellationToken.None);
        this.source.Memories.Add(new RichPromptMemory("gym", "New PR"));

        var second = await this.snapshot.GetAsync(CancellationToken.None);

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Equal(1, this.source.ListCalls);
        Assert.DoesNotContain("New PR", second!.Titles, StringComparison.Ordinal);
        Assert.Equal((2, 2, 1), (first.Memories, first.Topics, first.SkillCount));
    }

    [Fact]
    public async Task Invalidate_RebuildsOnTheNextCall_SoADeletedTitleLeavesAtOnce()
    {
        await this.snapshot.GetAsync(CancellationToken.None);
        this.source.Memories.RemoveAt(0);
        this.generation.Invalidate(RichPromptRefreshReasons.MemoryDelete);

        var rebuilt = await this.snapshot.GetAsync(CancellationToken.None);

        Assert.DoesNotContain("Gym plan", rebuilt!.Titles, StringComparison.Ordinal);
        Assert.Equal(2, this.source.ListCalls);
    }

    [Fact]
    public async Task InvalidatedDuringTheBuild_TheBuildIsDiscardedAndRedone()
    {
        this.source.OnList = () =>
        {
            if (this.source.ListCalls == 1)
            {
                this.source.Memories.RemoveAt(0);
                this.generation.Invalidate(RichPromptRefreshReasons.MemoryDelete);
            }
        };

        var content = await this.snapshot.GetAsync(CancellationToken.None);

        Assert.DoesNotContain("Gym plan", content!.Titles, StringComparison.Ordinal);
        Assert.Equal(2, this.source.ListCalls);
        Assert.Equal([true, false], this.source.VetRequests);
    }

    [Fact]
    public async Task InvalidatedOnEveryBuild_GivesUpWithNull()
    {
        this.source.OnList = () => this.generation.Invalidate(RichPromptRefreshReasons.MemoryEdit);

        Assert.Null(await this.snapshot.GetAsync(CancellationToken.None));
        Assert.Equal(RichPromptSnapshot.MaxAttempts, this.source.ListCalls);
    }

    [Fact]
    public async Task BuildFails_ReturnsNull_AndTheNextCallTriesAgain()
    {
        this.source.Failure = new IOException("memory.db locked");
        Assert.Null(await this.snapshot.GetAsync(CancellationToken.None));

        this.source.Failure = null;

        Assert.NotNull(await this.snapshot.GetAsync(CancellationToken.None));
        Assert.Equal(2, this.source.ListCalls);
    }

    [Fact]
    public async Task TheTitlesAreDatedWithTheOwnersLocalDate()
    {
        using var local = this.Snapshot(NullLogger<RichPromptSnapshot>.Instance, TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2"));

        var content = await local.GetAsync(CancellationToken.None);

        Assert.Contains("as of 2026-12-08.", content!.Titles, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_CarryCountsSizesAndAHash_NeverTitlesOrSkillText()
    {
        var logger = new CapturingLogger<RichPromptSnapshot>();
        using var logged = this.Snapshot(logger);
        await logged.GetAsync(CancellationToken.None);
        this.source.Failure = new IOException("Gym plan");
        this.generation.Invalidate(RichPromptRefreshReasons.MemoryEdit);
        await logged.GetAsync(CancellationToken.None);

        var everything = string.Join("\n", logger.Messages);

        Assert.Contains("2 memories, 2 topics, 1 skills", everything, StringComparison.Ordinal);
        Assert.Contains("IOException", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("Gym plan", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("Coffee", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("notifications", everything, StringComparison.Ordinal);
    }
}
