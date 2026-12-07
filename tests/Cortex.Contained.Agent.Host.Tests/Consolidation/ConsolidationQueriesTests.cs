using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ConsolidationQueriesTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly TempMessageStore db = new();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.db.DisposeAsync();

    private Task<string> AppendAsync(string type, int hour) =>
        this.db.Store.AppendAsync(new EventDraft(type, AuthorKinds.System) { Ts = ConsolidationTestKit.Local(29, hour), Payload = new JsonObject { ["n"] = hour } }, CancellationToken.None);

    [Fact]
    public async Task ListByTypes_FiltersTypeAndRange_NewestFirst()
    {
        await this.AppendAsync(EventTypes.ReplyOutcome, 8);
        var later = await this.AppendAsync(EventTypes.ReplyOutcome, 20);
        await this.AppendAsync(EventTypes.NotifyMuteAdded, 9);
        await this.AppendAsync(EventTypes.DigestUpdated, 10);
        await this.AppendAsync(EventTypes.ReplyOutcome, 23);

        var events = await this.db.Store.ListByTypesAsync(
            [EventTypes.ReplyOutcome, EventTypes.NotifyMuteAdded],
            ConsolidationTestKit.Local(29, 0),
            ConsolidationTestKit.Local(29, 22),
            limit: 10,
            CancellationToken.None);

        Assert.Equal(3, events.Count);
        Assert.Equal(later, events[0].Id);
        Assert.Equal(EventTypes.NotifyMuteAdded, events[1].Type);
        Assert.Equal(8, events[2].Payload["n"]!.GetValue<int>());
    }

    [Fact]
    public async Task ListByTypes_NoTypes_IsEmpty()
    {
        Assert.Empty(await this.db.Store.ListByTypesAsync([], ConsolidationTestKit.Local(29, 0), ConsolidationTestKit.Local(30, 0), 10, CancellationToken.None));
    }

    [Fact]
    public async Task LastOwnerMessage_IgnoresAssistantAndInternalRows()
    {
        Assert.Null(await this.db.Store.GetLastOwnerMessageAtAsync(CancellationToken.None));

        await this.db.Store.SaveMessageAsync("owner", "webchat-default", "user", "hi", ConsolidationTestKit.Local(29, 9));
        await this.db.Store.SaveMessageAsync("assistant", "webchat-default", "assistant", "hello", ConsolidationTestKit.Local(29, 10));
        await this.db.Store.SaveMessageAsync("scheduler", "webchat-default", "user", "task instruction", ConsolidationTestKit.Local(29, 11), category: MessageCategory.Internal);

        Assert.Equal(ConsolidationTestKit.Local(29, 9), await this.db.Store.GetLastOwnerMessageAtAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ExternalInbound_IsListedForConsolidation_ButIsNotAnOwnerMessage_AndStaysSeedable()
    {
        await this.db.Store.SaveMessageAsync("coding", "webchat-default", "user", "injected", ConsolidationTestKit.Local(29, 12), category: MessageCategory.External);

        var listed = await this.db.Store.ListConversationMessagesAsync(ConsolidationTestKit.Local(29, 0), ConsolidationTestKit.Local(30, 0), 100, CancellationToken.None);
        var seeding = await this.db.Store.GetMessagesAsync("webchat-default", 10, visibility: MessageVisibility.Seeding, cancellationToken: CancellationToken.None);

        Assert.Equal(MessageCategory.External, Assert.Single(listed).Category);
        Assert.Contains(seeding, m => m.Content == "injected");
        Assert.Null(await this.db.Store.GetLastOwnerMessageAtAsync(CancellationToken.None));
        Assert.Null(await this.db.Store.GetLatestOwnerChannelAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConversationMessages_OfTheDay_AreOwnerAndAssistantRows_ByChannel()
    {
        await this.db.Store.SaveMessageAsync("owner", "webchat-default", "user", "in range", ConsolidationTestKit.Local(29, 9));
        await this.db.Store.SaveMessageAsync("assistant", "webchat-default", "assistant", "reply", ConsolidationTestKit.Local(29, 9, 1));
        await this.db.Store.SaveMessageAsync("owner", "discord-dm", "user", "dm", ConsolidationTestKit.Local(29, 10));
        await this.db.Store.SaveMessageAsync("scheduler", "webchat-default", "user", "internal", ConsolidationTestKit.Local(29, 11), category: MessageCategory.Internal);
        await this.db.Store.SaveMessageAsync("owner", "webchat-default", "user", "next day", ConsolidationTestKit.Local(30, 9));

        var messages = await this.db.Store.ListConversationMessagesAsync(ConsolidationTestKit.Local(29, 0), ConsolidationTestKit.Local(30, 0), 100, CancellationToken.None);

        Assert.Equal(["dm", "in range", "reply"], messages.Select(m => m.Content));
    }
}
