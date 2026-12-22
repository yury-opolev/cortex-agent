using System.Collections.Concurrent;
using System.Reflection;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

#pragma warning disable CA1001 // The store is disposed in DisposeAsync (IAsyncLifetime).
/// <summary>Every directed message ends with exactly one recorded outcome (spec Part B) — scripted LLM, real store.</summary>
public sealed class AgentRuntimeReplyRuleTests : IAsyncLifetime
{
    private const string Conversation = "webchat-default";

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"reply-rule-{Guid.NewGuid():N}");
    private readonly MessageStore store;
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IAgentTool work = Substitute.For<IAgentTool>();
    private readonly ConcurrentQueue<Func<IAsyncEnumerable<LlmStreamChunk>>> script = new();
    private readonly List<LlmCompletionRequest> requests = [];
    private readonly TaskCompletionSource gateEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource gateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ReplyRuleOptions options = new();
    private readonly AgentMessageChannel queue = new();
    private readonly AgentRuntime runtime;
    private readonly SubagentSessionStore subagents;
    private bool rejectFollowups;

    public AgentRuntimeReplyRuleTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
        this.work.Name.Returns("work");
        this.work.Description.Returns("does work");
        this.work.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        this.work.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok("worked"));
        var gate = Substitute.For<IAgentTool>();
        gate.Name.Returns("gate");
        gate.Description.Returns("blocks until released");
        gate.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        gate.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            this.gateEntered.TrySetResult();
            await this.gateRelease.Task;
            return AgentToolResult.Ok("released");
        });

        this.llm.StreamCompleteAsync(
                Arg.Do<LlmCompletionRequest>(r => { lock (this.requests) { this.requests.Add(r); } }),
                Arg.Any<CancellationToken>())
            .Returns(_ => this.script.TryDequeue(out var next) ? next() : Text("unscripted"));

        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        var activeChannels = new ActiveChannelStore();
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(this.client);
        var accessor = new BridgeClientAccessor(hubContext);
        accessor.SetConnectionId("conn");
        var recorder = new DeliveryRecorder(this.store, TimeProvider.System, NullLogger<DeliveryRecorder>.Instance);
        var transport = new BridgeOutboundTransport(() => accessor.Client, static () => false, static () => new OutboxOptions(), TimeProvider.System);
        var inner = new Outbox(this.store, this.store, transport, static () => new OutboxOptions(), TimeProvider.System, NullLogger<Outbox>.Instance, recorder);
        var outbox = new FollowupRejectingOutbox(inner, () => this.rejectFollowups);
        Directory.CreateDirectory(this.dir);
        this.subagents = new SubagentSessionStore(this.dir, NullLogger<SubagentSessionStore>.Instance);
        var replyOptions = Substitute.For<IOptionsMonitor<ReplyRuleOptions>>();
        replyOptions.CurrentValue.Returns(this.options);
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        this.runtime = new AgentRuntime(
            sessions, this.llm, new ToolRegistry([this.work, gate], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
            this.queue, accessor, activeChannels, Substitute.For<IHttpClientFactory>(), Path.GetTempPath(), this.dir,
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging,
            messageStore: this.store, deliveries: recorder, outbox: outbox, subagentStore: this.subagents,
            replyRuleOptions: replyOptions,
            replyOutcomes: new ReplyOutcomeRecorder(this.store, TimeProvider.System, NullLogger<ReplyOutcomeRecorder>.Instance));
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public async Task DisposeAsync()
    {
        this.gateRelease.TrySetResult();
        await this.runtime.StopProcessingAsync(CancellationToken.None);
        await this.store.DisposeAsync();
        this.subagents.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    // ── script helpers ───────────────────────────────────────────────

    private void Script(params Func<IAsyncEnumerable<LlmStreamChunk>>[] steps)
    {
        foreach (var step in steps)
        {
            this.script.Enqueue(step);
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Text(string text)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ContentDelta = text, IsComplete = true, FinishReason = "stop" };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Empty()
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { IsComplete = true, FinishReason = "stop" };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Error()
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ErrorMessage = "HTTP 500: boom" };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Call(string? text, string tool, string arguments)
    {
        await Task.CompletedTask;
        if (text is not null)
        {
            yield return new LlmStreamChunk { ContentDelta = text };
        }

        yield return new LlmStreamChunk { ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call_1", Name = tool, ArgumentsDelta = arguments }] };
        yield return new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" };
    }

    private Task<SendMessageResult> SendAsync(string correlationId, bool isVoice = false) =>
        this.runtime.HandleMessageAsync(
            new HubInboundMessage
            {
                ConversationId = Conversation,
                ChannelId = Conversation,
                SenderIdHash = "h",
                Text = "hello there",
                Timestamp = DateTimeOffset.UtcNow,
                CorrelationId = correlationId,
                IsVoice = isVoice,
            },
            CancellationToken.None);

    private async Task<EventRecord> OutcomeAsync(string correlationId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            string? id;
            await using (var connection = await this.store.OpenReaderAsync(CancellationToken.None))
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Id FROM Events WHERE IdempotencyKey = @key;";
                cmd.Parameters.AddWithValue("@key", "reply_outcome:" + correlationId);
                id = await cmd.ExecuteScalarAsync() as string;
            }

            if (id is not null)
            {
                return (await this.store.GetAsync(id, CancellationToken.None))!;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"no reply_outcome for {correlationId}");
        return null!;
    }

    private List<ResponseCompleteMessage> Completes() => this.client.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(IAgentHubClient.OnResponseComplete))
        .Select(c => (ResponseCompleteMessage)c.GetArguments()[0]!)
        .ToList();

    private static string? Outcome(EventRecord e) => (string?)e.Payload["outcome"];


    private static async IAsyncEnumerable<LlmStreamChunk> Calls(string? text, params (string Tool, string Arguments)[] calls)
    {
        await Task.CompletedTask;
        if (text is not null)
        {
            yield return new LlmStreamChunk { ContentDelta = text };
        }

        yield return new LlmStreamChunk
        {
            ToolCallDeltas = [.. calls.Select((c, i) => new LlmToolCallDelta { Index = i, Id = $"call_{i}", Name = c.Tool, ArgumentsDelta = c.Arguments })],
        };
        yield return new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" };
    }

    private async Task WaitForPendingAsync()
    {
        var session = this.runtime.GetOrCreateSessionForTest(Conversation);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.PendingMessageCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private int AssistantRows() => this.store.GetMessagesAsync(Conversation, visibility: MessageVisibility.All).GetAwaiter().GetResult()
        .Count(m => m.Role == "assistant");

    [Fact]
    public async Task DirectedMessageMergedIntoSubagentTurn_UpgradesToReplyWithOutcome()
    {
        this.Script(
            () => Calls(null, ("gate", "{}")),
            () => Text("Answer for the owner."));

        await this.queue.EnqueueAsync(new AgentMessage
        {
            ConversationId = Conversation,
            ChannelId = Conversation,
            Text = "worker finished",
            Source = AgentMessageSource.SubagentCompletion,
            CorrelationId = "s1",
        }, CancellationToken.None);
        await this.gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await this.SendAsync("d1");
        await this.WaitForPendingAsync();
        this.gateRelease.TrySetResult();

        var outcome = await this.OutcomeAsync("d1");
        Assert.Equal(ReplyOutcomes.Replied, Outcome(outcome));
        var sent = Assert.Single(this.Completes());
        Assert.Equal("Answer for the owner.", sent.FullText);
        var events = await this.store.ListOperationAsync(await this.OperationOfAsync((string)outcome.Payload["outboxId"]!), CancellationToken.None);
        var row = Assert.Single(events, e => e.Type == EventTypes.DeliveryAttempted);
        Assert.Equal("reply", (string?)row.Payload["kind"]);
    }

    // Stands in for the governance burst/daily rejection: nothing sent, nothing stored, no outbox row.
    private sealed class FollowupRejectingOutbox(IOutbox inner, Func<bool> reject) : IOutbox
    {
        public Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken) =>
            request.Kind == OutboundKind.Followup && reject()
                ? Task.FromResult(new OutboxResult(null, OutboxState.Suppressed, null) { Rejection = "Not sent: notification burst limit reached (12 per minute). Combine messages or try again shortly." })
                : inner.SendAsync(request, cancellationToken);
    }

    [Fact]
    public async Task Followup_RejectedByGovernance_StillConfirmsTheSubagentNotification()
    {
        this.rejectFollowups = true;
        this.subagents.Create(new SubagentTask
        {
            TaskId = "sa-1",
            ParentConversation = Conversation,
            ParentChannel = Conversation,
            Description = "worker",
            Prompt = "do it",
            State = SubagentTaskState.Running,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        this.subagents.TrySetTerminalResult("sa-1", new SubagentExecutionResult(SubagentTaskState.Completed, "done"));
        this.Script(() => Text("The worker finished."));

        await this.queue.EnqueueAsync(new AgentMessage
        {
            ConversationId = Conversation,
            ChannelId = Conversation,
            Text = "worker finished",
            Source = AgentMessageSource.SubagentCompletion,
            CorrelationId = "sa-1",
            SubagentTaskId = "sa-1",
        }, CancellationToken.None);
        await this.WaitForRequestsAsync(1);

        Assert.Empty(this.Completes());
        Assert.Equal(SubagentNotificationState.Delivered, this.subagents.GetById("sa-1")!.NotificationState);
    }

    private async Task EnqueueBackgroundAsync() => await this.queue.EnqueueAsync(new AgentMessage
    {
        ConversationId = Conversation,
        ChannelId = Conversation,
        Text = "worker finished",
        Source = AgentMessageSource.SubagentCompletion,
        CorrelationId = "bg1",
    }, CancellationToken.None);

    private async Task WaitForRequestsAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (this.requests)
            {
                if (this.requests.Count >= count)
                {
                    break;
                }
            }

            await Task.Delay(10);
        }

        // Room for an unwanted extra LLM call or delivery to show up.
        await Task.Delay(500);
    }

    [Fact]
    public async Task DoomLoop_InBackgroundTurn_StopsQuietlyWithoutSpeakingToTheOwner()
    {
        this.Script(
            () => Call(null, "work", "{}"),
            () => Call(null, "work", "{}"),
            () => Call(null, "work", "{}"),
            () => Text("must not be asked for"));

        await this.EnqueueBackgroundAsync();
        await this.WaitForRequestsAsync(3);

        Assert.Equal(3, this.requests.Count);
        Assert.Empty(this.Completes());
        var history = this.runtime.GetOrCreateSessionForTest(Conversation).GetHistory();
        var answered = history.Where(m => m.Role == "tool").GroupBy(m => m.ToolCallId).ToDictionary(g => g.Key!, g => g.Count());
        foreach (var call in history.Where(m => m.Role == "assistant").SelectMany(m => m.ToolCalls ?? []).GroupBy(c => c.Id))
        {
            Assert.Equal(call.Count(), answered.GetValueOrDefault(call.Key));
        }
    }

    private void CreateFinishedSubagent(string taskId)
    {
        this.subagents.Create(new SubagentTask
        {
            TaskId = taskId,
            ParentConversation = Conversation,
            ParentChannel = Conversation,
            Description = "worker",
            Prompt = "do it",
            State = SubagentTaskState.Running,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        this.subagents.TrySetTerminalResult(taskId, new SubagentExecutionResult(SubagentTaskState.Completed, "done"));
    }

    private Task EnqueueCompletionAsync(string taskId) => this.queue.EnqueueAsync(new AgentMessage
    {
        ConversationId = Conversation,
        ChannelId = Conversation,
        Text = "worker finished",
        Source = AgentMessageSource.SubagentCompletion,
        CorrelationId = taskId,
        SubagentTaskId = taskId,
    }, CancellationToken.None).AsTask();

    [Fact]
    public async Task DoomLoop_InFollowupTurn_ConfirmsTheCompletionSoItIsNotRedelivered()
    {
        this.CreateFinishedSubagent("sa-3");
        this.Script(() => Call(null, "work", "{}"), () => Call(null, "work", "{}"), () => Call(null, "work", "{}"));

        await this.EnqueueCompletionAsync("sa-3");
        await this.WaitForRequestsAsync(3);

        Assert.Empty(this.Completes());
        Assert.Equal(SubagentNotificationState.Delivered, this.subagents.GetById("sa-3")!.NotificationState);
    }

    [Fact]
    public async Task EmptyFinalText_DirectedTurnThatConsumedACompletion_ConfirmsItSoItIsNotRedelivered()
    {
        this.CreateFinishedSubagent("sa-4");
        this.Script(() => Call(null, "gate", "{}"), Empty);

        await this.SendAsync("t10");
        await this.gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await this.EnqueueCompletionAsync("sa-4");
        await this.WaitForPendingAsync();
        this.gateRelease.TrySetResult();

        Assert.Equal(ReplyOutcomes.Empty, Outcome(await this.OutcomeAsync("t10")));
        Assert.Equal(SubagentNotificationState.Delivered, this.subagents.GetById("sa-4")!.NotificationState);
    }

    [Fact]
    public async Task SegmentThenEmptyFinalText_DirectedTurn_RecordsSegmentOnly()
    {
        this.Script(() => Call("Let me check…", "work", "{}"), Empty);

        await this.SendAsync("t11");

        Assert.Equal(ReplyOutcomes.SegmentOnly, Outcome(await this.OutcomeAsync("t11")));
    }

    [Fact]
    public async Task DoomLoop_InDirectedTurn_StillTellsTheOwner()
    {
        this.Script(
            () => Call(null, "work", "{}"),
            () => Call(null, "work", "{}"),
            () => Call(null, "work", "{}"));

        await this.SendAsync("dl1");
        await this.WaitForRequestsAsync(3);

        Assert.Contains(this.Completes(), c => c.FullText.Contains("stuck in a loop", StringComparison.Ordinal));
    }

    private async Task<string> OperationOfAsync(string outboxId) =>
        (await this.store.GetOutboxAsync(outboxId, CancellationToken.None))!.OperationId;
    // ── tests ───────────────────────────────────────────────────────

    [Fact]
    public async Task Text_Replied()
    {
        this.Script(() => Text("answer"));

        await this.SendAsync("t1");
        var outcome = await this.OutcomeAsync("t1");

        Assert.Equal(ReplyOutcomes.Replied, Outcome(outcome));
        Assert.Equal("sent", (string?)outcome.Payload["delivery"]);
        Assert.Equal("answer", Assert.Single(this.Completes()).FullText);
        Assert.DoesNotContain("no_reply", this.requests[0].Messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyFinalText_DirectedTurn_SendsNothingAndRecordsEmpty()
    {
        this.Script(Empty, () => Text("must not be asked for"));

        await this.SendAsync("t2");
        var outcome = await this.OutcomeAsync("t2");

        Assert.Equal(ReplyOutcomes.Empty, Outcome(outcome));
        Assert.Null(outcome.Payload["outboxId"]);
        Assert.Empty(this.Completes());
        Assert.Single(this.requests);
    }

    [Fact]
    public async Task ToolThenEmptyFinalText_DirectedTurn_OneRoundAfterTheToolsAndNothingSent()
    {
        this.Script(() => Call(null, "work", "{}"), Empty, () => Text("must not be asked for"));

        await this.SendAsync("t3");

        Assert.Equal(ReplyOutcomes.Empty, Outcome(await this.OutcomeAsync("t3")));
        Assert.Empty(this.Completes());
        Assert.Equal(2, this.requests.Count);
    }

    [Fact]
    public async Task SegmentThenToolThenEmptyFinalText_VoiceTurn_EndsTheReplyWithOneEmptyFinalAndNoExtraRow()
    {
        this.Script(() => Call("Logging that set.", "work", "{}"), Empty);

        await this.SendAsync("v1", isVoice: true);
        var outcome = await this.OutcomeAsync("v1");

        Assert.Equal(ReplyOutcomes.SegmentOnly, Outcome(outcome));
        var completes = this.Completes();
        Assert.Equal(2, completes.Count);
        Assert.True(completes[0].IsThinking);
        Assert.Equal("Logging that set.", completes[0].FullText);
        Assert.False(completes[1].IsThinking);
        Assert.Equal(string.Empty, completes[1].FullText);
        Assert.Equal(1, this.AssistantRows());
    }

    [Fact]
    public async Task SegmentThenToolThenEmptyFinalText_TextChannelTurn_SendsNoEmptyFinal()
    {
        this.Script(() => Call("Logging that set.", "work", "{}"), Empty);

        await this.SendAsync("v2");
        await this.OutcomeAsync("v2");

        var sent = Assert.Single(this.Completes());
        Assert.True(sent.IsThinking);
    }

    [Fact]
    public async Task ToolThenEmptyFinalText_TimerRun_OneRoundAfterTheToolsAndNothingSent()
    {
        this.Script(() => Call(null, "work", "{}"), Empty, () => Text("must not be asked for"));

        await this.queue.EnqueueAsync(new AgentMessage
        {
            ConversationId = Conversation,
            ChannelId = Conversation,
            Text = "rest over",
            Source = AgentMessageSource.SessionTimer,
            CorrelationId = "tm1",
        }, CancellationToken.None);
        await this.WaitForRequestsAsync(2);

        Assert.Equal(2, this.requests.Count);
        Assert.Empty(this.Completes());
    }

    [Fact]
    public async Task LlmError_ErrorNotice()
    {
        this.Script(Error);

        await this.SendAsync("t9");

        Assert.Equal(ReplyOutcomes.ErrorNotice, Outcome(await this.OutcomeAsync("t9")));
    }

    [Fact]
    public async Task MergedDirectedMessage_OneOutcomePerMessage()
    {
        this.Script(() => Call(null, "gate", "{}"), () => Text("Both answered."));

        await this.SendAsync("m1");
        await this.gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await this.SendAsync("m2");
        var session = this.runtime.GetOrCreateSessionForTest(Conversation);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.PendingMessageCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        this.gateRelease.TrySetResult();

        Assert.Equal(ReplyOutcomes.Replied, Outcome(await this.OutcomeAsync("m1")));
        var merged = await this.OutcomeAsync("m2");
        Assert.Equal(ReplyOutcomes.Merged, Outcome(merged));
        Assert.Equal("m1", (string?)merged.Payload["into"]);
    }
}
#pragma warning restore CA1001
