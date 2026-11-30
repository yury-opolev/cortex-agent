using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

/// <summary>A directed turn's reply is an outbox row whose payload is stored before the Bridge call.</summary>
#pragma warning disable CA1001 // xUnit disposes through IAsyncLifetime.DisposeAsync (Task-returning, so it cannot also be IAsyncDisposable).
public sealed class AgentRuntimeOutboxTests : IAsyncLifetime
#pragma warning restore CA1001
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"runtime-outbox-{Guid.NewGuid():N}");
    private readonly MessageStore store;
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly AgentRuntime runtime;

    public AgentRuntimeOutboxTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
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
        var outbox = new Outbox(this.store, this.store, transport, static () => new OutboxOptions(), TimeProvider.System, NullLogger<Outbox>.Instance, recorder);
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        this.runtime = new AgentRuntime(
            sessions, this.llm, new ToolRegistry([], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
            new AgentMessageChannel(), accessor, activeChannels, Substitute.For<IHttpClientFactory>(), Path.GetTempPath(), this.dir,
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging,
            messageStore: this.store, deliveries: recorder, outbox: outbox);
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public async Task DisposeAsync()
    {
        await this.runtime.StopProcessingAsync(CancellationToken.None);
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task DirectedMessage_ReplyIsOutboxRow_PayloadStoredBeforeBridgeCall()
    {
        var storedBeforeSend = false;
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.client.OnResponseComplete(Arg.Any<ResponseCompleteMessage>()).Returns(async _ =>
        {
            storedBeforeSend = (await this.store.GetMessagesAsync("webchat-default")).Any(m => m.Content == "the answer");
            replied.TrySetResult();
        });
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(Answer("the answer"));

        await this.runtime.HandleMessageAsync(new HubInboundMessage
        {
            ConversationId = "webchat-default",
            ChannelId = "webchat-default",
            SenderIdHash = "h",
            Text = "question",
            Timestamp = DateTimeOffset.UtcNow,
            CorrelationId = "corr-a10",
        }, CancellationToken.None);
        await replied.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(storedBeforeSend);
        var row = await this.store.GetOutboxByKeyAsync("reply:corr-a10", CancellationToken.None);
        Assert.Equal(OutboundKind.Reply, row!.Kind);
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Answer(string text)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ContentDelta = text, IsComplete = true, FinishReason = "stop" };
    }
}
