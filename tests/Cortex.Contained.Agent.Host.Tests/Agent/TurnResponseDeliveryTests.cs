using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

public sealed class TurnResponseDeliveryTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly string tempDir;
    private readonly MessageStore store;
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();

    public TurnResponseDeliveryTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), $"delivery-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(this.tempDir);
        this.store = new MessageStore(Path.Combine(this.tempDir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        try { Directory.Delete(this.tempDir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private TurnResponseDelivery NewDelivery(bool proactive = false, MessageStore? store = null, bool noStore = false) =>
        new(this.client, noStore ? NullMessageStore.Instance : (IMessageStore)(store ?? this.store), "reply-conv", "chan-1", "corr-1", proactive, NullLogger.Instance);

    [Fact]
    public async Task StreamChunkAsync_StreamingMode_EmitsChunk()
    {
        var delivery = this.NewDelivery(proactive: false);

        await delivery.StreamChunkAsync("hello", 3);

        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(
            m => m.Text == "hello" && m.SequenceNumber == 3 && !m.IsComplete && m.ConversationId == "reply-conv"));
    }

    [Fact]
    public async Task PersistLlmErrorAsync_HttpError_SendsSanitizedMessageWithRawDetail()
    {
        var delivery = this.NewDelivery();
        const string raw = "HTTP 400: {\"error\":{\"code\":\"model_not_supported\"}}";

        await delivery.PersistLlmErrorAsync(raw, CancellationToken.None);

        await this.client.Received(1).OnError(Arg.Is<AgentErrorMessage>(m =>
            m.Message == "The model provider returned an error (HTTP 400)."
            && m.Detail == raw));
        var saved = await this.store.GetMessagesAsync("chan-1");
        Assert.DoesNotContain(saved, m => m.Content.Contains("model_not_supported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StreamChunkAsync_ProactiveMode_DoesNotEmit()
    {
        var delivery = this.NewDelivery(proactive: true);

        await delivery.StreamChunkAsync("hello", 0);

        await this.client.DidNotReceive().OnResponseChunk(Arg.Any<ResponseChunkMessage>());
    }

    [Fact]
    public async Task DeliverPreToolTextAsync_WithText_DeliversToChannelAndPersists()
    {
        var delivery = this.NewDelivery();

        var id = await delivery.DeliverPreToolTextAsync("pre-tool text", CancellationToken.None);

        Assert.NotNull(id);
        // Finalize-only channels (Discord DM) need this to actually post the narration.
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(
            m => m.FullText == "pre-tool text" && m.ConversationId == "reply-conv"));
        var saved = await this.store.GetMessagesAsync("chan-1");
        Assert.Contains(saved, m => m.Content == "pre-tool text" && m.Role == "assistant");
    }

    [Fact]
    public async Task DeliverPreToolTextAsync_ProactiveMode_PersistsAsInternalAndDoesNotDeliver()
    {
        var delivery = this.NewDelivery(proactive: true);

        var id = await delivery.DeliverPreToolTextAsync("scheduled narration", CancellationToken.None);

        Assert.NotNull(id);
        // Scheduled tasks never auto-deliver to user channels.
        await this.client.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());

        // Persisted for diagnostics, but Internal: the user never received this narration, so it
        // must not appear in the chat UI or be seeded back as a message with no cause.
        var visible = await this.store.GetMessagesAsync("chan-1");
        Assert.DoesNotContain(visible, m => m.Content == "scheduled narration");
        var all = await this.store.GetMessagesAsync("chan-1", visibility: MessageVisibility.All);
        Assert.Contains(all, m => m.Content == "scheduled narration" && m.Category == MessageCategory.Internal);
    }

    [Fact]
    public async Task DeliverPreToolTextAsync_EmptyContent_ReturnsNullAndDoesNotDeliver()
    {
        var withStore = this.NewDelivery();
        Assert.Null(await withStore.DeliverPreToolTextAsync("", CancellationToken.None));
        await this.client.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());
    }

    [Fact]
    public async Task DeliverPreToolTextAsync_NoStore_ReturnsZeroRecordId()
    {
        // The no-op NullMessageStore persists nothing; SaveMessageAsync returns row id 0,
        // which the tool-call attributor treats as "no real record".
        var noStore = this.NewDelivery(noStore: true);
        Assert.Equal(0L, await noStore.DeliverPreToolTextAsync("text", CancellationToken.None));
    }

    [Fact]
    public async Task NotifyTool_EmitsStartedThenCompletedWithStatus()
    {
        var delivery = this.NewDelivery();

        await delivery.NotifyToolStartedAsync("file_read", "{}");
        await delivery.NotifyToolCompletedAsync("file_read", "{}", "output", success: true, TimeSpan.FromMilliseconds(5));

        await this.client.Received(1).OnToolExecution(Arg.Is<ToolExecutionMessage>(
            m => m.ToolName == "file_read" && m.Status == ToolExecutionStatus.Started && m.ConversationId == "reply-conv"));
        await this.client.Received(1).OnToolExecution(Arg.Is<ToolExecutionMessage>(
            m => m.ToolName == "file_read" && m.Status == ToolExecutionStatus.Completed && m.Output == "output" && m.ConversationId == "reply-conv"));
    }

    [Fact]
    public async Task NotifyToolCompletedAsync_Failure_EmitsFailedStatus()
    {
        var delivery = this.NewDelivery();

        await delivery.NotifyToolCompletedAsync("run", "{}", "boom", success: false, TimeSpan.Zero);

        await this.client.Received(1).OnToolExecution(Arg.Is<ToolExecutionMessage>(
            m => m.Status == ToolExecutionStatus.Failed && m.Output == "boom"));
    }

    [Fact]
    public async Task PersistLlmErrorAsync_EmitsCleanMessageAndPersists_NoRawHtml()
    {
        var delivery = this.NewDelivery();
        var raw = "HTTP 502: <!DOCTYPE html><html><title>Unicorn! · GitHub</title></html>";
        var expected = Cortex.Contained.Agent.Host.Llm.LlmErrorPresenter.ToUserMessage(raw);

        await delivery.PersistLlmErrorAsync(raw, CancellationToken.None);

        await this.client.Received(1).OnError(Arg.Is<AgentErrorMessage>(e => e.Message == expected));
        var saved = await this.store.GetMessagesAsync("chan-1");
        Assert.Contains(saved, m => m.Content == $"LLM Error: {expected}");
        // The raw HTML body must never reach the channel/history.
        Assert.DoesNotContain(saved, m => m.Content.Contains("<html", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PersistLlmErrorAsync_NoStore_EmitsCleanErrorOnly()
    {
        var delivery = this.NewDelivery(noStore: true);
        var expected = Cortex.Contained.Agent.Host.Llm.LlmErrorPresenter.ToUserMessage("x");

        await delivery.PersistLlmErrorAsync("x", CancellationToken.None);

        await this.client.Received(1).OnError(Arg.Is<AgentErrorMessage>(e => e.Message == expected));
    }

    [Fact]
    public async Task DeliverDoomLoopAsync_EmitsCompleteChunkAndPersists()
    {
        var delivery = this.NewDelivery();

        await delivery.DeliverDoomLoopAsync("stuck in a loop", CancellationToken.None);

        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.IsComplete && m.Text == "stuck in a loop"));
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == "stuck in a loop"));
        var saved = await this.store.GetMessagesAsync("chan-1");
        Assert.Contains(saved, m => m.Content == "stuck in a loop");
    }

    [Fact]
    public async Task Attribution_ToolOnlyRoundThenTextRecord_PatchesTextRecord()
    {
        var delivery = this.NewDelivery();
        // tool-only round (recordId null) buffers entries as "before"
        delivery.RecordRoundTools(null, [new ToolCallSummaryEntry("grep", "{}", true, "after")]);
        // a later text record gets the buffered "before" entry attributed to it
        var textRecordId = await this.store.SaveMessageAsync("assistant", "chan-1", "assistant", "answer", DateTimeOffset.UtcNow);
        delivery.RecordRoundTools(textRecordId, []);

        await delivery.FlushAttributionPatchesAsync(CancellationToken.None);

        var saved = await this.store.GetMessagesAsync("chan-1");
        var rec = Assert.Single(saved, m => m.Content == "answer");
        Assert.False(string.IsNullOrEmpty(rec.ToolCalls));
        Assert.Contains("grep", rec.ToolCalls);
    }

    [Fact]
    public async Task DeliverFinalResponse_StreamingMode_CompletesAndPersists()
    {
        var delivery = this.NewDelivery(proactive: false);
        var session = new AgentSession("conv-x");

        await delivery.DeliverFinalResponseAsync(session, "final answer", instructionText: null, usage: null, sequenceNumber: 7, messageId: "mid-1", CancellationToken.None);

        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.IsComplete && m.SequenceNumber == 7 && m.Text == string.Empty));
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.MessageId == "mid-1" && m.FullText == "final answer"));
        await this.client.DidNotReceive().OnScheduledTaskComplete(Arg.Any<ScheduledTaskCompleteMessage>());
        var saved = await this.store.GetMessagesAsync("chan-1");
        Assert.Contains(saved, m => m.Content == "final answer" && m.Role == "assistant");
    }

    [Fact]
    public async Task DeliverFinalResponse_ProactiveMode_UsesScheduledTaskCompleteNoStreaming()
    {
        var delivery = this.NewDelivery(proactive: true);
        var session = new AgentSession("conv-x");

        await delivery.DeliverFinalResponseAsync(session, "task result", instructionText: "do the thing", usage: null, sequenceNumber: 0, messageId: "mid-2", CancellationToken.None);

        await this.client.Received(1).OnScheduledTaskComplete(Arg.Is<ScheduledTaskCompleteMessage>(
            m => m.ResponseText == "task result" && m.InstructionText == "do the thing"));
        await this.client.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());

        // A proactive turn's own text reached nobody — only send_message does that — so it is
        // persisted Internal rather than shown in the chat UI as something the user received.
        var visible = await this.store.GetMessagesAsync("chan-1");
        Assert.DoesNotContain(visible, m => m.Content == "task result");
        var all = await this.store.GetMessagesAsync("chan-1", visibility: MessageVisibility.All);
        Assert.Contains(all, m => m.Content == "task result" && m.Category == MessageCategory.Internal);
    }

    [Fact]
    public async Task DeliverFinalResponse_BargeInBeforeSave_PersistsSpokenTextAndClears()
    {
        var delivery = this.NewDelivery(proactive: false);
        var session = new AgentSession("conv-x");
        session.MarkInterrupted("partial spoken…");

        await delivery.DeliverFinalResponseAsync(session, "the full unspoken answer", instructionText: null, usage: null, sequenceNumber: 0, messageId: "mid-3", CancellationToken.None);

        var saved = await this.store.GetMessagesAsync("chan-1");
        // The persisted content is the spoken (interrupted) text, not the full text.
        Assert.Contains(saved, m => m.Content == "partial spoken…");
        Assert.DoesNotContain(saved, m => m.Content == "the full unspoken answer");
        Assert.Null(session.InterruptedPlayedText); // cleared
    }

    private static TurnResponseDelivery Durable(OutboxHarness h, bool proactive = false, bool isVoice = false) =>
        new(Substitute.For<IAgentHubClient>(), h.Store, h.Outbox, new TurnDeliveryTarget("reply-conv", "chan-1", "corr-1", proactive, isVoice), NullLogger.Instance);

    private static TurnResponseDelivery Voice(OutboxHarness h, IAgentHubClient client, ReplyObligation? obligation = null, CancellationToken generation = default) =>
        new(client, h.Store, h.Outbox, new TurnDeliveryTarget("reply-conv", "chan-1", "corr-1", UseProactiveDelivery: false, IsVoice: true), NullLogger.Instance)
        {
            GenerationToken = generation,
            Obligation = obligation,
        };

    [Fact]
    public async Task Dispose_AVoiceReplyLeftOpenByAFailedTurn_IsEndedWithAnEmptyCompletion()
    {
        await using var h = new OutboxHarness();
        var client = Substitute.For<IAgentHubClient>();
        var delivery = Voice(h, client);
        await delivery.DeliverPreToolTextAsync("Logging that set.", CancellationToken.None);

        await delivery.DisposeAsync();
        await delivery.DisposeAsync();

        await client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == string.Empty && !m.IsThinking));
    }

    [Fact]
    public async Task Dispose_AnAbortedVoiceTurn_SendsACompletionMarkedAborted()
    {
        await using var h = new OutboxHarness();
        var client = Substitute.For<IAgentHubClient>();
        using var generation = new CancellationTokenSource();
        var delivery = Voice(h, client, generation: generation.Token);
        await delivery.DeliverPreToolTextAsync("Checking.", CancellationToken.None);
        await generation.CancelAsync();

        await delivery.DisposeAsync();

        await client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(
            m => m.IsAborted && m.FullText == string.Empty && m.CorrelationId == "corr-1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndOpenVoiceReply_ADirectedVoiceTurnWithNothingSent_Completes(bool llmError)
    {
        await using var h = new OutboxHarness();
        var client = Substitute.For<IAgentHubClient>();
        var delivery = Voice(h, client, obligation: new ReplyObligation(directed: true, enforced: false));
        if (llmError)
        {
            await delivery.PersistLlmErrorAsync("boom", CancellationToken.None);
        }

        await delivery.EndOpenVoiceReplyAsync();

        await client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == string.Empty && !m.IsAborted));
    }

    [Fact]
    public async Task EndOpenVoiceReply_AnUndirectedTurnWithNothingSent_SendsNothing()
    {
        await using var h = new OutboxHarness();
        var client = Substitute.For<IAgentHubClient>();
        var delivery = Voice(h, client, obligation: new ReplyObligation(directed: false, enforced: true));

        await delivery.EndOpenVoiceReplyAsync();

        await client.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());
    }

    [Fact]
    public async Task Merge_AVoiceMessageIntoAFollowUpTurn_SendsTheRestUnderItsCorrelationId()
    {
        await using var h = new OutboxHarness();
        var client = Substitute.For<IAgentHubClient>();
        var obligation = new ReplyObligation(directed: false, enforced: true);
        var delivery = new TurnResponseDelivery(
            client, h.Store, h.Outbox,
            new TurnDeliveryTarget("reply-conv", "chan-1", "followup-1", UseProactiveDelivery: false, FinalKind: OutboundKind.Followup, BufferStream: true),
            NullLogger.Instance)
        { Obligation = obligation };

        delivery.Merge(obligation, new AgentMessage { ConversationId = "conv-x", ChannelId = "chan-1", Text = "Hi.", Source = AgentMessageSource.User, CorrelationId = "voice-2", IsVoice = true });
        await delivery.StreamChunkAsync("Sure.", 0);
        await delivery.EndOpenVoiceReplyAsync();

        await client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.CorrelationId == "voice-2"));
        await client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.CorrelationId == "voice-2"));
        Assert.Equal("voice-2", obligation.OutcomeCorrelationId);
    }

    [Fact]
    public async Task DeliverFinalResponse_Durable_OneReplyPerCorrelation()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h);

        var first = await delivery.DeliverFinalResponseAsync(new AgentSession("conv-x"), "answer", null, null, 3, "m1", CancellationToken.None);
        var second = await delivery.DeliverFinalResponseAsync(new AgentSession("conv-x"), "answer again", null, null, 4, "m2", CancellationToken.None);

        Assert.Equal(OutboundKind.Reply, Assert.Single(h.Transport.Sent).Kind);
        Assert.True(second.Replayed);
        Assert.Equal("reply:corr-1", (await h.Store.GetOutboxAsync(first.OutboxId!, CancellationToken.None))!.IdempotencyKey);
        Assert.Equal(3, h.Transport.Sent[0].Extra.SequenceNumber);
    }

    [Fact]
    public async Task DeliverPreToolText_Durable_SegmentsAreNumberedAndExposeLastSegment()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h);

        await delivery.DeliverPreToolTextAsync("one", CancellationToken.None);
        var rowId = await delivery.DeliverPreToolTextAsync("two", CancellationToken.None);

        Assert.NotNull(await h.Store.GetOutboxByKeyAsync("segment:corr-1:0", CancellationToken.None));
        Assert.NotNull(await h.Store.GetOutboxByKeyAsync("segment:corr-1:1", CancellationToken.None));
        Assert.Equal(rowId, delivery.LastSegment!.MessageRowId);
        Assert.All(h.Transport.Sent, e => Assert.True(e.Extra.IsThinking));
    }

    [Fact]
    public async Task PersistLlmError_Durable_NoticeViaOnErrorStoredAsSystem()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h);

        var result = await delivery.PersistLlmErrorAsync("HTTP 400: raw", CancellationToken.None);

        var envelope = Assert.Single(h.Transport.Sent);
        Assert.Equal(OutboundKind.Notice, envelope.Kind);
        Assert.Equal(ErrorCodes.LlmError, envelope.Extra.ErrorCode);
        Assert.Equal("HTTP 400: raw", envelope.ErrorDetail);
        var stored = await h.MessageAsync("chan-1", result.MessageRowId!.Value);
        Assert.Equal(MessageCategory.System, stored.Category);
        Assert.StartsWith("LLM Error: ", stored.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("raw", (await h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.ExtraJson ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeliverFinalResponse_DurableProactiveMode_TaskRecordKeyedByRun()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h, proactive: true);

        using (RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "scheduled", null)))
        {
            await delivery.DeliverFinalResponseAsync(new AgentSession("scheduled-t1"), "report", "do it", null, 0, "m1", CancellationToken.None);
        }

        var envelope = Assert.Single(h.Transport.Sent);
        Assert.Equal(OutboundKind.TaskRecord, envelope.Kind);
        Assert.Equal("do it", envelope.Extra.InstructionText);
        Assert.NotNull(await h.Store.GetOutboxByKeyAsync("task:run_t1", CancellationToken.None));
    }

    [Fact]
    public async Task DeliverFinalResponse_DurableFollowup_KeyedBySourceInConversationScope()
    {
        await using var h = new OutboxHarness();
        var delivery = new TurnResponseDelivery(
            Substitute.For<IAgentHubClient>(), h.Store, h.Outbox,
            new TurnDeliveryTarget("reply-conv", "chan-1", "corr-1", UseProactiveDelivery: false, FinalKind: OutboundKind.Followup, FollowupSourceId: "sa-1"),
            NullLogger.Instance);

        var result = await delivery.DeliverFinalResponseAsync(new AgentSession("conv-x"), "subagent done", null, null, 1, "m1", CancellationToken.None);

        var row = await h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal("followup:sa-1", row!.IdempotencyKey);
        Assert.Equal(OutboundContent.ConversationScope, row.DedupScope);
        Assert.Equal(OutboundKind.Followup, Assert.Single(h.Transport.Sent).Kind);
    }
}