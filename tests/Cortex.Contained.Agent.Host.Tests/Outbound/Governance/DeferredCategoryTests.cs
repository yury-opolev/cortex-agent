using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class DeferredCategoryTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public void TypeFor_Deferred_IsInternalNoteNotMessageSent()
    {
        Assert.Equal(EventTypes.InternalNote, MessageEvents.TypeFor("assistant", MessageCategory.Deferred));
    }

    [Fact]
    public async Task GetMessages_HistoryView_HidesDeferredRows()
    {
        await this.h.Store.SaveMessageAsync("assistant", "discord-dm", "assistant", "queued text", NotifyTestKit.Winter(23), category: MessageCategory.Deferred);

        Assert.Empty(await this.h.Store.GetMessagesAsync("discord-dm"));
        Assert.Single(await this.h.Store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All));
    }
}
