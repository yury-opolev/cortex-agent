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

    private ReplayDigestReplayer Replayer()
    {
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("claude-opus-5.5");
        models.MaxOutputTokens.Returns(4096);
        return new ReplayDigestReplayer(new DigestMerger(this.llm, models, TimeZoneInfo.Utc), new ReplayRunStore(this.dir, () => EvalProtection.Plaintext), 200_000, 8000);
    }

    private static List<LlmMessage> Segment() =>
        [new() { Role = "user", Content = "old question", Timestamp = Now.AddHours(-2) }, new() { Role = "assistant", Content = "old answer", Timestamp = Now.AddHours(-2).AddSeconds(5) }];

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
    }
}
