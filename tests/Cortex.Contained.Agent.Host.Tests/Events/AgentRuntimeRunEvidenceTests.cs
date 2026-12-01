using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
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

namespace Cortex.Contained.Agent.Host.Tests.Events;

/// <summary>A subagent-completion turn cites its own tool evidence and the subagent's through the real recorder.</summary>
public sealed class AgentRuntimeRunEvidenceTests : IAsyncLifetime
{
    private readonly AgentRuntime runtime;
    private readonly AgentMessageChannel messageChannel = new();
    private readonly SubagentEvidenceIndex subagents = new();
    private readonly TaskCompletionSource<IReadOnlyList<string>> cited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int round;
    private int ids;

    public AgentRuntimeRunEvidenceTests()
    {
        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        var activeChannelStore = new ActiveChannelStore();
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(Substitute.For<IAgentHubClient>());
        var bridgeAccessor = new BridgeClientAccessor(hubContext);
        bridgeAccessor.SetConnectionId("test-conn");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());

        var probe = Substitute.For<IAgentTool>();
        probe.Name.Returns("run_command");
        probe.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok("probed"));
        var ingest = Substitute.For<IAgentTool>();
        ingest.Name.Returns("memory_ingest");
        ingest.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            this.cited.TrySetResult(MemorySources.CurrentTurn());
            return AgentToolResult.Ok("stored");
        });

        var log = Substitute.For<IEventLog>();
        log.AppendAsync(Arg.Any<EventDraft>(), Arg.Any<CancellationToken>()).Returns(_ => $"ev_{Interlocked.Increment(ref this.ids):D3}");
        var recorder = new ToolEventRecorder(log, new ToolEventPayloads(new KnownSecrets()), NullLogger<ToolEventRecorder>.Instance, subagentEvidence: this.subagents);
        var registry = new ToolRegistry([probe, ingest], activeChannelStore, NullLogger<ToolRegistry>.Instance, eventRecorder: recorder);

        var llm = Substitute.For<ILlmClient>();
        llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => this.NextRound());

        this.runtime = new AgentRuntime(
            sessions, llm, registry, sessionConfig, this.messageChannel,
            bridgeAccessor, activeChannelStore, Substitute.For<IHttpClientFactory>(),
            Path.GetTempPath(), Path.GetTempPath(), NullLogger<AgentRuntime>.Instance,
            new ModelProvider(), imageAging, messageStore: Substitute.For<IMessageStore>(), subagentEvidence: this.subagents);
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public async Task DisposeAsync() => await this.runtime.StopProcessingAsync(CancellationToken.None);

    [Fact]
    public async Task SubagentCompletionTurn_ToolThenMemoryIngest_CitesOwnThenSubagentEvidence()
    {
        this.subagents.Add("sa-1", "ev_sub1");
        this.subagents.Add("sa-1", "ev_sub2");

        Assert.True(this.messageChannel.TryEnqueue(new AgentMessage
        {
            ConversationId = "conv",
            ChannelId = "ch",
            Text = "Subagent finished.",
            Source = AgentMessageSource.SubagentCompletion,
            SubagentTaskId = "sa-1",
        }));

        var sources = await this.cited.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["ev_sub1", "ev_sub2", "ev_002"], sources);
    }

    private IAsyncEnumerable<LlmStreamChunk> NextRound() => Interlocked.Increment(ref this.round) switch
    {
        1 => ToolCall("c1", "run_command"),
        2 => ToolCall("c2", "memory_ingest"),
        _ => Reply(),
    };

    private static async IAsyncEnumerable<LlmStreamChunk> ToolCall(string callId, string name)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk
        {
            ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = callId, Name = name, ArgumentsDelta = "{}" }],
            IsComplete = true,
            FinishReason = "tool_calls",
        };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Reply()
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ContentDelta = "done", IsComplete = true, FinishReason = "stop" };
    }
}