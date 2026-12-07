using Cortex.Contained.Agent.Host.Evaluation;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Hub;
using static Cortex.Contained.Agent.Host.Tests.Evaluation.Replay.ReplayFixtures;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayWorkingMemoryTimelineTests : IDisposable
{
    private static readonly IReadOnlyList<string> Private = new ReplayOptions().EffectivePrivateChannels;
    private static readonly ReplayWorkingMemoryProfile Profile = new(7, false, 12, 20_000);
    private readonly string dir = Path.Combine(Path.GetTempPath(), "replay-wm-" + Guid.NewGuid().ToString("N"));
    private readonly IReplayWorkingMemory memory = Substitute.For<IReplayWorkingMemory>();

    public ReplayWorkingMemoryTimelineTests()
    {
        this.memory.ApplyAsync(Arg.Any<ReplayWorkingMemoryState>(), Arg.Any<IReadOnlyList<ReplayExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<ReplayWorkingMemoryProfile>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.ArgAt<ReplayWorkingMemoryState>(0) with
            {
                Version = call.ArgAt<ReplayWorkingMemoryState>(0).Version + 1,
                UpdatedAt = call.ArgAt<DateTimeOffset>(2),
            }));
    }

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private ReplayWorkingMemoryTimeline Timeline() =>
        new(this.memory, new ReplayRunStore(this.dir, () => EvalProtection.Plaintext), TimeSpan.FromSeconds(5));

    // Three turns far apart: three batches. The second update fails with `reason` the first time it is attempted.
    private static IReadOnlyList<ReplayExchange> ThreeTurns() =>
        ReplayExchangeBuilder.Build(
            [
                Owner(1, "discord-dm", T0.AddMinutes(-30), "a"), Emma(2, "discord-dm", T0.AddMinutes(-30).AddSeconds(1), "b"),
                Owner(3, "discord-dm", T0.AddMinutes(-20), "c"), Emma(4, "discord-dm", T0.AddMinutes(-20).AddSeconds(1), "d"),
                Owner(5, "discord-dm", T0.AddMinutes(-10), "e"), Emma(6, "discord-dm", T0.AddMinutes(-10).AddSeconds(1), "f"),
            ],
            Private);

    private void SecondCallFails(string reason)
    {
        var calls = 0;
        this.memory.ApplyAsync(Arg.Any<ReplayWorkingMemoryState>(), Arg.Any<IReadOnlyList<ReplayExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<ReplayWorkingMemoryProfile>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var previous = call.ArgAt<ReplayWorkingMemoryState>(0);
                return Task.FromResult(++calls == 2
                    ? previous with { LastFailure = reason }
                    : new ReplayWorkingMemoryState(previous.Version + 1, call.ArgAt<DateTimeOffset>(2), previous.Threads));
            });
    }

    private List<IReadOnlyList<ReplayExchange>> Calls() =>
        [.. this.memory.ReceivedCalls().Select(c => (IReadOnlyList<ReplayExchange>)c.GetArguments()[1]!)];

    [Fact]
    public void Build_GuildIsExcluded_ProactiveIsItsOwnExchange_RepliesJoinTheirTurn()
    {
        var exchanges = ReplayExchangeBuilder.Build(
            [
                Emma(1, "discord-dm", T0, "reminder", category: MessageCategory.Proactive),
                Owner(2, "discord-dm", T0.AddMinutes(1), "thanks"),
                Emma(3, "discord-dm", T0.AddMinutes(1).AddSeconds(4), "welcome"),
                Owner(4, "discord-guild", T0.AddMinutes(2), "hello all"),
            ],
            Private);

        Assert.Equal(2, exchanges.Count);
        Assert.Null(exchanges[0].Owner);
        Assert.Equal(["msg:2", "msg:3"], exchanges[1].Refs);
        Assert.Equal(T0.AddMinutes(1).AddSeconds(4), exchanges[1].CompletedAt);
    }

    [Fact]
    public void Build_ProactiveAfterAnOwnerTurn_IsItsOwnExchangeAndDoesNotMoveTheTurnsCompletion()
    {
        var exchanges = ReplayExchangeBuilder.Build(
            [
                Owner(1, "discord-dm", T0, "hi"),
                Emma(2, "discord-dm", T0.AddSeconds(3), "hello"),
                Emma(3, "discord-dm", T0.AddHours(3), "reminder", category: MessageCategory.Proactive),
            ],
            Private);

        Assert.Equal(2, exchanges.Count);
        Assert.Equal(T0.AddSeconds(3), exchanges[0].CompletedAt);
        Assert.Equal(["msg:1", "msg:2"], exchanges[0].Refs);
        Assert.Null(exchanges[1].Owner);
        Assert.Equal(T0.AddHours(3), exchanges[1].CompletedAt);
    }

    [Fact]
    public async Task StateAtAsync_TurnCompletedLessThanTheLagBefore_IsNotYetVisible()
    {
        var exchanges = ReplayExchangeBuilder.Build([Owner(1, "discord-dm", T0.AddSeconds(-3), "a"), Emma(2, "discord-dm", T0, "b")], Private);
        var timeline = this.Timeline();

        var early = await timeline.StateAtAsync("s|S1", exchanges, T0.AddSeconds(4), Profile, CancellationToken.None);
        Assert.Equal(0, early.Version);
        Assert.Empty(this.Calls());

        var late = await timeline.StateAtAsync("s|S1", exchanges, T0.AddSeconds(5), Profile, CancellationToken.None);
        Assert.Equal(1, late.Version);
        Assert.Single(this.Calls());
    }

    [Fact]
    public async Task StateAtAsync_OtherPrivateChannels_AreInputInTimeOrder()
    {
        var exchanges = ReplayExchangeBuilder.Build(
            [Owner(1, "discord-dm", T0.AddMinutes(-60), "gpu?"), Emma(2, "discord-dm", T0.AddMinutes(-60).AddSeconds(3), "rtx"), Owner(3, "discord-voice-default", T0.AddMinutes(-30), "gym"), Emma(4, "discord-voice-default", T0.AddMinutes(-30).AddSeconds(3), "go")],
            Private);

        await this.Timeline().StateAtAsync("s|S1", exchanges, T0, Profile, CancellationToken.None);

        var calls = this.Calls();
        Assert.Equal(["discord-dm", "discord-voice"], calls.Select(c => c.Single().ChannelId));
    }

    [Fact]
    public async Task StateAtAsync_TurnsFinishedWhileAnUpdateRuns_AreCoalescedIntoTheNextUpdate()
    {
        var exchanges = ReplayExchangeBuilder.Build(
            [
                Owner(1, "discord-dm", T0.AddMinutes(-1).AddSeconds(-1), "a"), Emma(2, "discord-dm", T0.AddMinutes(-1), "b"),
                Owner(3, "discord-voice-default", T0.AddMinutes(-1).AddSeconds(1), "c"), Emma(4, "discord-voice-default", T0.AddMinutes(-1).AddSeconds(2), "d"),
                Owner(5, "discord-dm", T0.AddMinutes(-1).AddSeconds(3), "e"), Emma(6, "discord-dm", T0.AddMinutes(-1).AddSeconds(4), "f"),
            ],
            Private);

        await this.Timeline().StateAtAsync("s|S1", exchanges, T0, Profile, CancellationToken.None);

        var calls = this.Calls();
        Assert.Equal([1, 2], calls.Select(c => c.Count));
        Assert.Equal(["discord-dm"], calls[0].Select(e => e.ChannelId));
    }

    [Fact]
    public async Task StateAtAsync_APointWhileAnUpdateStillRuns_DoesNotSeeIt_AndTheNextTurnWaitsForIt()
    {
        var exchanges = ReplayExchangeBuilder.Build(
            [Owner(1, "discord-dm", T0.AddSeconds(-1), "a"), Emma(2, "discord-dm", T0, "b"), Owner(3, "discord-dm", T0.AddSeconds(1), "c"), Emma(4, "discord-dm", T0.AddMilliseconds(2500), "d")],
            Private);

        var state = await this.Timeline().StateAtAsync("s|S1", exchanges, T0.AddMilliseconds(7500), Profile, CancellationToken.None);

        Assert.Equal(1, state.Version);
        Assert.Equal(["msg:1", "msg:2"], Assert.Single(this.Calls()).Single().Refs);
    }

    [Fact]
    public async Task StateAtAsync_BatchesDoNotDependOnWhichPointsAreAsked()
    {
        var exchanges = ReplayExchangeBuilder.Build(
            [
                Owner(1, "discord-dm", T0.AddMinutes(-9), "a"), Emma(2, "discord-dm", T0.AddMinutes(-9).AddSeconds(1), "b"),
                Owner(3, "discord-voice-default", T0.AddMinutes(-9).AddSeconds(2), "c"), Emma(4, "discord-voice-default", T0.AddMinutes(-9).AddSeconds(3), "d"),
                Owner(5, "discord-dm", T0.AddMinutes(-5), "e"), Emma(6, "discord-dm", T0.AddMinutes(-5).AddSeconds(1), "f"),
            ],
            Private);
        List<string[]> Batches() => [.. this.Calls().Select(c => c.SelectMany(e => e.Refs).ToArray())];

        var denseTimeline = this.Timeline();
        foreach (var at in new[] { T0.AddMinutes(-9).AddSeconds(2), T0.AddMinutes(-9).AddSeconds(4), T0.AddMinutes(-9).AddSeconds(30), T0.AddMinutes(-4) })
        {
            await denseTimeline.StateAtAsync("s|dense", exchanges, at, Profile, CancellationToken.None);
        }

        var dense = Batches();
        this.memory.ClearReceivedCalls();
        await this.Timeline().StateAtAsync("s|sparse", exchanges, T0, Profile, CancellationToken.None);

        Assert.Equal(dense, Batches());
        Assert.Equal(3, dense.Count);
    }

    [Fact]
    public async Task StateAtAsync_AnotherTimelineOverTheSameStore_UsesTheCache()
    {
        var exchanges = ReplayExchangeBuilder.Build([Owner(1, "discord-dm", T0.AddMinutes(-5), "a"), Emma(2, "discord-dm", T0.AddMinutes(-5).AddSeconds(2), "b")], Private);
        await this.Timeline().StateAtAsync("s|S2", exchanges, T0, Profile, CancellationToken.None);
        this.memory.ClearReceivedCalls();

        var state = await this.Timeline().StateAtAsync("s|S2", exchanges, T0, Profile, CancellationToken.None);

        Assert.Equal(1, state.Version);
        Assert.Empty(this.Calls());
    }

    [Theory]
    [InlineData("invalid_output")]
    [InlineData("runaway")]
    public async Task StateAtAsync_ARejectedUpdate_IsCached_ButItsTurnsCarryIntoTheNextUpdate(string reason)
    {
        var exchanges = ThreeTurns();
        this.SecondCallFails(reason);

        var state = await this.Timeline().StateAtAsync("s|S1", exchanges, T0, Profile, CancellationToken.None);

        var calls = this.Calls();
        Assert.Equal(3, calls.Count);
        Assert.Equal([["msg:1", "msg:2"], ["msg:3", "msg:4"], ["msg:3", "msg:4", "msg:5", "msg:6"]], calls.Select(c => c.SelectMany(e => e.Refs).ToArray()).ToArray());
        Assert.Equal((2, null), (state.Version, state.LastFailure));

        this.memory.ClearReceivedCalls();
        await this.Timeline().StateAtAsync("s|S1", exchanges, T0, Profile, CancellationToken.None);
        Assert.Empty(this.Calls());
    }

    [Fact]
    public async Task StateAtAsync_UpdateRejectedByTheProvider_IsNotRetried_AndTheRunStops()
    {
        this.memory.ApplyAsync(Arg.Any<ReplayWorkingMemoryState>(), Arg.Any<IReadOnlyList<ReplayExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<ReplayWorkingMemoryProfile>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.ArgAt<ReplayWorkingMemoryState>(0) with { LastFailure = "llm_error", FailureStatus = "HTTP 400" }));
        var delays = new List<TimeSpan>();
        var retry = new ReplayTransientRetry(3, new ReplayOptions().EffectiveRetryBackoff, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });
        var timeline = new ReplayWorkingMemoryTimeline(this.memory, new ReplayRunStore(this.dir, () => EvalProtection.Plaintext), TimeSpan.FromSeconds(5), retry);

        var failure = await Assert.ThrowsAsync<ReplayTransientFailureException>(() => timeline.StateAtAsync("s|S1", ThreeTurns(), T0, Profile, CancellationToken.None));

        Assert.Equal("HTTP 400", failure.StatusLabel);
        Assert.Single(this.Calls());
        Assert.Empty(delays);
    }

    [Fact]
    public async Task StateAtAsync_UpdateTimesOutOnce_IsRetried_AndTheRunGoesOn()
    {
        this.SecondCallFails("timeout");
        var delays = new List<TimeSpan>();
        var retry = new ReplayTransientRetry(3, new ReplayOptions().EffectiveRetryBackoff, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });
        var timeline = new ReplayWorkingMemoryTimeline(this.memory, new ReplayRunStore(this.dir, () => EvalProtection.Plaintext), TimeSpan.FromSeconds(5), retry);

        var state = await timeline.StateAtAsync("s|S1", ThreeTurns(), T0, Profile, CancellationToken.None);

        Assert.Equal(3, state.Version);
        Assert.Equal(4, this.Calls().Count);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
    }

    [Theory]
    [InlineData("llm_error")]
    [InlineData("timeout")]
    public async Task StateAtAsync_ATransientFailure_StopsResumably_NothingCached_ResumeRetriesThatUpdate(string reason)
    {
        var exchanges = ThreeTurns();
        this.SecondCallFails(reason);

        await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Timeline().StateAtAsync("s|S1", exchanges, T0, Profile, CancellationToken.None));

        Assert.Equal(2, this.Calls().Count);
        this.memory.ClearReceivedCalls();
        var resumed = await this.Timeline().StateAtAsync("s|S1", exchanges, T0, Profile, CancellationToken.None);

        var calls = this.Calls();
        Assert.Equal([["msg:3", "msg:4"], ["msg:5", "msg:6"]], calls.Select(c => c.SelectMany(e => e.Refs).ToArray()).ToArray());
        Assert.Equal(3, resumed.Version);
    }
}