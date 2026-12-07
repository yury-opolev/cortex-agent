using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace Cortex.Contained.Agent.Host.Tests;

public class ProactiveMessageDispatcherTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly IHubClients<IAgentHubClient> hubClients;
    private readonly BridgeClientAccessor accessor;
    private readonly MessageStore messageStore;
    private readonly ProactiveMessageDispatcher dispatcher;

    public ProactiveMessageDispatcherTests()
    {
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        this.hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(this.hubClients);
        this.accessor = new BridgeClientAccessor(hubContext);
        this.messageStore = new MessageStore(":memory:", NullLogger<MessageStore>.Instance);
        this.dispatcher = new ProactiveMessageDispatcher(
            this.accessor,
            this.messageStore,
            NullLogger<ProactiveMessageDispatcher>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.messageStore.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private IAgentHubClient SetClient(string connectionId = "conn-1")
    {
        var mockClient = Substitute.For<IAgentHubClient>();
        this.hubClients.Client(connectionId).Returns(mockClient);
        this.accessor.SetConnectionId(connectionId);
        return mockClient;
    }

    [Fact]
    public async Task DispatchAsync_EmptyChannelId_ReturnsError()
    {
        var result = await this.dispatcher.DispatchAsync("", "hello", context: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("channelId is required", result.Error);
    }

    [Fact]
    public async Task DispatchAsync_EmptyText_ReturnsError()
    {
        var result = await this.dispatcher.DispatchAsync("voice-default", "  ", context: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("text is required", result.Error);
    }

    [Fact]
    public async Task DispatchAsync_NoBridgeConnected_ReturnsError()
    {
        var result = await this.dispatcher.DispatchAsync("voice-default", "hello", context: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Bridge is not connected", result.Error);
    }

    [Fact]
    public async Task DispatchAsync_BridgeReturnsFailure_ReturnsErrorWithBridgeReason()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = false, Error = "channel not found" });

        var result = await this.dispatcher.DispatchAsync("voice-default", "hello", context: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("channel not found", result.Error);
    }

    [Fact]
    public async Task DispatchAsync_BridgeThrows_ReturnsError()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Throws(new InvalidOperationException("SignalR pipe broken"));

        var result = await this.dispatcher.DispatchAsync("voice-default", "hello", context: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("SignalR pipe broken", result.Error);
    }

    [Fact]
    public async Task DispatchAsync_Success_CallsBridgeWithCorrectPayload()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true, ConversationId = "conv-9" });

        var result = await this.dispatcher.DispatchAsync("voice-default", "ring ring", context: null, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal("conv-9", result.ConversationId);

        await mockClient.Received(1).OnProactiveMessage(
            Arg.Is<ProactiveMessage>(m =>
                m.ChannelId == "voice-default"
                && m.Text == "ring ring"
                && !string.IsNullOrEmpty(m.CorrelationId)));
    }

    [Fact]
    public async Task DispatchAsync_Success_PersistsToMessageStore()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });

        await this.dispatcher.DispatchAsync("voice-default", "hello", context: null, CancellationToken.None);

        var stored = await this.messageStore.GetMessagesAsync("voice-default", limit: 10);
        var msg = Assert.Single(stored, m => m.Category == MessageCategory.Proactive);
        Assert.Equal("hello", msg.Content);
        Assert.Equal("assistant", msg.Role);
    }

    [Fact]
    public async Task DispatchAsync_Success_UsesContextCorrelationId()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });

        var context = new ToolExecutionContext
        {
            ConversationId = "webchat-default",
            ChannelId = "webchat-default",
            CorrelationId = "corr-X",
        };

        await this.dispatcher.DispatchAsync("voice-default", "hello", context, CancellationToken.None);

        await mockClient.Received(1).OnProactiveMessage(
            Arg.Is<ProactiveMessage>(m => m.CorrelationId == "corr-X"));
    }

    [Fact]
    public async Task DispatchAsync_Success_NoContextCorrelationId_MintsFreshId()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });

        var context = new ToolExecutionContext
        {
            ConversationId = "webchat-default",
            ChannelId = "webchat-default",
            // CorrelationId left null.
        };

        await this.dispatcher.DispatchAsync("voice-default", "hello", context, CancellationToken.None);

        await mockClient.Received(1).OnProactiveMessage(
            Arg.Is<ProactiveMessage>(m => !string.IsNullOrEmpty(m.CorrelationId)));
    }

    [Fact]
    public async Task DispatchAsync_Success_RecordsToContextWhenProvided()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });

        var context = new ToolExecutionContext
        {
            ConversationId = "webchat-default",
            ChannelId = "webchat-default",
        };

        await this.dispatcher.DispatchAsync("voice-default", "hello", context, CancellationToken.None);

        var record = Assert.Single(context.ProactiveMessages.Collected);
        Assert.Equal("voice-default", record.ChannelId);
        Assert.Equal("hello", record.Text);
    }

    [Fact]
    public async Task DispatchAsync_Success_WithNullContext_DoesNotThrow()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });

        var result = await this.dispatcher.DispatchAsync("voice-default", "hello", context: null, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        // Verify the MessageStore write still happened even though context was null.
        var stored = await this.messageStore.GetMessagesAsync("voice-default", limit: 10);
        Assert.Single(stored, m => m.Category == MessageCategory.Proactive);
    }

    [Fact]
    public async Task DispatchAsync_WithAttachments_ForwardsToProactiveMessage()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });
        var attachments = new List<MediaAttachment>
        {
            new() { MimeType = "image/png", FileName = "chart.png", Data = [1, 2, 3] },
        };

        var result = await this.dispatcher.DispatchAsync(
            "discord-dm", "see chart", context: null, CancellationToken.None, attachments);

        Assert.True(result.Success, result.Error);
        await mockClient.Received(1).OnProactiveMessage(
            Arg.Is<ProactiveMessage>(m =>
                m.Attachments != null
                && m.Attachments.Count == 1
                && m.Attachments[0].FileName == "chart.png"));
    }

    [Fact]
    public async Task DispatchAsync_EmptyTextWithAttachments_Succeeds()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });
        var attachments = new List<MediaAttachment>
        {
            new() { MimeType = "image/png", FileName = "chart.png", Data = [1] },
        };

        var result = await this.dispatcher.DispatchAsync(
            "discord-dm", "", context: null, CancellationToken.None, attachments);

        Assert.True(result.Success, result.Error);
    }

    [Fact]
    public async Task DispatchAsync_WithAttachments_PersistsMarkerInHistory()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = true });
        var attachments = new List<MediaAttachment>
        {
            new() { MimeType = "image/png", FileName = "chart.png", Data = [1] },
        };

        await this.dispatcher.DispatchAsync(
            "discord-dm", "see chart", context: null, CancellationToken.None, attachments);

        var stored = await this.messageStore.GetMessagesAsync("discord-dm", limit: 10);
        var msg = Assert.Single(stored, m => m.Category == MessageCategory.Proactive);
        Assert.Contains("chart.png", msg.Content);
    }

    [Fact]
    public async Task DispatchAsync_BridgeFailure_DoesNotPersistOrRecord()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>())
            .Returns(new ProactiveMessageResult { Success = false, Error = "nope" });

        var context = new ToolExecutionContext
        {
            ConversationId = "webchat-default",
            ChannelId = "webchat-default",
        };

        await this.dispatcher.DispatchAsync("voice-default", "hello", context, CancellationToken.None);

        var stored = await this.messageStore.GetMessagesAsync("voice-default", limit: 10);
        Assert.DoesNotContain(stored, m => m.Category == MessageCategory.Proactive);
        Assert.Empty(context.ProactiveMessages.Collected);
    }

    [Fact]
    public async Task DispatchAsync_SameToolCallTwice_SendsOnceAndRecordsOnce()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });
        var context = new ToolExecutionContext { ConversationId = "webchat-default", ChannelId = "webchat-default", ToolCallId = "call_1", ToolRound = 2 };

        using (RunScope.Begin(new RunProvenance("run_p", AuthorKinds.Main, null, "webchat-default", null)))
        {
            Assert.True((await this.dispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None)).Success);
            Assert.True((await this.dispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None)).Success);
        }

        await mockClient.Received(1).OnProactiveMessage(Arg.Any<ProactiveMessage>());
        Assert.Single(context.ProactiveMessages.Collected);
        Assert.NotNull(await this.messageStore.GetOutboxByKeyAsync("proactive:run_p:2:call_1", CancellationToken.None));
    }

    [Fact]
    public async Task DispatchAsync_BridgeThrows_UnconfirmedButRecordedForInjection()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Throws(new InvalidOperationException("pipe broken"));
        var context = new ToolExecutionContext { ConversationId = "webchat-default", ChannelId = "webchat-default" };

        var result = await this.dispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed);
        Assert.Contains("Delivery unconfirmed", result.Error, StringComparison.Ordinal);
        Assert.Single(context.ProactiveMessages.Collected);
    }

    [Fact]
    public async Task DispatchAsync_GreetingKind_KeyedByRunAndTargetChannel()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });

        using (RunScope.Begin(new RunProvenance("run_g", AuthorKinds.Main, null, "webchat-default", null)))
        {
            await this.dispatcher.DispatchAsync("voice-default", "Continuing here", context: null, CancellationToken.None, kind: OutboundKind.Greeting);
        }

        var row = await this.messageStore.GetOutboxByKeyAsync("greeting:run_g:voice-default", CancellationToken.None);
        Assert.Equal(OutboundKind.Greeting, row!.Kind);
    }
}