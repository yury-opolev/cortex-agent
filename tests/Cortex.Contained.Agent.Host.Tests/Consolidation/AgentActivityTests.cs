using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class AgentActivityTests : IDisposable
{
    private readonly ITurnActivitySource turns = Substitute.For<ITurnActivitySource>();
    private readonly IOwnerMessageClock owner = Substitute.For<IOwnerMessageClock>();
    private readonly IStorageState storage = Substitute.For<IStorageState>();
    private readonly FakeTimeProvider time = ConsolidationTestKit.Time(30, 4);
    private readonly AgentActivity activity;
    private Action? arrived;
    private int subagents;
    private DateTimeOffset? coding;

    public AgentActivityTests()
    {
        this.turns.SetMessageArrivedCallback(Arg.Do<Action>(callback => this.arrived = callback));
        this.storage.CanServeWithoutWaiting.Returns(true);
        this.activity = new AgentActivity(
            this.turns,
            this.owner,
            () => this.subagents,
            since => this.coding is { } at && at > since,
            () => 20,
            this.time,
            this.storage);
    }

    public void Dispose() => this.activity.Dispose();

    private ValueTask<BusyReason> CheckAsync() => this.activity.CheckAsync(CancellationToken.None);

    [Fact]
    public async Task NothingGoingOn_IsNotBusy()
    {
        Assert.Equal(BusyReason.None, await this.CheckAsync());
    }

    [Fact]
    public async Task EachSignal_HasItsReason()
    {
        this.storage.CanServeWithoutWaiting.Returns(false);
        Assert.Equal(BusyReason.StorageLocked, await this.CheckAsync());
        this.storage.CanServeWithoutWaiting.Returns(true);

        this.turns.TurnsInFlight.Returns(1);
        Assert.Equal(BusyReason.TurnInFlight, await this.CheckAsync());
        this.turns.TurnsInFlight.Returns(0);

        this.turns.PendingMessages.Returns(2);
        Assert.Equal(BusyReason.PendingMessages, await this.CheckAsync());
        this.turns.PendingMessages.Returns(0);

        this.subagents = 1;
        Assert.Equal(BusyReason.SubagentActive, await this.CheckAsync());
        this.subagents = 0;

        this.coding = this.time.GetUtcNow().AddMinutes(-5);
        Assert.Equal(BusyReason.CodingSessionActive, await this.CheckAsync());
        this.coding = null;

        this.turns.LastVoiceActivityAt.Returns(this.time.GetUtcNow().AddMinutes(-5));
        Assert.Equal(BusyReason.VoiceActive, await this.CheckAsync());
    }

    [Theory]
    [InlineData(10, BusyReason.RecentOwnerMessage)]
    [InlineData(30, BusyReason.None)]
    public async Task OwnerMessage_InsideTheQuietPeriod_IsBusy(int minutesAgo, BusyReason expected)
    {
        this.owner.GetLastOwnerMessageAtAsync(Arg.Any<CancellationToken>()).Returns(this.time.GetUtcNow().AddMinutes(-minutesAgo));

        Assert.Equal(expected, await this.CheckAsync());
    }

    [Fact]
    public void ArrivingMessage_CancelsTheCurrentInterruptToken_AndANewOneIsFresh()
    {
        var before = this.activity.InterruptToken;

        this.arrived!.Invoke();

        Assert.True(before.IsCancellationRequested);
        Assert.False(this.activity.InterruptToken.IsCancellationRequested);
    }
}
