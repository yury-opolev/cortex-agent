using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class StateTailRendererTests
{
    [Fact]
    public void Render_WrapsSectionsInASystemFencedSnapshot()
    {
        var snapshot = new StateSnapshot(
            StateTestKit.Now,
            [new StateSection("clock", "channel: x\nvoice: no", 0), new StateSection("plans", "- 'p' (1/2 done)", 0)],
            0,
            0);

        var message = StateTailRenderer.Render(snapshot, StateTestKit.Clock());

        Assert.Equal("user", message.Role);
        Assert.Equal(LlmMessageType.StateTail, message.MessageType);
        Assert.Equal(StateTestKit.Now, message.Timestamp);
        Assert.Equal(
            "<state_snapshot source=\"system\" as_of=\"Sunday 29 November 2026, 14:40 (Europe/Paris, UTC+01:00)\">\n"
            + "clock:\nchannel: x\nvoice: no\n"
            + "plans:\n- 'p' (1/2 done)\n"
            + "</state_snapshot>",
            message.Content);
    }

    [Fact]
    public void Render_OmittedSections_AddsACountLine()
    {
        var snapshot = new StateSnapshot(StateTestKit.Now, [new StateSection("clock", "voice: no", 0)], 2, 0);

        var message = StateTailRenderer.Render(snapshot, StateTestKit.Clock());

        Assert.Contains("\n(+2 sections omitted)\n</state_snapshot>", message.Content, StringComparison.Ordinal);
    }
}
