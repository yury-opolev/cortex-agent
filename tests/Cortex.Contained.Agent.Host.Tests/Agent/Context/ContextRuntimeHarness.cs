using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

/// <summary>A minimal <see cref="AgentRuntime"/> for context-compiler tests (same graph as CurrentTimeStampRuntimeTests).</summary>
internal static class ContextRuntimeHarness
{
    public static AgentSessionStore Sessions() =>
        new(new SessionConfig(), new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);

    public static AgentRuntime Create(
        ILlmClient llm,
        AgentSessionStore sessions,
        AgentMessageChannel channel,
        IReadOnlyList<IAgentTool>? tools = null,
        OwnerClock? clock = null,
        StateSnapshotBuilder? stateSnapshots = null,
        IConversationDigestStore? digests = null,
        Cortex.Contained.Agent.Host.WorkingMemory.IWorkingMemoryRuntime? workingMemory = null,
        Cortex.Contained.Agent.Host.WorkingMemory.WorkingMemoryTail? workingMemoryTail = null,
        ILogger<AgentRuntime>? logger = null)
    {
        var activeChannelStore = new ActiveChannelStore();
        var toolRegistry = new ToolRegistry(tools ?? [], activeChannelStore, NullLogger<ToolRegistry>.Instance);
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(Substitute.For<IAgentHubClient>());
        var bridgeAccessor = new BridgeClientAccessor(hubContext);
        bridgeAccessor.SetConnectionId("test-conn");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());

        return new AgentRuntime(
            sessions, llm, toolRegistry, new SessionConfig(), channel,
            bridgeAccessor, activeChannelStore, Substitute.For<IHttpClientFactory>(),
            Path.GetTempPath(), Path.GetTempPath(), logger ?? NullLogger<AgentRuntime>.Instance,
            new ModelProvider(), imageAging,
            messageStore: Substitute.For<IMessageStore>(),
            ownerClock: clock,
            stateSnapshots: stateSnapshots,
            digests: digests,
            workingMemory: workingMemory,
            workingMemoryTail: workingMemoryTail);
    }

    public static AgentMessage UserMessage(string conversationId, string text, DateTimeOffset? at = null) => new()
    {
        ConversationId = conversationId,
        ChannelId = "webchat-default",
        Text = text,
        Source = AgentMessageSource.User,
        CorrelationId = Guid.NewGuid().ToString("N"),
        Timestamp = at ?? DateTimeOffset.UtcNow,
    };

    public static async IAsyncEnumerable<LlmStreamChunk> Reply(string content, int promptTokens = 10)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk
        {
            ContentDelta = content,
            IsComplete = true,
            FinishReason = "stop",
            Usage = new LlmTokenUsage { PromptTokens = promptTokens, CompletionTokens = 5, TotalTokens = promptTokens + 5 },
        };
    }

    public static async IAsyncEnumerable<LlmStreamChunk> ToolCall(string toolName, int promptTokens = 10)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk
        {
            ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call-1", Name = toolName, ArgumentsDelta = "{}" }],
            IsComplete = true,
            FinishReason = "tool_calls",
            Usage = new LlmTokenUsage { PromptTokens = promptTokens, CompletionTokens = 5, TotalTokens = promptTokens + 5 },
        };
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail(because);
    }
}
