using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Sends outbox envelopes over the Bridge's SignalR client proxy. Every hub call is bounded by
/// <see cref="OutboxOptions.AckTimeoutSeconds"/>; an exception or timeout is <see cref="TransportResult.Ambiguous"/>
/// (the request may have reached the Bridge). Sends are not cancellable once started.
/// </summary>
internal sealed class BridgeOutboundTransport : IOutboundTransport
{
    private const int MaxReasonChars = 200;

    private readonly Func<IAgentHubClient?> client;
    private readonly Func<bool> supportsReports;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;

    public BridgeOutboundTransport(Func<IAgentHubClient?> client, Func<bool> supportsReports, Func<OutboxOptions> options, TimeProvider time)
    {
        this.client = client;
        this.supportsReports = supportsReports;
        this.options = options;
        this.time = time;
    }

    /// <inheritdoc />
    public bool IsConnected => this.client() is not null;

    /// <inheritdoc />
    public bool SupportsDeliveryReports => this.supportsReports();

    /// <inheritdoc />
    public async Task<TransportOutcome> SendAsync(OutboxEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var hub = this.client();
        if (hub is null)
        {
            return TransportOutcome.NotConnected;
        }

        var timeout = TimeSpan.FromSeconds(Math.Max(1, this.options().AckTimeoutSeconds));
        try
        {
            return envelope.Kind switch
            {
                OutboundKind.Proactive or OutboundKind.Greeting or OutboundKind.Digest => await this.SendProactiveAsync(hub, envelope, timeout).ConfigureAwait(false),
                OutboundKind.TaskRecord => await this.SendTaskRecordAsync(hub, envelope, timeout).ConfigureAwait(false),
                OutboundKind.Segment => await this.SendSegmentAsync(hub, envelope, timeout).ConfigureAwait(false),
                OutboundKind.Notice when envelope.Extra.ErrorCode is not null => await this.SendErrorAsync(hub, envelope, timeout).ConfigureAwait(false),
                _ => await this.SendReplyAsync(hub, envelope, timeout).ConfigureAwait(false),
            };
        }
#pragma warning disable CA1031 // A transport failure is an outcome (ambiguous), never an exception for the producer.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new TransportOutcome(TransportResult.Ambiguous) { ErrorClass = ex.GetType().Name, Reason = Truncate(ex.Message) };
        }
    }

    private async Task<TransportOutcome> SendProactiveAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        var result = await hub.OnProactiveMessage(new ProactiveMessage
        {
            Text = envelope.Text,
            ChannelId = envelope.ChannelId,
            Attachments = envelope.Extra.Attachments is { Count: > 0 } attachments ? attachments : null,
            CorrelationId = envelope.CorrelationId,
            OutboxId = envelope.OutboxId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);

        var reason = Truncate(result.Error ?? "(unspecified)");
        return result switch
        {
            { Success: true } => new TransportOutcome(TransportResult.Delivered) { ConversationId = result.ConversationId },
            { ErrorKind: DeliveryErrorKind.Transient } => new TransportOutcome(TransportResult.Transient) { ErrorClass = "transient", Reason = reason },
            { ErrorKind: DeliveryErrorKind.NotFound } => new TransportOutcome(TransportResult.NotFound) { ErrorClass = "not_found", Reason = reason },
            _ => new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected", Reason = reason },
        };
    }

    private async Task<TransportOutcome> SendTaskRecordAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        await hub.OnScheduledTaskComplete(new ScheduledTaskCompleteMessage
        {
            TaskId = envelope.ConversationId ?? envelope.ChannelId,
            InstructionText = envelope.Extra.InstructionText ?? string.Empty,
            ResponseText = envelope.Text,
            Timestamp = this.time.GetUtcNow(),
            CorrelationId = envelope.CorrelationId,
            OutboxId = envelope.OutboxId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private async Task<TransportOutcome> SendSegmentAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        await hub.OnResponseComplete(this.Complete(envelope, isThinking: true)).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private async Task<TransportOutcome> SendErrorAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        await hub.OnError(new AgentErrorMessage
        {
            ConversationId = envelope.ConversationId ?? envelope.ChannelId,
            ErrorCode = envelope.Extra.ErrorCode!,
            Message = envelope.Text,
            Detail = envelope.ErrorDetail,
            IsRetryable = true,
            CorrelationId = envelope.CorrelationId,
            OutboxId = envelope.OutboxId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private async Task<TransportOutcome> SendReplyAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        // A notice is a single self-contained chunk; a reply closes the stream it already produced.
        var isNotice = envelope.Kind == OutboundKind.Notice;
        await hub.OnResponseChunk(new ResponseChunkMessage
        {
            ConversationId = envelope.ConversationId ?? envelope.ChannelId,
            Text = isNotice ? envelope.Text : string.Empty,
            SequenceNumber = isNotice ? 0 : envelope.Extra.SequenceNumber,
            IsComplete = true,
            CorrelationId = envelope.CorrelationId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);

        await hub.OnResponseComplete(this.Complete(envelope, isThinking: false)).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private ResponseCompleteMessage Complete(OutboxEnvelope envelope, bool isThinking) => new()
    {
        ConversationId = envelope.ConversationId ?? envelope.ChannelId,
        MessageId = envelope.Extra.MessageId ?? Guid.NewGuid().ToString("N"),
        FullText = envelope.Text,
        Timestamp = this.time.GetUtcNow(),
        CorrelationId = envelope.CorrelationId,
        Usage = envelope.Extra.Usage,
        IsThinking = isThinking,
        OutboxId = envelope.OutboxId,
    };

    private static string Truncate(string text) =>
        text.Length <= MaxReasonChars ? text : string.Concat(text.AsSpan(0, MaxReasonChars), "…");
}
