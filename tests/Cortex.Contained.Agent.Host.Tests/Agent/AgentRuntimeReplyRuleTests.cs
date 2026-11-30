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
            sessions, this.llm, new ToolRegistry([new NoReplyTool(), this.work, gate], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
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
    public async Task TextWithNoReply_ThenMergedDirectedMessage_BothAnswersSent()
    {
        this.Script(
            () => Calls("Sure, noted.", ("gate", "{}"), ("no_reply", """{"reason":"ack_only"}""")),
            () => Text("Second answer."));

        await this.SendAsync("n1");
        await this.gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await this.SendAsync("n2");
        await this.WaitForPendingAsync();
        this.gateRelease.TrySetResult();

        Assert.Equal(ReplyOutcomes.Replied, Outcome(await this.OutcomeAsync("n1")));
        Assert.Equal(ReplyOutcomes.Merged, Outcome(await this.OutcomeAsync("n2")));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (this.Completes().Count(c => !c.IsThinking) < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(["Sure, noted.", "Second answer."], this.Completes().Where(c => !c.IsThinking).Select(c => c.FullText).ToArray());
        Assert.Equal(2, this.AssistantRows());
    }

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
    public async Task NoReply_InBackgroundTurn_EndsTheTurnAfterOneCallAndSendsNothing()
    {
        this.Script(
            () => Call(null, "no_reply", """{"reason":"other"}"""),
            () => Text("must not be asked for"));

        await this.EnqueueBackgroundAsync();
        await this.WaitForRequestsAsync(1);

        Assert.Single(this.requests);
        Assert.Empty(this.Completes());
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
    public async Task Text_Replied_AndSystemPromptCarriesTheRule()
    {
        this.Script(() => Text("answer"));

        await this.SendAsync("t1");
        var outcome = await this.OutcomeAsync("t1");

        Assert.Equal(ReplyOutcomes.Replied, Outcome(outcome));
        Assert.False((bool)outcome.Payload["nudged"]!);
        Assert.Equal("sent", (string?)outcome.Payload["delivery"]);
        Assert.Equal("answer", Assert.Single(this.Completes()).FullText);
        Assert.Contains("no_reply(reason)", this.requests[0].Messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyThenText_OneNudge_NeverStoredInHistory()
    {
        this.Script(Empty, () => Text("here you go"));

        await this.SendAsync("t2");
        var outcome = await this.OutcomeAsync("t2");

        Assert.Equal(ReplyOutcomes.Replied, Outcome(outcome));
        Assert.True((bool)outcome.Payload["nudged"]!);
        Assert.DoesNotContain(this.requests[0].Messages, m => m.Content == ReplyRule.NudgeText);
        Assert.Contains(this.requests[1].Messages, m => m.Content == ReplyRule.NudgeText);
        Assert.DoesNotContain(this.runtime.GetOrCreateSessionForTest(Conversation).GetHistory(), m => m.Content == ReplyRule.NudgeText);
    }

    [Fact]
    public async Task EmptyTwice_FallbackNotice()
    {
        this.Script(Empty, Empty);

        await this.SendAsync("t3");

        Assert.Equal(ReplyOutcomes.FallbackNotice, Outcome(await this.OutcomeAsync("t3")));
        Assert.Equal(this.options.FallbackNotice, this.Completes()[^1].FullText);
        Assert.Equal(2, this.requests.Count);
    }

    [Fact]
    public async Task SegmentThenSilence_SegmentOnly_NothingMoreSent()
    {
        this.Script(() => Call("Let me check…", "work", "{}"), Empty, Empty);

        await this.SendAsync("t4");

        Assert.Equal(ReplyOutcomes.SegmentOnly, Outcome(await this.OutcomeAsync("t4")));
        var sent = Assert.Single(this.Completes());
        Assert.True(sent.IsThinking);
    }

    [Fact]
    public async Task NoReply_NothingSent_ReasonRecorded_NoFurtherLlmCall()
    {
        this.Script(() => Call(null, "no_reply", """{"reason":"ack_only"}"""));

        await this.SendAsync("t5");
        var outcome = await this.OutcomeAsync("t5");

        Assert.Equal(ReplyOutcomes.NoReply, Outcome(outcome));
        Assert.Equal("ack_only", (string?)outcome.Payload["reason"]);
        Assert.Empty(this.Completes());
        Assert.Single(this.requests);
    }

    [Fact]
    public async Task TextWithNoReply_TextWins()
    {
        this.Script(() => Call("Sure, noted.", "no_reply", """{"reason":"ack_only"}"""));

        await this.SendAsync("t6");

        Assert.Equal(ReplyOutcomes.Replied, Outcome(await this.OutcomeAsync("t6")));
        var sent = Assert.Single(this.Completes());
        Assert.Equal("Sure, noted.", sent.FullText);
        Assert.False(sent.IsThinking);
        Assert.Single(this.requests);
    }

    [Fact]
    public async Task NudgeRoundTools_NotExecuted_TheirTextBecomesTheReply()
    {
        this.Script(Empty, () => Call("Partial answer.", "work", "{}"));

        await this.SendAsync("t7");

        Assert.Equal(ReplyOutcomes.FallbackText, Outcome(await this.OutcomeAsync("t7")));
        await this.work.DidNotReceive().ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>());
        Assert.Equal("Partial answer.", this.Completes()[^1].FullText);
    }

    [Fact]
    public async Task Voice_UsesVoiceFallbackNotice()
    {
        this.Script(Empty, Empty);

        await this.SendAsync("t8", isVoice: true);

        Assert.Equal(ReplyOutcomes.FallbackNotice, Outcome(await this.OutcomeAsync("t8")));
        Assert.Equal("Done.", this.Completes()[^1].FullText);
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
