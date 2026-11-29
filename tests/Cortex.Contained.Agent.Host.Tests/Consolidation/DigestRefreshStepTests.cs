using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Consolidation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class DigestRefreshStepTests : IDisposable
{
    private readonly IConversationMaintenance conversations = Substitute.For<IConversationMaintenance>();
    private readonly IDigestRewriter rewriter = Substitute.For<IDigestRewriter>();
    private readonly FakeActivity activity = new();
    private readonly FakeTimeProvider time = ConsolidationTestKit.Time(30, 4);
    private readonly ConsolidationOptions options = new();

    public DigestRefreshStepTests()
    {
        this.conversations.ListIdleConversations(Arg.Any<DateTimeOffset>()).Returns(["a", "b"]);
        this.conversations.CountEvictableMessages(Arg.Any<string>()).Returns(10);
        this.conversations.CompactForMaintenanceAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(MaintenanceCompactionOutcome.Merged);
    }

    public void Dispose() => this.activity.Dispose();

    private DigestRefreshStep Step() =>
        new(this.conversations, this.rewriter, () => this.options, () => 8000, this.time, NullLogger<DigestRefreshStep>.Instance);

    private StepContext Context(string? cursor = null) => new(
        7,
        new DateOnly(2026, 11, 29),
        cursor,
        LlmBudget.For(this.options),
        this.activity,
        ConsolidationTestKit.Clock(this.time),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    [Fact]
    public async Task IdleConversations_AreCompactedInOrder_WithTheConfiguredMinimum()
    {
        var context = this.Context();

        var result = await this.Step().RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Equal(2, result.Counts["compaction_merged"]);
        this.conversations.Received(1).ListIdleConversations(ConsolidationTestKit.Local(30, 4).AddHours(-6));
        Received.InOrder(() =>
        {
            this.conversations.CompactForMaintenanceAsync("a", 8, Arg.Any<CancellationToken>());
            this.conversations.CompactForMaintenanceAsync("b", 8, Arg.Any<CancellationToken>());
        });
        Assert.Equal(2, context.Budget.Used(ConsolidationSteps.Digests));
    }

    [Fact]
    public async Task ShortConversation_UsesNoBudget()
    {
        this.conversations.CountEvictableMessages("a").Returns(3);
        var context = this.Context();

        var result = await this.Step().RunAsync(context, CancellationToken.None);

        Assert.Equal(1, result.Counts["too_short"]);
        await this.conversations.DidNotReceive().CompactForMaintenanceAsync("a", Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.Equal(1, context.Budget.Used(ConsolidationSteps.Digests));
    }

    [Fact]
    public async Task Cursor_SkipsConversationsAlreadyDone()
    {
        await this.Step().RunAsync(this.Context("a"), CancellationToken.None);

        await this.conversations.DidNotReceive().CompactForMaintenanceAsync("a", Arg.Any<int>(), Arg.Any<CancellationToken>());
        await this.conversations.Received(1).CompactForMaintenanceAsync("b", 8, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OwnerBecomesBusy_PausesAfterTheLastFinishedConversation()
    {
        this.activity.Script.Enqueue(BusyReason.None);
        this.activity.Script.Enqueue(BusyReason.RecentOwnerMessage);

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Paused, result.Status);
        Assert.Equal("a", result.Cursor);
    }

    [Fact]
    public async Task MessageArrivingDuringTheMerge_Pauses()
    {
        this.conversations.CompactForMaintenanceAsync("a", Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(MaintenanceCompactionOutcome.Cancelled);

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Paused, result.Status);
        Assert.Null(result.Cursor);
        Assert.Equal(1, result.Counts["interrupted"]);
    }

    [Fact]
    public async Task DueRewrite_TakesASecondCall()
    {
        this.conversations.ListIdleConversations(Arg.Any<DateTimeOffset>()).Returns(["a"]);
        this.rewriter.IsDueAsync("a", Arg.Any<CancellationToken>()).Returns(true);
        this.rewriter.RewriteAsync("a", Arg.Any<CancellationToken>()).Returns(DigestRewriteOutcome.Rewritten);
        var context = this.Context();

        var result = await this.Step().RunAsync(context, CancellationToken.None);

        Assert.Equal(1, result.Counts["rewrite_rewritten"]);
        Assert.Equal(2, context.Budget.Used(ConsolidationSteps.Digests));
    }

    [Fact]
    public async Task NoBudget_IsExhaustedAtTheFirstConversation()
    {
        this.options.StepCaps.Digests = 0;

        var result = await this.Step().RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.BudgetExhausted, result.Status);
        Assert.Null(result.Cursor);
        await this.conversations.DidNotReceiveWithAnyArgs().CompactForMaintenanceAsync(default!, default, default);
    }
}
