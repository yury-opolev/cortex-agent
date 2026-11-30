using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class DeliveryGroundingTests
{
    private const string Fitbit = """{"startTime":"2026-11-29T23:10:00.000","minutesAsleep":467}""";
    private static readonly RunProvenance TaskRun = new("run_t", AuthorKinds.ScheduledTask, "t_1", "discord-dm", "scheduled task t_1");
    private readonly EvidenceValueCache cache;
    private readonly DeliveryGrounding grounding;
    private GroundingOptions options = new();

    public DeliveryGroundingTests()
    {
        var time = new FakeTimeProvider(GroundingTestKit.Now);
        this.cache = new EvidenceValueCache(() => this.options, time);
        var checker = new GroundingChecker(this.cache, () => this.options, GroundingTestKit.Paris, NullLogger<GroundingChecker>.Instance);
        this.grounding = new DeliveryGrounding(checker, () => this.options, time, NullLogger<DeliveryGrounding>.Instance);
        this.cache.AddResult(TaskRun, "ev_fit", GroundingTestKit.Evidence(Fitbit), failed: false);
    }

    private static OutboundRequest Request(OutboundKind kind, string text = "You slept 7h47m, asleep 23:10, score 92%") => new()
    {
        Kind = kind,
        ChannelId = "discord-dm",
        IdempotencyKey = "k",
        Text = text,
    };

    [Fact]
    public void Compute_ProactiveInRun_LabelsAgainstTheRun()
    {
        GroundingResult? result;
        using (RunScope.Begin(TaskRun))
        {
            result = this.grounding.Compute(Request(OutboundKind.Proactive));
        }

        Assert.NotNull(result);
        Assert.Equal((2, 1), (result.Grounded, result.Ungrounded));
        Assert.All(result.Spans.Where(s => s.Status == GroundingStatus.Grounded), s => Assert.Equal("ev_fit", s.EvidenceId));
    }

    [Fact]
    public void Compute_ChecksThePersistedText()
    {
        GroundingResult? result;
        using (RunScope.Begin(TaskRun))
        {
            result = this.grounding.Compute(Request(OutboundKind.Proactive) with { Text = "x", PersistText = "7h47m [image: chart.png]" });
        }

        Assert.Equal(GroundingResult.ShaOf("7h47m [image: chart.png]"), result!.TextSha);
    }

    [Theory]
    [InlineData(OutboundKind.Reply)]
    [InlineData(OutboundKind.Segment)]
    [InlineData(OutboundKind.Notice)]
    [InlineData(OutboundKind.TaskRecord)]
    public void Compute_NonProactiveKinds_AreNotLabelledByDefault(OutboundKind kind)
    {
        using (RunScope.Begin(TaskRun))
        {
            Assert.Null(this.grounding.Compute(Request(kind)));
        }
    }

    [Fact]
    public void Compute_RepliesFlag_LabelsReplies()
    {
        this.options = new GroundingOptions { Replies = true };

        using (RunScope.Begin(TaskRun))
        {
            Assert.NotNull(this.grounding.Compute(Request(OutboundKind.Reply)));
        }
    }

    [Fact]
    public void Compute_OutsideARun_IsNull()
    {
        Assert.Null(this.grounding.Compute(Request(OutboundKind.Proactive)));
    }

    [Fact]
    public void Compute_Precomputed_IsReturnedUnchanged()
    {
        var precomputed = new GroundingResult { Spans = [], TextSha = "abc" };

        Assert.Same(precomputed, this.grounding.Compute(Request(OutboundKind.Digest) with { Grounding = precomputed }));
    }

    [Fact]
    public void Compute_Disabled_IsNull()
    {
        this.options = new GroundingOptions { Enabled = false };

        using (RunScope.Begin(TaskRun))
        {
            Assert.Null(this.grounding.Compute(Request(OutboundKind.Proactive)));
        }
    }

    [Theory]
    [InlineData(OutboundKind.Proactive)]
    [InlineData(OutboundKind.Greeting)]
    public void ScopeFor_ProactiveAndGreeting_IncludeTheSourceSubagent(OutboundKind kind)
    {
        var run = TaskRun with { SourceSubagentId = "t_9" };

        var scope = DeliveryGrounding.ScopeFor(kind, run, this.options, GroundingTestKit.Now);

        Assert.Equal("t_9", scope!.SubagentTaskId);
    }

    [Fact]
    public void ScopeFor_ProactiveWithoutSourceSubagent_HasNoSubagentScope()
    {
        Assert.Null(DeliveryGrounding.ScopeFor(OutboundKind.Proactive, TaskRun, this.options, GroundingTestKit.Now)!.SubagentTaskId);
    }

    [Fact]
    public void ScopeFor_Followup_IncludesTheSourceSubagent()
    {
        var run = TaskRun with { SourceSubagentId = "t_9" };

        var scope = DeliveryGrounding.ScopeFor(OutboundKind.Followup, run, new GroundingOptions(), GroundingTestKit.Now);

        Assert.Equal("t_9", scope!.SubagentTaskId);
    }
}
