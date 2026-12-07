using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>A user turn exposes its stored message id to tools and to memory extraction.</summary>
public sealed class AgentRuntimeMemorySourceTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly string tempDir;
    private readonly Cortex.Contained.Agent.Host.Storage.MessageStore messageStore;
    private readonly IAgentHubClient caller;
    private readonly ILlmClient llm;
    private readonly AgentRuntime runtime;
    private long? toolSawUserMessageRowId;

    public AgentRuntimeMemorySourceTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), $"agent-memsrc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(this.tempDir);
        this.messageStore = new Cortex.Contained.Agent.Host.Storage.MessageStore(Path.Combine(this.tempDir, "messages.db"), NullLogger<Cortex.Contained.Agent.Host.Storage.MessageStore>.Instance);

        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        this.llm = Substitute.For<ILlmClient>();

        var probe = Substitute.For<IAgentTool>();
        probe.Name.Returns("probe");
        probe.Description.Returns("Records the run scope");
        probe.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        probe.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                this.toolSawUserMessageRowId = RunScope.Current?.UserMessageRowId;
                return new AgentToolResult { Success = true, Content = "ok" };
            });

        var activeChannelStore = new ActiveChannelStore();
        var toolRegistry = new ToolRegistry([probe], activeChannelStore, NullLogger<ToolRegistry>.Instance);

        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        var bridgeAccessor = new BridgeClientAccessor(hubContext);
        this.caller = Substitute.For<IAgentHubClient>();
        hubClients.Client(Arg.Any<string>()).Returns(this.caller);
        bridgeAccessor.SetConnectionId("test-conn");

        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());

        var consolidation = new MemoryConsolidationService(this.llm, Substitute.For<IMemoryService>(), NullLogger<MemoryConsolidationService>.Instance);
        var extraction = new MemoryExtractionService(this.llm, Substitute.For<IEmbeddingService>(), consolidation, NullLogger<MemoryExtractionService>.Instance);

        this.runtime = new AgentRuntime(
            sessions,
            this.llm,
            toolRegistry,
            sessionConfig,
            new AgentMessageChannel(),
            bridgeAccessor,
            activeChannelStore,
            Substitute.For<IHttpClientFactory>(),
            this.tempDir,
            this.tempDir,
            NullLogger<AgentRuntime>.Instance,
            new ModelProvider(),
            imageAging,
            memoryExtraction: extraction,
            messageStore: this.messageStore);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.runtime.StopProcessingAsync(CancellationToken.None);
        await this.messageStore.DisposeAsync();
        try
        {
            Directory.Delete(this.tempDir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public async Task HandleMessageAsync_UserTurn_ToolsAndExtractionSeeStoredMessageIds()
    {
        await this.runtime.StartProcessingAsync(CancellationToken.None);
        var calls = 0;
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1 ? ToolCallStream() : TextStream("Noted."));
        var completed = new TaskCompletionSource();
        this.caller.OnResponseComplete(Arg.Any<ResponseCompleteMessage>()).Returns(_ =>
        {
            completed.TrySetResult();
            return Task.CompletedTask;
        });

        await this.runtime.HandleMessageAsync(
            new HubInboundMessage
            {
                ConversationId = "conv-src",
                ChannelId = "webchat-src",
                SenderIdHash = "hash",
                Text = "My invented favourite colour is teal.",
                Timestamp = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The response-complete callback fires before the assistant row is stored and tagged: poll for the state asserted below.
        var session = this.runtime.GetOrCreateSessionForTest("conv-src");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!session.PeekAllExtractionEntries().Any(e => e.Role == "assistant" && e.SourceRef is not null) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        var stored = await this.messageStore.GetMessagesAsync("webchat-src");
        var userRow = stored.Single(m => m.Role == "user").Id;
        var assistantRow = stored.Last(m => m.Role == "assistant").Id;
        Assert.Equal(userRow, this.toolSawUserMessageRowId);
        var entries = session.PeekAllExtractionEntries();
        Assert.Equal(MemorySources.Message(userRow), entries.Single(e => e.Role == "user").SourceRef);
        Assert.Equal(MemorySources.Message(assistantRow), entries.Single(e => e.Role == "assistant").SourceRef);
    }

    private static async IAsyncEnumerable<LlmStreamChunk> ToolCallStream()
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk
        {
            ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call_1", Name = "probe", ArgumentsDelta = "{}" }],
        };
        yield return new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> TextStream(string content)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ContentDelta = content, IsComplete = true, FinishReason = "stop" };
    }
}
