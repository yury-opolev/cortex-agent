using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>Gated preemption: a held voice turn runs no tool and leaves no trace until it is released.</summary>
public sealed class HeldTurnTests : IAsyncLifetime
{
    private const string Conversation = "discord-voice-default";

    private readonly IAgentHubClient caller = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IAgentTool probe = Substitute.For<IAgentTool>();
    private readonly IMessageStore store = Substitute.For<IMessageStore>();
    private readonly List<CancellationToken> calls = [];
    private readonly AgentRuntime runtime;
    private readonly AgentSession session;

    public HeldTurnTests()
    {
        this.probe.Name.Returns("probe");
        this.probe.Description.Returns("probe");
        this.probe.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        this.probe.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok("ok"));
        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        var activeChannels = new ActiveChannelStore();
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(this.caller);
        var accessor = new BridgeClientAccessor(hubContext);
        accessor.SetConnectionId("conn");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        this.runtime = new AgentRuntime(
            sessions, this.llm, new ToolRegistry([this.probe], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
            new AgentMessageChannel(), accessor, activeChannels, Substitute.For<IHttpClientFactory>(), Path.GetTempPath(), Path.GetTempPath(),
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging, messageStore: this.store);
        this.session = this.runtime.GetOrCreateSessionForTest(Conversation);
        this.session.AddMessage(new LlmMessage { Role = "user", Content = "Hi." });
        this.session.AddMessage(new LlmMessage { Role = "assistant", Content = "Hello." });
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public Task DisposeAsync() => this.runtime.StopProcessingAsync(CancellationToken.None);

    [Fact]
    public async Task HeldTurn_RunsNoTool_AndLeavesNoTrace_UntilReleased_ThenReusesItsCall()
    {
        this.ToolCallThenAnswer();

        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "the held turn's first call started");
        await Task.Delay(100);

        Assert.Equal(2, this.session.MessageCount);
        await this.probe.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default);
        Assert.Empty(this.store.ReceivedCalls());
        Assert.Empty(this.caller.ReceivedCalls());

        await this.SendAsync(HeldTurnAction.Release);
        await Eventually(() => this.Completed, "the released turn answered");

        await this.probe.Received(1).ExecuteAsync("{}", Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>());
        Assert.Equal(2, this.CallCount);
        Assert.Equal("Log a set.", this.session.GetHistory()[2].Content);
    }

    [Fact]
    public async Task DiscardedHeldTurn_CancelsItsCall_AndLeavesNoTrace()
    {
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => this.Record(Hang(call.ArgAt<CancellationToken>(1)), call.ArgAt<CancellationToken>(1)));

        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "the held turn's first call started");
        await this.SendAsync(HeldTurnAction.Discard);

        await Eventually(() => this.calls[0].IsCancellationRequested, "the call was cancelled");
        await Task.Delay(100);
        Assert.Equal(2, this.session.MessageCount);
        await this.probe.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default);
        Assert.Empty(this.store.ReceivedCalls());
        Assert.Empty(this.caller.ReceivedCalls());
    }

    [Fact]
    public async Task ReleasedTurn_WhoseConversationChangedMeanwhile_CallsTheLlmAfresh()
    {
        this.ToolCallThenAnswer();
        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "the held turn's first call started");

        this.session.AppendOrGlueAssistantMessage("(a proactive note)");
        await this.SendAsync(HeldTurnAction.Release);
        await Eventually(() => this.Completed, "the released turn answered");

        Assert.Equal(3, this.CallCount);
        Assert.True(this.calls[0].IsCancellationRequested);
        await this.probe.Received(1).ExecuteAsync("{}", Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>());
    }

    private int CallCount
    {
        get
        {
            lock (this.calls)
            {
                return this.calls.Count;
            }
        }
    }

    private bool Completed => this.caller.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAgentHubClient.OnResponseComplete));

    private void ToolCallThenAnswer()
        => this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var toolRan = call.ArgAt<LlmCompletionRequest>(0).Messages.Any(m => m.Role == "tool");
            return this.Record(!toolRan
                ? Stream(
                    new LlmStreamChunk { ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call_x", Name = "probe", ArgumentsDelta = "{}" }] },
                    new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" })
                : Stream(new LlmStreamChunk { ContentDelta = "Logged.", IsComplete = true, FinishReason = "stop" }), call.ArgAt<CancellationToken>(1));
        });

    private IAsyncEnumerable<LlmStreamChunk> Record(IAsyncEnumerable<LlmStreamChunk> stream, CancellationToken token = default)
    {
        lock (this.calls)
        {
            this.calls.Add(token);
        }

        return stream;
    }

    private Task<SendMessageResult> SendAsync(HeldTurnAction action) => this.runtime.HandleMessageAsync(
        new HubInboundMessage
        {
            ConversationId = Conversation,
            ChannelId = "discord-voice",
            SenderIdHash = "h",
            Text = "Log a set.",
            Timestamp = DateTimeOffset.UtcNow,
            IsVoice = true,
            Held = new HeldTurnRequest { TurnId = "c1", Action = action },
        },
        CancellationToken.None);

    private static async Task Eventually(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(20);
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Stream(params LlmStreamChunk[] chunks)
    {
        await Task.CompletedTask;
        foreach (var chunk in chunks)
        {
            yield return chunk;
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Hang([EnumeratorCancellation] CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        yield break;
    }
}
