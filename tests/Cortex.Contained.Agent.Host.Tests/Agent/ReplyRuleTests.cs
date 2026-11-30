using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

public sealed class ReplyRuleTests
{
    private static readonly ReplyRuleOptions Options = new();

    private static ReplyObligation Directed() => new(directed: true, enforced: true);

    [Fact]
    public void ShouldNudge_OnlyOncePerEnforcedDirectedTurn()
    {
        var obligation = Directed();
        Assert.True(ReplyRule.ShouldNudge(obligation, Options));

        obligation.MarkNudged();

        Assert.False(ReplyRule.ShouldNudge(obligation, Options));
        Assert.False(ReplyRule.ShouldNudge(new ReplyObligation(directed: true, enforced: false), Options));
        Assert.False(ReplyRule.ShouldNudge(new ReplyObligation(directed: false, enforced: true), Options));
        Assert.False(ReplyRule.ShouldNudge(Directed(), new ReplyRuleOptions { Nudge = false }));
    }

    [Fact]
    public void ShouldNudge_NotAfterNoReplyOrReply()
    {
        var silent = Directed();
        silent.RequestNoReply("ack_only");
        var replied = Directed();
        replied.MarkReplied(new OutboxResult("ob_1", OutboxState.Sent, 1));

        Assert.False(ReplyRule.ShouldNudge(silent, Options));
        Assert.False(ReplyRule.ShouldNudge(replied, Options));
    }

    [Fact]
    public void InsertNudge_GoesBeforeTrailingStateTail_OtherwiseLast()
    {
        var withTail = new List<LlmMessage>
        {
            new() { Role = "user", Content = "hi" },
            new() { Role = "user", Content = "<state_snapshot>", MessageType = LlmMessageType.StateTail },
        };
        var withoutTail = new List<LlmMessage> { new() { Role = "user", Content = "hi" } };

        ReplyRule.InsertNudge(withTail);
        ReplyRule.InsertNudge(withoutTail);

        Assert.Equal(ReplyRule.NudgeText, withTail[1].Content);
        Assert.Equal(LlmMessageType.StateTail, withTail[2].MessageType);
        Assert.Equal(ReplyRule.NudgeText, withoutTail[^1].Content);
    }

    [Fact]
    public void Decide_ReplyWinsAndFailedReplyIsReported()
    {
        var replied = Directed();
        replied.RequestNoReply("other");
        replied.MarkReplied(new OutboxResult("ob_1", OutboxState.Delivered, 1));
        var failed = Directed();
        failed.MarkReplied(new OutboxResult("ob_2", OutboxState.Failed, 2));

        Assert.Equal(new ReplyDecision(ReplyOutcomes.Replied, ReplyFallbackAction.None), ReplyRule.Decide(replied, ReplyTurnEnd.Completed));
        Assert.Equal(ReplyOutcomes.ReplyFailed, ReplyRule.Decide(failed, ReplyTurnEnd.Cancelled).Outcome);
    }

    [Fact]
    public void Decide_WithoutReply_FollowsSpecOrder()
    {
        var segment = Directed();
        segment.MarkSegmentDelivered();
        var text = Directed();
        text.RecordUndeliveredText("partial");
        var silent = Directed();
        silent.RequestNoReply("ack_only");
        silent.MarkSegmentDelivered();

        Assert.Equal(ReplyOutcomes.Cancelled, ReplyRule.Decide(Directed(), ReplyTurnEnd.Cancelled).Outcome);
        Assert.Equal(ReplyOutcomes.ErrorNotice, ReplyRule.Decide(segment, ReplyTurnEnd.Errored).Outcome);
        Assert.Equal(ReplyOutcomes.NoReply, ReplyRule.Decide(silent, ReplyTurnEnd.Completed).Outcome);
        Assert.Equal(ReplyOutcomes.SegmentOnly, ReplyRule.Decide(segment, ReplyTurnEnd.Completed).Outcome);
        Assert.Equal(new ReplyDecision(ReplyOutcomes.FallbackText, ReplyFallbackAction.SendUndeliveredText), ReplyRule.Decide(text, ReplyTurnEnd.Completed));
        Assert.Equal(new ReplyDecision(ReplyOutcomes.FallbackNotice, ReplyFallbackAction.SendNotice), ReplyRule.Decide(Directed(), ReplyTurnEnd.Completed));
    }

    [Fact]
    public void FallbackNoticeFor_VoiceUsesShortNotice()
    {
        Assert.Equal("Done.", ReplyRule.FallbackNoticeFor(Options, isVoice: true));
        Assert.Equal(Options.FallbackNotice, ReplyRule.FallbackNoticeFor(Options, isVoice: false));
    }

    [Fact]
    public void TryClaimOutcome_TrueExactlyOnce()
    {
        var obligation = Directed();

        Assert.True(obligation.TryClaimOutcome());
        Assert.False(obligation.TryClaimOutcome());
    }
}
