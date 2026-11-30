using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>Each tool call sees its own call id and round (idempotency keys for proactive sends).</summary>
public sealed class AgentRuntimeToolContextTests : IAsyncLifetime
{
    private readonly IAgentHubClient caller = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IAgentTool probe = Substitute.For<IAgentTool>();
    private readonly AgentRuntime runtime;

    public AgentRuntimeToolContextTests()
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
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging);
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public Task DisposeAsync() => this.runtime.StopProcessingAsync(CancellationToken.None);

    [Fact]
    public async Task ToolCall_ContextCarriesCallIdAndRound()
    {
        var calls = 0;
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => ++calls == 1
            ? Stream(
                new LlmStreamChunk { ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call_x", Name = "probe", ArgumentsDelta = "{}" }] },
                new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" })
            : Stream(new LlmStreamChunk { ContentDelta = "done", IsComplete = true, FinishReason = "stop" }));

        await this.runtime.HandleMessageAsync(new HubInboundMessage { ConversationId = "c-ctx", ChannelId = "webchat-default", SenderIdHash = "h", Text = "go", Timestamp = DateTimeOffset.UtcNow }, CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !this.caller.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAgentHubClient.OnResponseComplete)))
        {
            await Task.Delay(25);
        }

        await this.probe.Received(1).ExecuteAsync("{}", Arg.Is<ToolExecutionContext>(c => c.ToolCallId == "call_x" && c.ToolRound == 0), Arg.Any<CancellationToken>());
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Stream(params LlmStreamChunk[] chunks)
    {
        await Task.CompletedTask;
        foreach (var chunk in chunks)
        {
            yield return chunk;
        }
    }
}
