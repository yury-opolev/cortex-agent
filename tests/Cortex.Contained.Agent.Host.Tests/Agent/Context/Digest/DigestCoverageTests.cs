using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class DigestCoverageTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = T0.AddHours(3);

    private static List<LlmMessage> Segment() =>
    [
        new() { Role = "user", Content = "a", Timestamp = T0 },
        new() { Role = "assistant", ToolCalls = [new LlmToolCall { Id = "c", Name = "t", Arguments = "{}" }], Timestamp = T0.AddMinutes(1) },
        new() { Role = "tool", ToolCallId = "c", Content = "r", EvidenceId = "ev_1", Timestamp = T0.AddMinutes(1) },
        new() { Role = "assistant", Content = "b", Timestamp = T0.AddMinutes(2) },
    ];

    [Fact]
    public void Extend_FirstDigest_CoversTheSegment()
    {
        var digest = DigestCoverage.Extend(null, Segment(), "content", [], DigestSources.Merge, "conv-1", "conv-1", Now);

        Assert.Equal(1, digest.Version);
        Assert.Equal(T0, digest.CoversFromTs);
        Assert.Equal(T0.AddMinutes(2), digest.CoversThroughTs);
        Assert.Equal(4, digest.MessageCount);
        Assert.Equal("ev_1", digest.FirstEvidenceId);
        Assert.Equal("ev_1", digest.LastEvidenceId);
        Assert.Equal(Now, digest.UpdatedAt);
        Assert.Equal(DigestSources.Merge, digest.Source);
    }

    [Fact]
    public void Extend_PreviousDigest_KeepsItsStartAndAccumulates()
    {
        var previous = DigestTestContent.Digest(from: T0.AddDays(-1), through: T0.AddMinutes(-5)) with
        {
            FirstEvidenceId = "ev_0",
            Gaps = [new DigestGap(null, T0.AddDays(-1), 2, "merge_failed")],
        };
        var gap = new DigestGap(T0, T0.AddMinutes(2), 4, "merge_failed");

        var digest = DigestCoverage.Extend(previous, Segment(), previous.Content, [gap], DigestSources.Fallback, "conv-1", "conv-1", Now);

        Assert.Equal(2, digest.Version);
        Assert.Equal(T0.AddDays(-1), digest.CoversFromTs);
        Assert.Equal(T0.AddMinutes(2), digest.CoversThroughTs);
        Assert.Equal(8, digest.MessageCount);
        Assert.Equal("ev_0", digest.FirstEvidenceId);
        Assert.Equal("ev_1", digest.LastEvidenceId);
        Assert.Equal(2, digest.Gaps.Count);
    }

    [Fact]
    public void GapFor_UndatedMessages_UsesNowAsTheEnd()
    {
        var gap = DigestCoverage.GapFor([new LlmMessage { Role = "user", Content = "x", Timestamp = default }], "segment_truncated", Now);

        Assert.Null(gap.From);
        Assert.Equal(Now, gap.To);
        Assert.Equal(1, gap.Count);
    }
}
