using System.Globalization;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Per-turn helper that emits a turn's response to the Bridge and persists it to
/// <see cref="MessageStore"/> — streaming chunks, tool-execution notifications, the final
/// response (proactive vs streaming), doom-loop output, LLM errors, tool-call attribution,
/// and barge-in reconciliation. Every reply, pre-tool segment, notice and task record is sent
/// through <see cref="IOutbox"/> (durable row + honest outcome); streaming chunks and tool
/// notifications stay direct. One instance per <c>GenerateResponseAsync</c> invocation;
/// owns its own <see cref="ToolCallAttributor"/>. The tool-round loop, session-history
/// mutation, and compaction stay in <see cref="AgentRuntime"/>.
/// </summary>
/// <remarks>
/// The pure Bridge-notify methods (<see cref="StreamChunkAsync"/>,
/// <see cref="NotifyToolStartedAsync"/>, <see cref="NotifyToolCompletedAsync"/>) intentionally
/// take no <see cref="CancellationToken"/> — the underlying <see cref="IAgentHubClient"/> calls
/// accept none, so there would be nothing to honour. The persistence methods take one because
/// their <see cref="MessageStore"/> writes do observe it.
/// </remarks>
internal sealed partial class TurnResponseDelivery : IAsyncDisposable
{
    private readonly IAgentHubClient client;
    private readonly IMessageStore messageStore;
    private readonly IOutbox outbox;
    private TurnDeliveryTarget target;
    private readonly ILogger logger;
    private readonly ToolCallAttributor attributor = new();
    private int segmentCount;
    private bool finalCompleted;

    public TurnResponseDelivery(IAgentHubClient client, IMessageStore messageStore, IOutbox outbox, TurnDeliveryTarget target, ILogger logger)
    {
        this.client = client;
        this.messageStore = messageStore;
        this.outbox = outbox;
        this.target = target;
        this.logger = logger;
    }

    /// <summary>
    /// Convenience overload (tests and legacy callers): sends go through a <see cref="PassthroughOutbox"/> over
    /// <paramref name="client"/>, i.e. today's send-then-persist behaviour.
    /// </summary>
    public TurnResponseDelivery(
        IAgentHubClient client,
        IMessageStore messageStore,
        string replyConversationId,
        string channelId,
        string correlationId,
        bool useProactiveDelivery,
        ILogger logger,
        Events.DeliveryRecorder? deliveries = null)
        : this(
            client,
            messageStore,
            new PassthroughOutbox(new BridgeOutboundTransport(() => client, static () => false, static () => new OutboxOptions(), TimeProvider.System), messageStore, TimeProvider.System, deliveries),
            new TurnDeliveryTarget(replyConversationId, channelId, correlationId, useProactiveDelivery),
            logger)
    {
    }

    /// <summary>The turn's generation token: an aborted turn (barge-in, /stop) marks its voice completion aborted.</summary>
    public CancellationToken GenerationToken { get; init; }

    /// <summary>The turn's reply bookkeeping: a directed voice turn always completes, even with nothing to say.</summary>
    public ReplyObligation? Obligation { get; init; }

    /// <summary>
    /// A directed message was merged into this turn mid-flight: a turn that owed nothing now owes it the reply,
    /// otherwise it is counted as merged. After a voice message the turn's sends carry that message's correlation
    /// id and are streamed, so the voice turn waiting for it gets the reply and its end. Keys stay unchanged.
    /// </summary>
    public void Merge(ReplyObligation reply, AgentMessage pending)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(pending);
        if (reply.CanUpgrade)
        {
            reply.UpgradeToDirected(pending.CorrelationId);
            this.AnswerMerged(pending.CorrelationId);
        }
        else
        {
            reply.AddMerged(pending.CorrelationId);
        }

        if (pending.IsVoice)
        {
            this.target = this.target with
            {
                FinalCorrelationId = this.target.FinalCorrelationId ?? this.target.CorrelationId,
                CorrelationId = pending.CorrelationId,
                IsVoice = true,
                BufferStream = false,
            };
        }
    }

    /// <summary>Outcome of the last pre-tool segment send, if any.</summary>
    public OutboxResult? LastSegment { get; private set; }

    /// <summary>Outcome of the last notice send (LLM error, doom loop, fallback), if any.</summary>
    public OutboxResult? LastNotice { get; private set; }

    public async Task StreamChunkAsync(string text, int sequenceNumber)
    {
        if (this.target.UseProactiveDelivery || this.target.BufferStream)
        {
            return;
        }

        await this.client.OnResponseChunk(new ResponseChunkMessage
        {
            ConversationId = this.target.ReplyConversationId,
            Text = text,
            SequenceNumber = sequenceNumber,
            IsComplete = false,
            CorrelationId = this.target.CorrelationId,
        }).ConfigureAwait(false);
    }

    /// <summary>Sends the clean LLM-error line as a <c>notice</c> via <c>OnError</c>; stores <c>"LLM Error: …"</c> as System.</summary>
    public async Task<OutboxResult> PersistLlmErrorAsync(string errorMessage, CancellationToken cancellationToken)
    {
        // The raw message may carry a full HTML error page (e.g. GitHub's "Unicorn!" 502). The channel gets a
        // clean line; the raw text rides along in memory only (OnError.Detail). History keeps the clean line only.
        var userMessage = Llm.LlmErrorPresenter.ToUserMessage(errorMessage);
        if (this.target.BufferStream)
        {
            return await this.BufferNoticeAsync("LLM Error: " + userMessage, cancellationToken).ConfigureAwait(false);
        }

        this.LastNotice = await this.outbox.SendAsync(
            this.Notice(userMessage, "LLM Error: " + userMessage, MessageCategory.System) with
            {
                Hints = new OutboundHints { ErrorCode = ErrorCodes.LlmError, ErrorDetail = errorMessage, IsVoice = this.target.IsVoice },
            },
            cancellationToken).ConfigureAwait(false);
        return this.LastNotice;
    }

    /// <summary>
    /// Sends a pre-tool text segment (<c>segment:{corr}:{n}</c>) and returns its payload row id. Scheduled-task
    /// (proactive) turns never deliver it — they persist it as Internal only, matching
    /// <see cref="DeliverFinalResponseAsync"/>: a proactive turn never streams its own text to a channel, so its
    /// narration is internal.
    /// </summary>
    /// <summary>
    /// The turn's final sends now answer directed message <paramref name="correlationId"/>: a plain <c>reply</c> keyed by
    /// it, so it can neither collide with an earlier reply of the turn nor be gated as a follow-up.
    /// </summary>
    /// <param name="correlationId">The directed message being answered.</param>
    public void AnswerMerged(string correlationId)
        => this.target = this.target with { FinalKind = OutboundKind.Reply, FinalCorrelationId = correlationId, FollowupSourceId = null };

    public async Task<long?> DeliverPreToolTextAsync(string? assistantContent, CancellationToken cancellationToken)
    {
        if (assistantContent is not { Length: > 0 })
        {
            return null;
        }

        if (this.target.UseProactiveDelivery || this.target.BufferStream)
        {
            return await this.StoreInternalAsync(assistantContent, cancellationToken).ConfigureAwait(false);
        }

        var index = this.segmentCount++;
        this.LastSegment = await this.outbox.SendAsync(
            new OutboundRequest
            {
                Kind = OutboundKind.Segment,
                ChannelId = this.target.ChannelId,
                ConversationId = this.target.ReplyConversationId,
                IdempotencyKey = string.Create(CultureInfo.InvariantCulture, $"segment:{this.target.CorrelationId}:{index}"),
                Text = assistantContent,
                CorrelationId = this.target.CorrelationId,
                Hints = new OutboundHints { IsThinking = true, IsVoice = this.target.IsVoice },
            },
            cancellationToken).ConfigureAwait(false);
        return this.LastSegment.MessageRowId;
    }

    /// <summary>
    /// A voice turn stays open in the voice channel until a final completion arrives. When the turn ends without one
    /// (an empty last round, an LLM error, an abort) after it spoke a pre-tool segment, or when it answers a directed
    /// message, sends an empty final <c>OnResponseComplete</c> straight to the Bridge so the voice channel ends it.
    /// No outbox row, no stored message and no outcome: nothing is shown or remembered. An aborted turn's completion
    /// is marked so, and ends only its own reply.
    /// </summary>
    public async Task EndOpenVoiceReplyAsync()
    {
        var owed = this.segmentCount > 0 || this.Obligation is { Directed: true };
        if (!this.target.IsVoice || this.target.UseProactiveDelivery || this.finalCompleted || !owed)
        {
            return;
        }

        this.finalCompleted = true;
#pragma warning disable CA1031 // Ending the voice reply is best effort; a failed send must not fail the finished turn.
        try
        {
            await this.client.OnResponseComplete(new ResponseCompleteMessage
            {
                ConversationId = this.target.ReplyConversationId,
                MessageId = Guid.NewGuid().ToString("N"),
                FullText = string.Empty,
                Timestamp = DateTimeOffset.UtcNow,
                CorrelationId = this.target.CorrelationId,
                IsThinking = false,
                IsAborted = this.GenerationToken.IsCancellationRequested,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.LogEndVoiceReplyFailed(this.target.ReplyConversationId, ex.Message);
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// The turn is over. A voice turn still open here ended without settling (an exception or an abort escaped the
    /// turn): it is ended like an empty last round, so the voice channel is not left waiting for a completion.
    /// </summary>
    public async ValueTask DisposeAsync() => await this.EndOpenVoiceReplyAsync().ConfigureAwait(false);

    public async Task NotifyToolStartedAsync(string toolName, string input)
    {
        await this.client.OnToolExecution(new ToolExecutionMessage
        {
            ConversationId = this.target.ReplyConversationId,
            ToolName = toolName,
            Status = ToolExecutionStatus.Started,
            Input = input,
            CorrelationId = this.target.CorrelationId,
        }).ConfigureAwait(false);
    }

    public async Task NotifyToolCompletedAsync(
        string toolName, string input, string? output, bool success, TimeSpan duration)
    {
        await this.client.OnToolExecution(new ToolExecutionMessage
        {
            ConversationId = this.target.ReplyConversationId,
            ToolName = toolName,
            Status = success ? ToolExecutionStatus.Completed : ToolExecutionStatus.Failed,
            Input = input,
            Output = output,
            Duration = duration,
            CorrelationId = this.target.CorrelationId,
        }).ConfigureAwait(false);
    }

    public void RecordRoundTools(long? recordId, IReadOnlyList<ToolCallSummaryEntry> entries)
        => this.attributor.RecordResponseTools(recordId, entries);

    public async Task FlushAttributionPatchesAsync(CancellationToken cancellationToken)
    {
        foreach (var patch in this.attributor.DrainPatches())
        {
            var json = ToolCallSummary.SerializeJson(patch.Entries);
            await this.messageStore.UpdateToolCallsAsync(patch.MessageId, json, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends the doom-loop message as the turn's <c>notice</c>.</summary>
    public Task DeliverDoomLoopAsync(string doomMessage, CancellationToken cancellationToken)
        => this.DeliverNoticeAsync(doomMessage, cancellationToken);

    /// <summary>Sends <paramref name="text"/> as the turn's <c>notice:{corr}</c> (stored Normal).</summary>
    public async Task<OutboxResult> DeliverNoticeAsync(string text, CancellationToken cancellationToken)
    {
        if (this.target.BufferStream)
        {
            return await this.BufferNoticeAsync(text, cancellationToken).ConfigureAwait(false);
        }

        this.LastNotice = await this.outbox.SendAsync(this.Notice(text, persistText: null, MessageCategory.Normal), cancellationToken).ConfigureAwait(false);
        this.finalCompleted = true;
        return this.LastNotice;
    }

    /// <summary>
    /// Sends the turn's final text: a <c>task_record</c> for proactive turns, otherwise the turn's single
    /// <c>reply:{corr}</c> (or <c>followup:{source}</c>). Then records the payload row id on the session,
    /// reconciles a barge-in that landed during the send, and attributes tools to the row.
    /// </summary>
    public async Task<OutboxResult> DeliverFinalResponseAsync(
        AgentSession session,
        string responseText,
        string? instructionText,
        LlmTokenUsage? usage,
        int sequenceNumber,
        string messageId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);

        // Persist what was actually spoken if this turn was barge-in interrupted (the in-flight interrupt may
        // have set the marker before generation finished).
        var interruptedBeforeSave = session.InterruptedPlayedText;
        var result = await this.outbox.SendAsync(
            this.target.UseProactiveDelivery
                ? this.TaskRecord(responseText, instructionText, messageId)
                : this.Final(session, responseText, usage, sequenceNumber, messageId, interruptedBeforeSave is not null),
            cancellationToken).ConfigureAwait(false);

        this.finalCompleted = true;
        this.LogResponseComplete(session.ConversationId, messageId, responseText.Length,
            usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.TotalTokens ?? 0);

        if (result.MessageRowId is not { } finalRecordId)
        {
            return result;
        }

        session.SetLastAssistantRecordId(finalRecordId);

        // An interrupt's MarkInterrupted can land while the row is written/sent (it ran on the hub thread and
        // saw recordId == 0). CancellationToken.None: the generation token is cancelled by the barge-in, but
        // this fix-up MUST run or the interrupted turn keeps the full text.
        var interruptedDuringSave = session.InterruptedPlayedText;
        if (interruptedBeforeSave is null && interruptedDuringSave is not null)
        {
            await this.messageStore.UpdateContentAsync(finalRecordId, interruptedDuringSave, CancellationToken.None).ConfigureAwait(false);
        }

        if (interruptedBeforeSave is not null || interruptedDuringSave is not null)
        {
            session.ClearInterruption();
        }

        // The final response has no tool calls of its own (we're in the no-tool-calls exit branch), but any
        // orphan tools buffered from a preceding tool-only LLM round attach as "before" via the attributor.
        this.attributor.RecordResponseTools(finalRecordId, []);
        foreach (var patch in this.attributor.DrainPatches())
        {
            var json = ToolCallSummary.SerializeJson(patch.Entries);
            await this.messageStore.UpdateToolCallsAsync(patch.MessageId, json, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// The content to persist for an assistant turn: the barge-in spoken text when the turn
    /// was interrupted, otherwise the full response text.
    /// </summary>
    private static string ChooseAssistantContent(AgentSession session, string responseText)
        => session.InterruptedPlayedText ?? responseText;

    private Task<long> StoreInternalAsync(string text, CancellationToken cancellationToken) => this.messageStore.SaveMessageAsync(
        userId: "assistant",
        channelId: this.target.ChannelId,
        role: "assistant",
        content: text,
        timestamp: DateTimeOffset.UtcNow,
        messageId: Guid.NewGuid().ToString("N"),
        category: MessageCategory.Internal,
        cancellationToken: cancellationToken);

    // A governed follow-up may be queued or muted; its notices must not reach the owner ahead of (or instead of) its final text.
    private async Task<OutboxResult> BufferNoticeAsync(string text, CancellationToken cancellationToken)
    {
        var rowId = await this.StoreInternalAsync(text, cancellationToken).ConfigureAwait(false);
        this.LastNotice = new OutboxResult(null, OutboxState.Suppressed, rowId);
        return this.LastNotice;
    }

    private OutboundRequest TaskRecord(string responseText, string? instructionText, string messageId) => new()
    {
        Kind = OutboundKind.TaskRecord,
        ChannelId = this.target.ChannelId,
        ConversationId = this.target.ReplyConversationId,
        IdempotencyKey = "task:" + (Events.RunScope.Current?.RunId ?? messageId),
        Text = responseText,
        CorrelationId = this.target.CorrelationId,
        Category = MessageCategory.Internal,
        MessageId = messageId,
        Hints = new OutboundHints { InstructionText = instructionText ?? string.Empty },
    };

    private OutboundRequest Final(AgentSession session, string responseText, LlmTokenUsage? usage, int sequenceNumber, string messageId, bool interrupted) => new()
    {
        Kind = this.target.FinalKind,
        ChannelId = this.target.ChannelId,
        ConversationId = this.target.ReplyConversationId,
        IdempotencyKey = this.target.FinalKind == OutboundKind.Followup
            ? "followup:" + (this.target.FollowupSourceId ?? this.target.CorrelationId)
            : "reply:" + (this.target.FinalCorrelationId ?? this.target.CorrelationId),
        Text = responseText,
        PersistText = ChooseAssistantContent(session, responseText),
        CorrelationId = this.target.CorrelationId,
        MessageId = messageId,
        DedupScope = this.target.FinalKind == OutboundKind.Followup ? OutboundContent.ConversationScope : null,
        Hints = new OutboundHints
        {
            Usage = usage is null ? null : new TokenUsage { PromptTokens = usage.PromptTokens, CompletionTokens = usage.CompletionTokens, TotalTokens = usage.TotalTokens },
            SequenceNumber = sequenceNumber,
            IsVoice = this.target.IsVoice,
            Interrupted = interrupted,
        },
    };

    private OutboundRequest Notice(string text, string? persistText, MessageCategory category) => new()
    {
        Kind = OutboundKind.Notice,
        ChannelId = this.target.ChannelId,
        ConversationId = this.target.ReplyConversationId,
        IdempotencyKey = "notice:" + this.target.CorrelationId,
        Text = text,
        PersistText = persistText,
        CorrelationId = this.target.CorrelationId,
        Category = category,
        Hints = new OutboundHints { IsVoice = this.target.IsVoice },
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not end the open voice reply for {ConversationId}: {Reason}")]
    private partial void LogEndVoiceReplyFailed(string conversationId, string reason);

    [LoggerMessage(EventId = 9210, Level = LogLevel.Information,
        Message = "Response complete for {ConversationId}: messageId={MessageId}, length={ResponseLength}, promptTokens={PromptTokens}, completionTokens={CompletionTokens}, totalTokens={TotalTokens}")]
    private partial void LogResponseComplete(string conversationId, string messageId, int responseLength, int promptTokens, int completionTokens, int totalTokens);
}
