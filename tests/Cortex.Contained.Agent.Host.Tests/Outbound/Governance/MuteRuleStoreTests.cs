using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class MuteRuleStoreTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static MuteRule Rule(string keyType = MuteKeyTypes.Task, string value = "t1", DateTimeOffset? expiresAt = null, long? source = null) =>
        new(EventIds.NewMuteRuleId(), keyType, value) { Label = "weather", CreatedAt = NotifyTestKit.Winter(9), ExpiresAt = expiresAt, SourceMessageRowId = source };

    [Fact]
    public async Task Add_ThenListActive()
    {
        var added = await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None);

        Assert.True(added.Created);
        var active = Assert.Single(await this.h.Store.ListActiveMuteRulesAsync(NotifyTestKit.Winter(10), CancellationToken.None));
        Assert.Equal(added.Rule.Id, active.Id);
        Assert.Equal("weather", active.Label);
    }

    [Fact]
    public async Task Add_SameKeyAgain_RenewsInsteadOfDuplicating()
    {
        var first = await this.h.Store.AddMuteRuleAsync(Rule(expiresAt: NotifyTestKit.Winter(23)), CancellationToken.None);

        var second = await this.h.Store.AddMuteRuleAsync(Rule(expiresAt: null), CancellationToken.None);

        Assert.False(second.Created);
        Assert.Equal(first.Rule.Id, second.Rule.Id);
        Assert.Null(second.Rule.ExpiresAt);
        Assert.Null(Assert.Single(await this.h.Store.ListMuteRulesAsync(CancellationToken.None)).ExpiresAt);
    }

    [Fact]
    public async Task Remove_HidesTheRuleAndAllowsAddingItAgain()
    {
        var added = await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None);

        Assert.True(await this.h.Store.RemoveMuteRuleAsync(added.Rule.Id, NotifyTestKit.Winter(11), CancellationToken.None));
        Assert.False(await this.h.Store.RemoveMuteRuleAsync(added.Rule.Id, NotifyTestKit.Winter(11), CancellationToken.None));
        Assert.Empty(await this.h.Store.ListActiveMuteRulesAsync(NotifyTestKit.Winter(12), CancellationToken.None));
        Assert.True((await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None)).Created);
    }

    [Fact]
    public async Task ListActive_SkipsExpired_ListAllKeepsThem()
    {
        await this.h.Store.AddMuteRuleAsync(Rule(expiresAt: NotifyTestKit.Winter(11)), CancellationToken.None);

        Assert.Empty(await this.h.Store.ListActiveMuteRulesAsync(NotifyTestKit.Winter(12), CancellationToken.None));
        Assert.Single(await this.h.Store.ListMuteRulesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RecordHit_CountsAndStamps()
    {
        var added = await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None);

        await this.h.Store.RecordMuteHitAsync(added.Rule.Id, NotifyTestKit.Winter(12), CancellationToken.None);
        await this.h.Store.RecordMuteHitAsync(added.Rule.Id, NotifyTestKit.Winter(13), CancellationToken.None);

        var rule = await this.h.Store.GetMuteRuleAsync(added.Rule.Id, CancellationToken.None);
        Assert.Equal(2, rule!.HitCount);
        Assert.Equal(NotifyTestKit.Winter(13), rule.LastHitAt);
    }

    [Fact]
    public async Task Purge_KeepsTheRuleButForgetsItsSourceMessage()
    {
        var source = await this.h.Store.SaveMessageAsync("u", "discord-dm", "user", "don't tell me about the weather", NotifyTestKit.Winter(9));
        var added = await this.h.Store.AddMuteRuleAsync(Rule(source: source), CancellationToken.None);

        await this.h.Store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        var rule = await this.h.Store.GetMuteRuleAsync(added.Rule.Id, CancellationToken.None);
        Assert.NotNull(rule);
        Assert.Null(rule.SourceMessageRowId);
    }
}
