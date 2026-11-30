using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class FollowupStreamingTests
{
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();

    private readonly IOutbox outbox = Substitute.For<IOutbox>();

    private TurnResponseDelivery Delivery(bool bufferStream) => new(
        this.client,
        NullMessageStore.Instance,
        this.outbox,
        new TurnDeliveryTarget("conv-1", "discord-dm", "corr-1", UseProactiveDelivery: false, FinalKind: OutboundKind.Followup, FollowupSourceId: "s9", BufferStream: bufferStream),
        NullLogger.Instance);

    [Fact]
    public async Task StreamChunk_BufferedFollowup_SendsNothing()
    {
        await this.Delivery(bufferStream: true).StreamChunkAsync("partial", 0);

        await this.client.DidNotReceive().OnResponseChunk(Arg.Any<ResponseChunkMessage>());
    }

    [Fact]
    public async Task StreamChunk_UnbufferedFollowup_Streams()
    {
        await this.Delivery(bufferStream: false).StreamChunkAsync("partial", 0);

        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.Text == "partial" && !m.IsComplete));
    }

    [Fact]
    public async Task PreToolText_BufferedFollowup_IsInternalAndNeverSent()
    {
        await this.Delivery(bufferStream: true).DeliverPreToolTextAsync("Let me check…", CancellationToken.None);

        await this.outbox.DidNotReceive().SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Notice_BufferedFollowup_IsInternalAndNeverSent()
    {
        var result = await this.Delivery(bufferStream: true).DeliverNoticeAsync("Something went wrong", CancellationToken.None);

        await this.outbox.DidNotReceive().SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>());
        Assert.Equal(OutboxState.Suppressed, result.State);
    }

    [Fact]
    public async Task PreToolText_UnbufferedFollowup_StillSentAsSegment()
    {
        this.outbox.SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>()).Returns(new OutboxResult("ob_1", OutboxState.Sent, 1));

        await this.Delivery(bufferStream: false).DeliverPreToolTextAsync("Let me check…", CancellationToken.None);

        await this.outbox.Received(1).SendAsync(Arg.Is<OutboundRequest>(r => r.Kind == OutboundKind.Segment), Arg.Any<CancellationToken>());
    }
}