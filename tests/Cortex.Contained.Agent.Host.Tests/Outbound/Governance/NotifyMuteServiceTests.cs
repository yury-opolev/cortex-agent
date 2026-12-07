using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyMuteServiceTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();
    private readonly NotifyMuteService service;

    public NotifyMuteServiceTests()
    {
        this.service = new NotifyMuteService(
            this.h.Store, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyMuteService>.Instance,
            new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance));
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task Add_Topic_NormalizesKeywordsAndRecordsAnEvent()
    {
        MuteRule rule;
        using (RunScope.Begin(new RunProvenance("run_m", AuthorKinds.Main, null, "webchat-default", null)))
        {
            rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Topic, "Weather, RAIN", null, MuteCreators.Bridge, null, null), CancellationToken.None);
        }

        Assert.Equal("rain weather", rule.KeyValue);
        Assert.Null(rule.ExpiresAt);
        Assert.Equal(MuteCreators.Bridge, rule.CreatedBy);
        Assert.Single(await this.h.Store.ListRunAsync("run_m", CancellationToken.None), e => e.Type == EventTypes.NotifyMuteAdded);
    }

    [Fact]
    public async Task Add_Today_ExpiresAtOwnerMidnight()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Task, "t1", "weather", MuteCreators.Chat, 42, MuteDurations.Today), CancellationToken.None);

        Assert.Equal(NotifyTestKit.Winter(0, day: 30), rule.ExpiresAt);
        Assert.Equal(42, rule.SourceMessageRowId);
    }

    [Fact]
    public async Task Add_Week_ExpiresInSevenDays()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Producer, "timer", null, MuteCreators.Chat, null, MuteDurations.Week), CancellationToken.None);

        Assert.Equal(this.h.Time.GetUtcNow().AddDays(7), rule.ExpiresAt);
    }

    [Theory]
    [InlineData("producer", "main")]
    [InlineData("channel", "discord-dm")]
    [InlineData("topic", "a b c d")]
    [InlineData("task", "")]
    public async Task Add_Invalid_Throws(string keyType, string value)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => this.service.AddAsync(new MuteRequest(keyType, value, null, MuteCreators.Bridge, null, null), CancellationToken.None));
    }

    [Fact]
    public async Task Remove_TrueOnceThenFalse()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Task, "t1", null, MuteCreators.Chat, null, null), CancellationToken.None);

        Assert.True(await this.service.RemoveAsync(rule.Id, MuteCreators.Bridge, CancellationToken.None));
        Assert.False(await this.service.RemoveAsync(rule.Id, MuteCreators.Bridge, CancellationToken.None));
        Assert.Empty(await this.service.ListAsync(CancellationToken.None));
    }
}
