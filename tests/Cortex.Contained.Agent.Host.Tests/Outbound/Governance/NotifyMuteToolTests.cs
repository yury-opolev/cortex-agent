using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyMuteToolTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();
    private readonly NotifyMuteService service;
    private readonly NotifyMuteTool mute;

    public NotifyMuteToolTests()
    {
        this.service = new NotifyMuteService(this.h.Store, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyMuteService>.Instance);
        this.mute = new NotifyMuteTool(this.service, new NotifyRefResolver(this.h.Store, this.h.Store, this.h.Store), id => id == "t1" ? "weather" : null, NotifyTestKit.Paris);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static ToolExecutionContext Directed(bool directed = true) => new()
    {
        ConversationId = "webchat-default",
        ChannelId = "webchat-default",
        Reply = new ReplyObligation(directed: directed, enforced: true, userMessageRowId: 42),
    };

    private static IDisposable Run(string authorKind = AuthorKinds.Main) =>
        RunScope.Begin(new RunProvenance("run_" + authorKind, authorKind, authorKind == AuthorKinds.Main ? null : "x1", "webchat-default", null));

    private async Task<string> TaskDeliveryEventIdAsync()
    {
        using var run = RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1 (\"weather\")"));
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "Rain"), CancellationToken.None);
        return (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None)).First(e => e.Type == EventTypes.DeliveryAttempted).Id;
    }

    [Fact]
    public async Task Mute_TaskScopeFromADeliveryEvent_MutesTheTask()
    {
        var eventId = await this.TaskDeliveryEventIdAsync();
        using var run = Run();

        var result = await this.mute.ExecuteAsync($$"""{"deliveryRef":"{{eventId}}","scope":"task"}""", Directed(), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.StartsWith("Muted task \"weather\" (mr_", result.Content, StringComparison.Ordinal);
        Assert.EndsWith("The task still runs; delete it with schedule_task if it only sends this.", result.Content, StringComparison.Ordinal);
        var rule = Assert.Single(await this.h.Store.ListMuteRulesAsync(CancellationToken.None));
        Assert.Equal("t1", rule.KeyValue);
        Assert.Equal(42, rule.SourceMessageRowId);
        Assert.Equal(MuteCreators.Chat, rule.CreatedBy);
    }

    [Fact]
    public async Task Mute_TopicForToday_NeedsKeywordsAndExpiresAtMidnight()
    {
        using var run = Run();

        var missing = await this.mute.ExecuteAsync("""{"scope":"topic"}""", Directed(), CancellationToken.None);
        var result = await this.mute.ExecuteAsync("""{"scope":"topic","keywords":["Rain","weather"],"duration":"today"}""", Directed(), CancellationToken.None);

        Assert.False(missing.Success);
        Assert.True(result.Success, result.Error);
        Assert.Contains("about \"rain weather\"", result.Content, StringComparison.Ordinal);
        Assert.Contains(" until 2026-11-30 00:00", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mute_ProducerScopeOnATaskDelivery_AsksForTaskScope()
    {
        var eventId = await this.TaskDeliveryEventIdAsync();
        using var run = Run();

        var result = await this.mute.ExecuteAsync($$"""{"deliveryRef":"{{eventId}}","scope":"producer"}""", Directed(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("use scope task", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AuthorKinds.ScheduledTask, true)]
    [InlineData(AuthorKinds.Timer, true)]
    [InlineData(AuthorKinds.Subagent, true)]
    [InlineData(AuthorKinds.Main, false)]
    public async Task Mute_NotADirectedOwnerTurn_Refused(string authorKind, bool directed)
    {
        using var run = Run(authorKind);

        var result = await this.mute.ExecuteAsync("""{"scope":"topic","keywords":["rain"]}""", Directed(directed), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(await this.h.Store.ListMuteRulesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Mute_MainProducedQueuedItem_SuggestsATopicMuteNotTheQueueItem()
    {
        var now = NotifyTestKit.Winter(23);
        var row = new NotifyQueueRow
        {
            Id = EventIds.NewQueueId(),
            IdempotencyKey = "k-main",
            Kind = "proactive",
            ChannelId = "discord-dm",
            ProducerKey = NotifyProducer.MainKey,
            ProducerKind = AuthorKinds.Main,
            Reason = NotifyReasons.QuietHours,
            ReleaseAt = now.AddHours(9),
            ExpiresAt = now.AddHours(20),
            State = NotifyQueueStates.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var message = new MessageRecord { UserId = "assistant", ChannelId = "discord-dm", Role = "assistant", Content = "Rain", Timestamp = now, MessageId = Guid.NewGuid().ToString("N"), Category = Cortex.Contained.Contracts.Hub.MessageCategory.Deferred };
        await this.h.Store.EnqueueNotificationAsync(row, message, CancellationToken.None);
        using var run = Run();

        var result = await this.mute.ExecuteAsync($$"""{"deliveryRef":"{{row.Id}}","scope":"producer"}""", Directed(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("topic", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("nq_", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mute_UnknownReference_Fails()
    {
        using var run = Run();

        var result = await this.mute.ExecuteAsync("""{"deliveryRef":"ev_00000000000000000000000000000000","scope":"task"}""", Directed(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.StartsWith("Unknown delivery reference", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnmuteAndList_RoundTrip()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Task, "t1", "weather", MuteCreators.Chat, null, null), CancellationToken.None);
        await this.h.Store.RecordMuteHitAsync(rule.Id, NotifyTestKit.Winter(11), CancellationToken.None);
        using var run = Run();

        var list = await new NotifyMutesListTool(this.service, NotifyTestKit.Paris).ExecuteAsync("{}", Directed(), CancellationToken.None);
        var unmute = await new NotifyUnmuteTool(this.service).ExecuteAsync($$"""{"ruleId":"{{rule.Id}}"}""", Directed(), CancellationToken.None);
        var again = await new NotifyUnmuteTool(this.service).ExecuteAsync($$"""{"ruleId":"{{rule.Id}}"}""", Directed(), CancellationToken.None);

        Assert.Equal($"{rule.Id} · task \"weather\" · forever · 1 hit(s)", list.Content);
        Assert.Equal($"Removed mute rule {rule.Id}.", unmute.Content);
        Assert.False(again.Success);
    }
}
