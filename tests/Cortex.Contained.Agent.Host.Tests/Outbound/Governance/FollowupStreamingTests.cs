using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class FollowupStreamingTests
{
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();

    private TurnResponseDelivery Delivery(bool bufferStream) => new(
        this.client,
        NullMessageStore.Instance,
        Substitute.For<IOutbox>(),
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
}
