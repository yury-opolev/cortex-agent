using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class EvidenceCaptureTests
{
    private static readonly RunProvenance Run = new("run_c", AuthorKinds.ScheduledTask, "t_1", "discord-dm", null);
    private readonly EvidenceValueCache cache;
    private readonly EvidenceCapture capture;
    private GroundingOptions options = new();

    public EvidenceCaptureTests()
    {
        var time = new FakeTimeProvider(GroundingTestKit.Now);
        this.cache = new EvidenceValueCache(() => this.options, time);
        this.capture = new EvidenceCapture(this.cache, () => this.options, GroundingTestKit.Paris, time, NullLogger<EvidenceCapture>.Instance);
    }

    [Fact]
    public void CaptureResult_FullBody_IsExtracted()
    {
        this.capture.CaptureResult(Run, "ev_1", "run_command", """{"minutesAsleep":467}""");

        var item = Assert.Single(this.cache.Snapshot(new GroundingScope(["run_c"])).Items);
        Assert.Equal(new EvidenceValue(GroundingValueKind.Duration, 467), Assert.Single(item.Values));
    }

    [Theory]
    [InlineData("send_message")]
    [InlineData("no_reply")]
    public void CaptureResult_EchoTools_AreNotEvidence(string tool)
    {
        this.capture.CaptureResult(Run, "ev_1", tool, "Message sent: 92%");

        Assert.Empty(this.cache.Snapshot(new GroundingScope(["run_c"])).Items);
    }

    [Theory]
    [InlineData("event_get")]
    [InlineData("history_read")]
    [InlineData("history_search")]
    [InlineData("memory_search")]
    [InlineData("memory_get")]
    [InlineData("self_notes_read")]
    [InlineData("todos_read")]
    [InlineData("list_tasks")]
    [InlineData("sub_agent_read")]
    [InlineData("memory_ingest")]
    public void CaptureResult_ToolsThatEchoStoredAgentContent_AreNotEvidence(string tool)
    {
        this.capture.CaptureResult(Run, "ev_1", tool, "grounding: not found in that run's data: \"92%\" (unverified, not necessarily wrong)");

        var snapshot = this.cache.Snapshot(new GroundingScope(["run_c"]));
        Assert.Empty(snapshot.Items);
        var result = GroundingTestKit.Check("score 92%", evidence: []);
        Assert.Equal(1, result.Ungrounded);
    }
    [Fact]
    public void CaptureResult_MoreValuesThanTheCap_MarksTheRunIncomplete()
    {
        var numbers = string.Join(',', Enumerable.Range(1000, 600));
        this.capture.CaptureResult(Run, "ev_1", "run_command", $$"""{"values":[{{numbers}}],"minutesAsleep":467}""");

        Assert.True(this.cache.Snapshot(new GroundingScope(["run_c"])).Partial);
    }

    [Fact]
    public void CaptureResult_BodyCutAtTheCharacterCap_MarksTheRunIncomplete()
    {
        this.options = new GroundingOptions { MaxEvidenceBytes = 50 };

        this.capture.CaptureResult(Run, "ev_1", "run_command", new string('x', 40) + " 467 min " + new string('y', 100));

        Assert.True(this.cache.Snapshot(new GroundingScope(["run_c"])).Partial);
    }

    [Fact]
    public void CaptureResult_LongTextWithoutMatches_IsBoundedAndIncomplete()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        this.capture.CaptureResult(Run, "ev_1", "run_command", new string('a', 600_000));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(this.cache.Snapshot(new GroundingScope(["run_c"])).Partial);
    }

    [Fact]
    public void CaptureResult_ShortCompleteBody_StaysComplete()
    {
        this.capture.CaptureResult(Run, "ev_1", "run_command", """{"minutesAsleep":467}""");

        Assert.False(this.cache.Snapshot(new GroundingScope(["run_c"])).Partial);
    }
    [Fact]
    public void CaptureResult_Disabled_CapturesNothing()
    {
        this.options = new GroundingOptions { Enabled = false };

        this.capture.CaptureResult(Run, "ev_1", "run_command", "467 min");

        Assert.Equal(0, this.cache.RunCount);
    }

    [Fact]
    public void CaptureResult_OutsideARun_CapturesNothing()
    {
        this.capture.CaptureResult(run: null, "ev_1", "run_command", "467 min");

        Assert.Equal(0, this.cache.RunCount);
    }

    [Fact]
    public void CaptureOwner_StoresOwnerValues()
    {
        this.capture.CaptureOwner(Run, "Wake me at 07:00 tomorrow");

        Assert.Contains(new EvidenceValue(GroundingValueKind.ClockTime, 420), this.cache.Snapshot(new GroundingScope(["run_c"])).Owner);
    }

    [Fact]
    public void OwnerStatedText_ScheduledTask_TakesDescriptionAndInstructionsOnly()
    {
        const string text = "[Scheduled Task: t_1]\nDescription: sleep chart at 07:00\nLast run: 2026-11-28 06:00:00 UTC\nExecution count: 12\n\nInstructions:\nSend my sleep summary.";

        Assert.Equal("sleep chart at 07:00\nSend my sleep summary.", OwnerStatedText.For(AgentMessageSource.ScheduledTask, text));
    }

    [Theory]
    [InlineData(AgentMessageSource.User, "at 07:00")]
    [InlineData(AgentMessageSource.SessionTimer, "at 07:00")]
    [InlineData(AgentMessageSource.SubagentCompletion, null)]
    [InlineData(AgentMessageSource.CodingAgentInjection, null)]
    public void OwnerStatedText_BySource(AgentMessageSource source, string? expected)
    {
        Assert.Equal(expected, OwnerStatedText.For(source, "at 07:00"));
    }
}
