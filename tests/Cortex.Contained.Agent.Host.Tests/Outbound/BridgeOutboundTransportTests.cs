using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class BridgeOutboundTransportTests
{
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();
    private readonly FakeTimeProvider time = new();
    private IAgentHubClient? current;

    public BridgeOutboundTransportTests()
    {
        this.current = this.client;
    }

    private BridgeOutboundTransport Transport() =>
        new(() => this.current, static () => false, static () => new OutboxOptions { AckTimeoutSeconds = 30 }, this.time);

    private static OutboxEnvelope Envelope(OutboundKind kind, string text = "hi", OutboxExtra? extra = null) =>
        new("ob_1", kind, "webchat-default", "conv-1", "corr-1", text, extra ?? new OutboxExtra { MessageId = "m1", SequenceNumber = 4 });

    [Fact]
    public async Task SendAsync_NoBridge_NotConnected()
    {
        this.current = null;

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Reply), CancellationToken.None);

        Assert.Equal(TransportResult.NotConnected, outcome.Result);
    }

    [Fact]
    public async Task SendAsync_Reply_SendsClosingChunkThenCompleteResponse()
    {
        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Reply, "answer"), CancellationToken.None);

        Assert.Equal(TransportResult.Sent, outcome.Result);
        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.IsComplete && m.Text == string.Empty && m.SequenceNumber == 4 && m.ConversationId == "conv-1"));
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == "answer" && m.MessageId == "m1" && !m.IsThinking && m.CorrelationId == "corr-1"));
    }

    [Fact]
    public async Task SendAsync_Segment_SendsThinkingResponseOnly()
    {
        await this.Transport().SendAsync(Envelope(OutboundKind.Segment, "let me check"), CancellationToken.None);

        await this.client.DidNotReceive().OnResponseChunk(Arg.Any<ResponseChunkMessage>());
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.IsThinking && m.FullText == "let me check"));
    }

    [Fact]
    public async Task SendAsync_NoticeWithErrorCode_SendsOnErrorWithInMemoryDetail()
    {
        var envelope = Envelope(OutboundKind.Notice, "clean", new OutboxExtra { ErrorCode = "LLM_ERROR" }) with { ErrorDetail = "HTTP 500 raw" };

        await this.Transport().SendAsync(envelope, CancellationToken.None);

        await this.client.Received(1).OnError(Arg.Is<AgentErrorMessage>(m => m.ErrorCode == "LLM_ERROR" && m.Message == "clean" && m.Detail == "HTTP 500 raw" && m.ConversationId == "conv-1"));
        await this.client.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());
    }

    [Fact]
    public async Task SendAsync_PlainNotice_SendsCompleteChunkWithTextThenResponse()
    {
        await this.Transport().SendAsync(Envelope(OutboundKind.Notice, "stuck"), CancellationToken.None);

        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.IsComplete && m.Text == "stuck" && m.SequenceNumber == 0));
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == "stuck"));
    }

    [Fact]
    public async Task SendAsync_TaskRecord_SendsScheduledTaskComplete()
    {
        await this.Transport().SendAsync(Envelope(OutboundKind.TaskRecord, "done", new OutboxExtra { InstructionText = "do it" }), CancellationToken.None);

        await this.client.Received(1).OnScheduledTaskComplete(Arg.Is<ScheduledTaskCompleteMessage>(m => m.TaskId == "conv-1" && m.ResponseText == "done" && m.InstructionText == "do it"));
    }

    [Fact]
    public async Task SendAsync_ProactiveSuccess_DeliveredWithConversation()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true, ConversationId = "c9" });

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Proactive, "ping"), CancellationToken.None);

        Assert.Equal(TransportResult.Delivered, outcome.Result);
        Assert.Equal("c9", outcome.ConversationId);
        await this.client.Received(1).OnProactiveMessage(Arg.Is<ProactiveMessage>(m => m.ChannelId == "webchat-default" && m.Text == "ping" && m.CorrelationId == "corr-1"));
    }

    [Fact]
    public async Task SendAsync_ProactiveFailure_RejectedWithTruncatedReason()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = false, Error = new string('x', 500) });

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);

        Assert.Equal(TransportResult.Rejected, outcome.Result);
        Assert.True(outcome.Reason!.Length <= 201);
    }

    [Fact]
    public async Task SendAsync_HubThrows_AmbiguousWithExceptionClass()
    {
        this.client.OnResponseComplete(Arg.Any<ResponseCompleteMessage>()).ThrowsAsync(new IOException("socket closed"));

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Reply), CancellationToken.None);

        Assert.Equal(TransportResult.Ambiguous, outcome.Result);
        Assert.Equal(nameof(IOException), outcome.ErrorClass);
    }

    [Fact]
    public async Task SendAsync_ProactiveNoAnswer_AmbiguousAfterAckTimeout()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new TaskCompletionSource<ProactiveMessageResult>().Task);

        var pending = this.Transport().SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);
        this.time.Advance(TimeSpan.FromSeconds(31));
        var outcome = await pending;

        Assert.Equal(TransportResult.Ambiguous, outcome.Result);
        Assert.Equal(nameof(TimeoutException), outcome.ErrorClass);
    }

    [Fact]
    public async Task SendAsync_EveryDtoCarriesOutboxId()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });
        var transport = this.Transport();

        await transport.SendAsync(Envelope(OutboundKind.Reply), CancellationToken.None);
        await transport.SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);
        await transport.SendAsync(Envelope(OutboundKind.TaskRecord), CancellationToken.None);
        await transport.SendAsync(Envelope(OutboundKind.Notice, extra: new OutboxExtra { ErrorCode = "X" }), CancellationToken.None);

        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.OutboxId == "ob_1"));
        await this.client.Received(1).OnProactiveMessage(Arg.Is<ProactiveMessage>(m => m.OutboxId == "ob_1"));
        await this.client.Received(1).OnScheduledTaskComplete(Arg.Is<ScheduledTaskCompleteMessage>(m => m.OutboxId == "ob_1"));
        await this.client.Received(1).OnError(Arg.Is<AgentErrorMessage>(m => m.OutboxId == "ob_1"));
    }

    [Theory]
    [InlineData(DeliveryErrorKind.Transient, TransportResult.Transient)]
    [InlineData(DeliveryErrorKind.NotFound, TransportResult.NotFound)]
    [InlineData(DeliveryErrorKind.Rejected, TransportResult.Rejected)]
    public async Task SendAsync_ProactiveErrorKind_Mapped(DeliveryErrorKind kind, TransportResult expected)
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = false, Error = "x", ErrorKind = kind });

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);

        Assert.Equal(expected, outcome.Result);
    }
}
