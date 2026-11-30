using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

public sealed class ReplyRuleTests
{
    private static ReplyObligation Directed() => new(directed: true, enforced: true);

    [Fact]
    public void Decide_ReplyWinsAndFailedReplyIsReported()
    {
        var replied = Directed();
        replied.MarkReplied(new OutboxResult("ob_1", OutboxState.Delivered, 1));
        var failed = Directed();
        failed.MarkReplied(new OutboxResult("ob_2", OutboxState.Failed, 2));

        Assert.Equal(ReplyOutcomes.Replied, ReplyRule.Decide(replied, ReplyTurnEnd.Completed));
        Assert.Equal(ReplyOutcomes.ReplyFailed, ReplyRule.Decide(failed, ReplyTurnEnd.Cancelled));
    }

    [Fact]
    public void Decide_WithoutReply_ReportsHowTheTurnEnded()
    {
        Assert.Equal(ReplyOutcomes.Cancelled, ReplyRule.Decide(Directed(), ReplyTurnEnd.Cancelled));
        Assert.Equal(ReplyOutcomes.ErrorNotice, ReplyRule.Decide(Directed(), ReplyTurnEnd.Errored));
        Assert.Equal(ReplyOutcomes.Empty, ReplyRule.Decide(Directed(), ReplyTurnEnd.Completed));
    }

    [Fact]
    public void TryClaimOutcome_TrueExactlyOnce()
    {
        var obligation = Directed();

        Assert.True(obligation.TryClaimOutcome());
        Assert.False(obligation.TryClaimOutcome());
    }
}