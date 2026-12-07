using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Evaluation;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayDigestReplayerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private readonly string dir = Path.Combine(Path.GetTempPath(), "replay-digest-" + Guid.NewGuid().ToString("N"));
    private readonly ScriptedLlm llm = new();

    public ReplayDigestReplayerTests()
    {
        this.llm.Complete = _ => new LlmCompletionResult { Success = true, Content = string.Join("\n", DigestMerger.Headings.Select(h => h + "\n- merged")) };
    }

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private ReplayDigestReplayer Replayer(ReplayCostMeter? meter = null, ReplayTransientRetry? retry = null)
    {
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("claude-opus-5.5");
        models.MaxOutputTokens.Returns(4096);
        return new ReplayDigestReplayer(
            new DigestMerger(this.llm, models, TimeZoneInfo.Utc),
            new ReplayRunStore(this.dir, () => EvalProtection.Plaintext),
            meter ?? new ReplayCostMeter(new ReplayOptions(), 100, 0),
            200_000,
            8000,
            retry);
    }

    private static List<LlmMessage> Segment() =>
        [new() { Role = "user", Content = "old question", Timestamp = Now.AddHours(-2) }, new() { Role = "assistant", Content = "old answer", Timestamp = Now.AddHours(-2).AddSeconds(5) }];

    [Fact]
    public async Task MergeAsync_ProviderRejectsTheRequest_IsNotRetried_AndTheRunStops()
    {
        this.llm.Complete = _ => new LlmCompletionResult { Success = false, ErrorMessage = "HTTP 400 prompt is too long: body" };
        var delays = new List<TimeSpan>();
        var retry = new ReplayTransientRetry(3, new ReplayOptions().EffectiveRetryBackoff, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var failure = await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Replayer(retry: retry).MergeAsync("k7", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None));

        Assert.Equal("HTTP 400", failure.StatusLabel);
        Assert.DoesNotContain("body", failure.Message, StringComparison.Ordinal);
        Assert.Single(this.llm.Requests);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task MergeAsync_ProviderFailsOnce_IsRetriedAfterFiveSeconds_AndMerged()
    {
        var failures = 1;
        var merged = this.llm.Complete;
        this.llm.Complete = request => Interlocked.Decrement(ref failures) >= 0 ? new LlmCompletionResult { Success = false, ErrorMessage = "boom" } : merged(request);
        var delays = new List<TimeSpan>();
        var retry = new ReplayTransientRetry(3, new ReplayOptions().EffectiveRetryBackoff, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var digest = await this.Replayer(retry: retry).MergeAsync("k6", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None);

        Assert.Equal(DigestSources.Merge, digest!.Source);
        Assert.Equal(2, this.llm.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
    }

    [Fact]
    public async Task MergeAsync_EmptySegment_ReturnsThePreviousWithoutACall()
    {
        var result = await this.Replayer().MergeAsync("k", null, [], "discord-dm", "discord-dm", Now, null, CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(this.llm.Requests);
    }

    [Fact]
    public async Task MergeAsync_Success_ExtendsCoverageAndIsCachedByKey()
    {
        var digest = await this.Replayer().MergeAsync("s|S1|p0001", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None);
        var again = await this.Replayer().MergeAsync("s|S1|p0001", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None);

        Assert.NotNull(digest);
        Assert.Equal(DigestSources.Merge, digest.Source);
        Assert.Equal(2, digest.MessageCount);
        Assert.Equal(Now.AddHours(-2).AddSeconds(5), digest.CoversThroughTs);
        Assert.Equal(digest.Content, again!.Content);
        Assert.Single(this.llm.Requests);
    }

    [Fact]
    public async Task MergeAsync_InvalidOutput_FallsBackWithAMergeFailedGap()
    {
        this.llm.Complete = _ => new LlmCompletionResult { Success = true, Content = "not a digest" };

        var digest = await this.Replayer().MergeAsync("k2", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None);

        Assert.Equal(DigestSources.Fallback, digest!.Source);
        Assert.Contains(digest.Gaps, g => g.Reason == "merge_failed");

        await this.Replayer().MergeAsync("k2", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None);
        Assert.Single(this.llm.Requests);
    }

    [Fact]
    public async Task MergeAsync_ProviderFailure_StopsTheRunResumably_NothingCached()
    {
        this.llm.Complete = _ => new LlmCompletionResult { Success = false, ErrorMessage = "boom" };
        var failure = await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Replayer().MergeAsync("k3", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None));
        Assert.Contains("llm_error", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", failure.Message, StringComparison.Ordinal);
        Assert.False(new ReplayRunStore(this.dir, () => EvalProtection.Plaintext).Exists(ReplayKinds.Digests, "k3"));

        this.llm.Complete = _ => new LlmCompletionResult { Success = true, Content = string.Join("\n", DigestMerger.Headings.Select(h => h + "\n- merged")) };
        var resumed = await this.Replayer().MergeAsync("k3", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None);

        Assert.Equal(DigestSources.Merge, resumed!.Source);
        Assert.Equal(2, this.llm.Requests.Count);
    }

    [Fact]
    public async Task MergeAsync_BudgetAlreadySpent_ThrowsWithoutCallingOrCaching()
    {
        var meter = new ReplayCostMeter(new ReplayOptions(), budgetUsd: 1, spentSoFar: 1);

        await Assert.ThrowsAsync<ReplayBudgetExceededException>(() => this.Replayer(meter).MergeAsync("k4", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None));

        Assert.Empty(this.llm.Requests);
        Assert.False(new ReplayRunStore(this.dir, () => EvalProtection.Plaintext).Exists(ReplayKinds.Digests, "k4"));
    }

    [Fact]
    public async Task MergeAsync_BudgetSpentByTheMergeCall_ThrowsInsteadOfCachingAFallback()
    {
        var meter = new ReplayCostMeter(new ReplayOptions(), budgetUsd: 1, spentSoFar: 0);
        this.llm.Complete = _ =>
        {
            meter.Add("claude-opus-5.5", new LlmTokenUsage { PromptTokens = 1_000_000 });
            return new LlmCompletionResult { Success = false, ErrorMessage = "budget" };
        };

        await Assert.ThrowsAsync<ReplayBudgetExceededException>(() => this.Replayer(meter).MergeAsync("k5", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None));

        Assert.False(new ReplayRunStore(this.dir, () => EvalProtection.Plaintext).Exists(ReplayKinds.Digests, "k5"));
    }
}
