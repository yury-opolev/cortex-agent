using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class EvidenceValueCacheTests
{
    private readonly FakeTimeProvider time = new(GroundingTestKit.Now);
    private GroundingOptions options = new();

    private EvidenceValueCache Cache() => new(() => this.options, this.time);

    private static RunProvenance Run(string runId, string kind = AuthorKinds.ScheduledTask, string? authorId = null, string? channel = "discord-dm") =>
        new(runId, kind, authorId, channel, null);

    private static EvidenceValue[] Minutes(params double[] values) => [.. values.Select(v => new EvidenceValue(GroundingValueKind.Duration, v))];

    [Fact]
    public void Snapshot_ReturnsOnlyTheScopedRunNewestFirst()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_1", Minutes(1), failed: false);
        cache.AddResult(Run("run_b"), "ev_2", Minutes(2), failed: false);
        cache.AddResult(Run("run_a"), "ev_3", Minutes(3), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_a"]));

        Assert.Equal(["ev_3", "ev_1"], snapshot.Items.Select(i => i.EvidenceId));
        Assert.False(snapshot.Partial);
    }

    [Fact]
    public void Forget_DropsOnlyTheChannelsRuns_AndALaterCheckOfThemIsPartial()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a", channel: "discord-dm"), "ev_1", Minutes(1), failed: false);
        cache.AddResult(Run("run_b", channel: "webchat-default"), "ev_2", Minutes(2), failed: false);

        cache.Forget("discord-dm");

        Assert.Equal(1, cache.RunCount);
        var forgotten = cache.Snapshot(new GroundingScope(["run_a"]));
        Assert.Empty(forgotten.Items);
        Assert.True(forgotten.Partial);
        Assert.Equal(["ev_2"], cache.Snapshot(new GroundingScope(["run_b"])).Items.Select(i => i.EvidenceId));
    }

    [Fact]
    public void Clear_DropsEveryRun()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_1", Minutes(1), failed: false);
        cache.AddOwner(Run("run_b", channel: null), [new EvidenceValue(GroundingValueKind.Duration, 5)]);

        cache.Clear();

        Assert.Equal(0, cache.RunCount);
        Assert.Empty(cache.Snapshot(new GroundingScope(["run_b"])).Owner);
    }

    [Fact]
    public void Snapshot_FollowupScope_IncludesTheSubagentsRuns()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_sub", AuthorKinds.Subagent, "t_9", channel: null), "ev_sub", Minutes(467), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_main"]) { SubagentTaskId = "t_9" });

        Assert.Equal(["ev_sub"], snapshot.Items.Select(i => i.EvidenceId));
        Assert.False(snapshot.Partial);
    }

    [Fact]
    public void Snapshot_FollowupWithoutSubagentEvidence_IsPartial()
    {
        Assert.True(this.Cache().Snapshot(new GroundingScope(["run_main"]) { SubagentTaskId = "t_9" }).Partial);
    }

    [Fact]
    public void Snapshot_ReplyScope_IncludesTheChannelsRecentRuns()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_old"), "ev_old", Minutes(1), failed: false);
        this.time.Advance(TimeSpan.FromMinutes(150));
        cache.AddResult(Run("run_recent"), "ev_recent", Minutes(2), failed: false);
        cache.AddResult(Run("run_other", channel: "webchat-default"), "ev_other", Minutes(3), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_now"]) { ChannelId = "discord-dm", ChannelSince = this.time.GetUtcNow().AddMinutes(-120) });

        Assert.Equal(["ev_recent"], snapshot.Items.Select(i => i.EvidenceId));
    }

    [Fact]
    public void AddOwner_ValuesAreReturnedForTheRun()
    {
        var cache = this.Cache();
        cache.AddOwner(Run("run_a"), [new EvidenceValue(GroundingValueKind.ClockTime, 420)]);

        Assert.Equal([new EvidenceValue(GroundingValueKind.ClockTime, 420)], cache.Snapshot(new GroundingScope(["run_a"])).Owner);
    }

    [Fact]
    public void AddResult_PerRunTrim_MarksTheRunIncomplete()
    {
        this.options = new GroundingOptions { MaxValuesPerRun = 3 };
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_1", Minutes(1, 2), failed: false);
        cache.AddResult(Run("run_a"), "ev_2", Minutes(3, 4), failed: false);

        Assert.True(cache.Snapshot(new GroundingScope(["run_a"])).Partial);
    }

    [Fact]
    public void AddResult_WithinRunCap_StaysComplete()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_1", Minutes(1, 2), failed: false);

        Assert.False(cache.Snapshot(new GroundingScope(["run_a"])).Partial);
    }
    [Fact]
    public void AddResult_OverRunCap_DropsOldestResults()
    {
        this.options = new GroundingOptions { MaxValuesPerRun = 3 };
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_1", Minutes(1, 2), failed: false);
        cache.AddResult(Run("run_a"), "ev_2", Minutes(3, 4), failed: false);

        Assert.Equal(["ev_2"], cache.Snapshot(new GroundingScope(["run_a"])).Items.Select(i => i.EvidenceId));
    }

    [Fact]
    public void AddResult_OverMaxRuns_EvictsLeastRecentlyUsedAndMarksItPartial()
    {
        this.options = new GroundingOptions { CacheMaxRuns = 2 };
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_a", Minutes(1), failed: false);
        this.time.Advance(TimeSpan.FromSeconds(1));
        cache.AddResult(Run("run_b"), "ev_b", Minutes(2), failed: false);
        this.time.Advance(TimeSpan.FromSeconds(1));
        cache.AddResult(Run("run_c"), "ev_c", Minutes(3), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_a"]));

        Assert.Equal(2, cache.RunCount);
        Assert.Empty(snapshot.Items);
        Assert.True(snapshot.Partial);
    }

    [Fact]
    public void Snapshot_AfterTtl_DropsTheRunAndIsPartial()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_a", Minutes(1), failed: false);
        this.time.Advance(TimeSpan.FromHours(7));

        var snapshot = cache.Snapshot(new GroundingScope(["run_a"]));

        Assert.Empty(snapshot.Items);
        Assert.True(snapshot.Partial);
    }

    [Fact]
    public void AddResult_Failed_MarksTheRunPartial()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_a", [], failed: true);

        Assert.True(cache.Snapshot(new GroundingScope(["run_a"])).Partial);
    }
}
