using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class ReplyGroundingProjectionTests
{
    private const string Reply = "You slept 7h47m, score 92%";
    private readonly IEventLog events = Substitute.For<IEventLog>();
    private readonly IOutboxStore messages = Substitute.For<IOutboxStore>();
    private GroundingOptions options = new() { Replies = true };

    private ReplyGroundingProjection Projection() => new(this.events, this.messages, () => this.options, StateTestKit.Options());

    private void LastReply(int ungrounded, string? storedText = Reply)
    {
        var result = new GroundingResult
        {
            Spans =
            [
                new GroundingSpan(10, 5, GroundingValueKind.Duration, GroundingStatus.Grounded, "ev_1"),
                new GroundingSpan(23, 3, GroundingValueKind.Percent, ungrounded > 0 ? GroundingStatus.Ungrounded : GroundingStatus.Grounded, ungrounded > 0 ? null : "ev_1"),
            ],
            TextSha = GroundingResult.ShaOf(Reply),
            Grounded = 2 - ungrounded,
            Ungrounded = ungrounded,
        };
        this.events.GetLastReplyGroundingAsync("discord-dm", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new LastReplyGrounding(GroundingSpanCodec.Encode(result), 7));
        this.messages.GetOutboxPayloadTextAsync(7, Arg.Any<CancellationToken>()).Returns(storedText);
    }

    [Fact]
    public async Task RenderAsync_LastReplyHadValuesNotFound_SaysWhich()
    {
        this.LastReply(ungrounded: 1);

        var section = await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None);

        Assert.Equal("your last reply: 1 value not checked against data (\"92%\") — unverified, not necessarily wrong; don't correct unless evidence contradicts", section!.Body);
    }

    [Fact]
    public async Task RenderAsync_AllFound_IsSilent()
    {
        this.LastReply(ungrounded: 0);

        Assert.Null(await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None));
    }

    [Fact]
    public async Task RenderAsync_MessagePurged_IsSilent()
    {
        this.LastReply(ungrounded: 1, storedText: null);

        Assert.Null(await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None));
    }

    [Fact]
    public async Task RenderAsync_RepliesOff_DoesNotQuery()
    {
        this.options = new GroundingOptions { Replies = false };

        Assert.Null(await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None));
        await this.events.DidNotReceiveWithAnyArgs().GetLastReplyGroundingAsync(default!, default, default);
    }
}
