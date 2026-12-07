using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class DigestMergerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();

    private DigestMerger Merger()
    {
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("test-model");
        return new DigestMerger(this.llm, models, TimeZoneInfo.Utc);
    }

    private void Answer(string? content, bool success = true) =>
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = success, Content = content });

    private static List<LlmMessage> Segment() =>
    [
        new() { Role = "user", Content = "send the report", Timestamp = T0 },
        new() { Role = "assistant", Content = "sent", Timestamp = T0.AddMinutes(1) },
    ];

    private Task<DigestMergeResult> MergeAsync(ConversationDigest? previous = null, int maxChars = 8000) =>
        this.Merger().MergeAsync(previous, Segment(), "conv-1", 128_000, maxChars, T0.AddHours(1), CancellationToken.None);

    [Fact]
    public async Task MergeAsync_ConfiguredTimeout_IsMeasuredOnTheGivenClock()
    {
        var time = new FakeTimeProvider(T0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => HangAsync(started, call.Arg<CancellationToken>()));
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("test-model");
        var merger = new DigestMerger(this.llm, models, TimeZoneInfo.Utc, TimeSpan.FromMinutes(5), time);

        var merge = merger.MergeAsync(null, Segment(), "conv-1", 128_000, 8000, T0, CancellationToken.None);
        await started.Task;
        time.Advance(DigestMerger.MergeTimeout);

        Assert.False(merge.IsCompleted);

        time.Advance(TimeSpan.FromMinutes(3));
        var result = await merge;

        Assert.Equal("timeout", result.FailureReason);
    }

    private static async Task<LlmCompletionResult> HangAsync(TaskCompletionSource started, CancellationToken cancellationToken)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new LlmCompletionResult { Success = false };
    }

    [Fact]
    public async Task MergeAsync_ValidOutput_ReturnsTheTrimmedDigest()
    {
        this.Answer("\n" + DigestTestContent.Valid + "\n");

        var result = await this.MergeAsync();

        Assert.True(result.Success);
        Assert.Equal(DigestTestContent.Valid, result.Content);
        Assert.Empty(result.Gaps);
    }

    [Fact]
    public async Task MergeAsync_SendsPreviousDigestAndSegmentWithTheDefaultModel()
    {
        this.Answer(DigestTestContent.Valid);

        await this.MergeAsync(DigestTestContent.Digest(content: "OLD DIGEST"));

        await this.llm.Received(1).CompleteAsync(
            Arg.Is<LlmCompletionRequest>(r =>
                r.Model == "test-model"
                && r.Messages[0].Role == "system"
                && r.Messages[0].Content!.Contains("## Completed actions", StringComparison.Ordinal)
                && r.Messages[1].Content!.StartsWith("<previous_digest>\nOLD DIGEST\n</previous_digest>\n<segment from=\"2026-11-29 08:00\" to=\"2026-11-29 08:01\">\n", StringComparison.Ordinal)
                && r.Messages[1].Content!.Contains("[USER] send the report", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("## Instructions and preferences\nonly one heading")]
    [InlineData("")]
    public async Task MergeAsync_MissingHeadingsOrEmpty_FailsAsInvalidOrError(string content)
    {
        this.Answer(content);

        var result = await this.MergeAsync();

        Assert.False(result.Success);
    }

    [Fact]
    public async Task MergeAsync_OverOneAndAHalfTimesTheCap_IsInvalid()
    {
        this.Answer(DigestTestContent.Valid + new string('x', 2000));

        var result = await this.MergeAsync(maxChars: 1000);

        Assert.False(result.Success);
        Assert.Equal("invalid_output", result.FailureReason);
    }

    [Fact]
    public async Task MergeAsync_Unsuccessful_IsAnLlmError()
    {
        this.Answer(null, success: false);

        Assert.Equal("llm_error", (await this.MergeAsync()).FailureReason);
    }

    [Fact]
    public async Task MergeAsync_Throws_IsAnLlmError()
    {
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<LlmCompletionResult>(new HttpRequestException("down")));

        Assert.Equal("llm_error", (await this.MergeAsync()).FailureReason);
    }

    [Fact]
    public void BuildTranscript_ToolResult_CarriesItsEvidenceAndIsTruncated()
    {
        var (text, cut) = DigestMerger.BuildTranscript(
            [new LlmMessage { Role = "tool", ToolCallId = "c", Content = new string('r', 600), EvidenceId = "ev_9", Timestamp = T0 }],
            maxChars: 10_000,
            TimeZoneInfo.Utc);

        Assert.StartsWith("2026-11-29 08:00 [TOOL RESULT ev_9] ", text, StringComparison.Ordinal);
        Assert.EndsWith("... [truncated]", text, StringComparison.Ordinal);
        Assert.Null(cut);
    }

    [Fact]
    public void BuildTranscript_OverTheCap_DropsTheOldestMessagesAndReportsThem()
    {
        List<LlmMessage> segment =
        [
            new() { Role = "user", Content = new string('a', 100), Timestamp = T0 },
            new() { Role = "user", Content = new string('b', 100), Timestamp = T0.AddMinutes(1) },
            new() { Role = "user", Content = "last", Timestamp = T0.AddMinutes(2) },
        ];

        var (text, cut) = DigestMerger.BuildTranscript(segment, maxChars: 60, TimeZoneInfo.Utc);

        Assert.Equal("2026-11-29 08:02 [USER] last", text);
        Assert.Equal(2, cut!.Count);
    }

    // ── Rewrite (nightly consolidation) ────────────────────────────────

    [Fact]
    public async Task RewriteAsync_ValidOutputKeepingEvidenceIds_Succeeds()
    {
        this.Answer(DigestTestContent.Valid);

        var result = await this.Merger().RewriteAsync(DigestTestContent.Digest(), 8000, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(DigestTestContent.Valid, result.Content);
        await this.llm.Received(1).CompleteAsync(
            Arg.Is<LlmCompletionRequest>(r =>
                r.Model == "test-model"
                && r.Messages[0].Content!.Contains("Rewrite the digest", StringComparison.Ordinal)
                && r.Messages[1].Content == "<digest>\n" + DigestTestContent.Valid + "\n</digest>"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RewriteAsync_DroppingAnEvidenceId_IsInvalid()
    {
        this.Answer(DigestTestContent.Valid.Replace(" (ev_abc)", string.Empty, StringComparison.Ordinal));

        var result = await this.Merger().RewriteAsync(DigestTestContent.Digest(), 8000, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("invalid_output", result.FailureReason);
    }

    [Fact]
    public async Task RewriteAsync_ProviderFailure_IsAnLlmError()
    {
        this.Answer(null, success: false);

        var result = await this.Merger().RewriteAsync(DigestTestContent.Digest(), 8000, CancellationToken.None);

        Assert.Equal("llm_error", result.FailureReason);
    }
}
