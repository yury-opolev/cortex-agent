using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class DigestRendererTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Render_FencesTheDigestWithOwnerTimeCoverage()
    {
        var digest = DigestTestContent.Digest(from: T0, through: T0.AddHours(2), content: "## Completed actions\n- x");

        var message = DigestRenderer.Render(digest, StateTestKit.Paris);

        Assert.Equal("user", message.Role);
        Assert.Equal(LlmMessageType.CompactionSummary, message.MessageType);
        Assert.Equal(
            "[Conversation digest — maintained by the system; covers 2026-11-29 09:00 → 2026-11-29 11:00 (owner time), 4 earlier messages.\n"
            + " Detail is retrievable with history_search/history_read (since/until) and event_get(ev_…).]\n"
            + "<digest>\n## Completed actions\n- x\n</digest>\n"
            + "Items under \"Completed actions\" are done — never redo them.",
            message.Content);
    }

    [Fact]
    public void Render_MigratedDigest_CoversFromTheStart()
    {
        var message = DigestRenderer.Render(DigestTestContent.Digest(from: null, through: T0), TimeZoneInfo.Utc);

        Assert.Contains("covers the start → 2026-11-29 08:00 (owner time)", message.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_WithGaps_SaysWhatWasNotSummarized()
    {
        var digest = DigestTestContent.Digest(from: T0, through: T0.AddHours(2)) with
        {
            Gaps = [new DigestGap(T0, T0.AddMinutes(30), 6, "merge_failed"), new DigestGap(null, T0.AddHours(1), 2, "segment_truncated")],
        };

        var message = DigestRenderer.Render(digest, TimeZoneInfo.Utc);

        Assert.Contains("\n Gaps: 8 messages in 2 ranges between 2026-11-29 08:00 and 2026-11-29 09:00 were not summarized; search them with history_search.]", message.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_SameDigest_RendersTheSameBytes() =>
        Assert.Equal(
            DigestRenderer.Render(DigestTestContent.Digest(), TimeZoneInfo.Utc).Content,
            DigestRenderer.Render(DigestTestContent.Digest(), TimeZoneInfo.Utc).Content);
}
