using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Cortex.Contained.Contracts.Messages;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class SendMessageGovernanceTests : IDisposable
{
    private static readonly ToolExecutionContext Context = new() { ConversationId = "conv-1", ChannelId = "webchat-default" };

    private readonly IProactiveMessageDispatcher dispatcher = Substitute.For<IProactiveMessageDispatcher>();
    private readonly string sandbox = Path.Combine(Path.GetTempPath(), "cortex-notify-send-" + Guid.NewGuid().ToString("N"));
    private readonly SendMessageTool tool;

    public SendMessageGovernanceTests()
    {
        Directory.CreateDirectory(this.sandbox);
        var channels = new ActiveChannelStore();
        channels.Set(["discord-dm", "webchat-default"]);
        this.tool = new SendMessageTool(channels, this.dispatcher, new AttachmentLoader(this.sandbox));
        this.dispatcher
            .DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>(), Arg.Any<NotifyHints?>())
            .Returns(new ProactiveDispatchResult { Success = true });
    }

    public void Dispose()
    {
        try { Directory.Delete(this.sandbox, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Execute_UrgentWithoutReason_Rejected()
    {
        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"hi","urgent":true}""", Context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("urgentReason", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_ExpiresInMinutesOutOfRange_Rejected()
    {
        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"hi","expiresInMinutes":0}""", Context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("expiresInMinutes must be an integer between 1 and 1440.", result.Error);
    }

    [Fact]
    public async Task Execute_UrgentAndExpiry_PassedToTheDispatcher()
    {
        await this.tool.ExecuteAsync("""{"channel":"discord","text":"Leave now","urgent":true,"urgentReason":"time_critical","expiresInMinutes":20}""", Context, CancellationToken.None);

        await this.dispatcher.Received(1).DispatchAsync(
            "discord-dm",
            "Leave now",
            Arg.Any<ToolExecutionContext?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlyList<MediaAttachment>?>(),
            Arg.Any<OutboundKind>(),
            Arg.Is<NotifyHints?>(n => n != null && n.Urgent && n.UrgentReason == UrgentReasons.TimeCritical && n.ExpiresInMinutes == 20));
    }

    [Fact]
    public async Task Execute_GovernedResult_IsASuccessCarryingTheNote()
    {
        this.dispatcher
            .DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>(), Arg.Any<NotifyHints?>())
            .Returns(new ProactiveDispatchResult { Success = true, Note = "Not sent now (quiet hours 22:00–08:00). Queued as nq_1 for the 08:00 digest. Do not resend." });

        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"Rain"}""", Context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("Not sent now (quiet hours 22:00–08:00). Queued as nq_1 for the 08:00 digest. Do not resend.", result.Content);
    }

    [Theory]
    [InlineData(AuthorKinds.Main, true, true)]
    [InlineData(AuthorKinds.Main, false, false)]
    [InlineData(AuthorKinds.ScheduledTask, true, false)]
    public async Task Dispatcher_OwnerRequested_OnlyForADirectedMainRun(string authorKind, bool directed, bool expected)
    {
        var outbox = Substitute.For<IOutbox>();
        outbox.SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>()).Returns(new OutboxResult("ob_1", OutboxState.Sent, 5));
        var realDispatcher = new ProactiveMessageDispatcher(outbox, NullLogger<ProactiveMessageDispatcher>.Instance);
        var context = new ToolExecutionContext
        {
            ConversationId = "c",
            ChannelId = "webchat-default",
            ToolCallId = "call_1",
            Reply = new ReplyObligation(directed: directed, enforced: true, userMessageRowId: 42),
        };

        using var run = RunScope.Begin(new RunProvenance("run_x", authorKind, authorKind == AuthorKinds.Main ? null : "t1", "webchat-default", null));
        await realDispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None);

        await outbox.Received(1).SendAsync(Arg.Is<OutboundRequest>(r => r.OwnerRequested == expected), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatcher_QueuedResult_IsSuccessWithoutSessionInjection()
    {
        var outbox = Substitute.For<IOutbox>();
        outbox.SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OutboxResult(null, OutboxState.Pending, 5) { Governance = "queued", GovernanceNote = "Queued. Do not resend." });
        var realDispatcher = new ProactiveMessageDispatcher(outbox, NullLogger<ProactiveMessageDispatcher>.Instance);
        var context = new ToolExecutionContext { ConversationId = "c", ChannelId = "webchat-default", ToolCallId = "call_1" };

        var result = await realDispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None, notify: new NotifyHints(true, UrgentReasons.Safety, 15));

        Assert.True(result.Success);
        Assert.Equal("Queued. Do not resend.", result.Note);
        Assert.Empty(context.ProactiveMessages.Collected);
        await outbox.Received(1).SendAsync(
            Arg.Is<OutboundRequest>(r => r.Urgent && r.UrgentReason == UrgentReasons.Safety && r.NotifyExpiresAfter == TimeSpan.FromMinutes(15)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_Delivered_AppendsTheGroundingNote()
    {
        this.dispatcher
            .DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>(), Arg.Any<NotifyHints?>())
            .Returns(new ProactiveDispatchResult { Success = true, GroundingNote = "Grounding: 1 found in this run's data." });

        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"You slept 7h47m"}""", Context, CancellationToken.None);

        Assert.Equal("Message sent successfully Grounding: 1 found in this run's data.", result.Content);
    }
}
