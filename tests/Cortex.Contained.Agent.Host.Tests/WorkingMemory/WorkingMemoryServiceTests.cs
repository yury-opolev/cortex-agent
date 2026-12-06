using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Agent.Host.Tests.Memory;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Cortex.Contained.Agent.Host.Tests.WorkingMemory.WorkingMemoryTestKit;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryServiceTests
{
    private readonly IWorkingMemoryStore store = Substitute.For<IWorkingMemoryStore>();
    private readonly IWorkingMemoryReflector reflector = Substitute.For<IWorkingMemoryReflector>();
    private readonly FakeTimeProvider time = new(Now);
    private WorkingMemoryOptions options = MindOptions();

    public WorkingMemoryServiceTests()
    {
        this.store.ReadWorkingMemoryInputAsync(Arg.Any<WorkingMemoryInputQuery>(), Arg.Any<CancellationToken>())
            .Returns(new WorkingMemoryInputRows([OwnerRow(11, "zq-owner-words")], [], 11, 21));
        this.store.TryWriteWorkingMemoryAsync(Arg.Any<WorkingMemoryVersion>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        this.reflector.ApplyAsync(Arg.Any<IReadOnlyList<WorkingMemoryThread>>(), Arg.Any<IReadOnlyList<WorkingMemoryExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Updated(MindThread("wm_a", state: "zq-secret-plan")));
    }

    private static MessageRecord OwnerRow(long id, string content) => new()
    {
        Id = id,
        UserId = "u",
        ChannelId = "discord-dm",
        Role = "user",
        Content = content,
        Timestamp = Now.AddMinutes(-1),
    };

    private static WorkingMemoryReflection Updated(params WorkingMemoryThread[] threads) =>
        new(WorkingMemoryOutcome.Updated, threads, threads.Length, new Dictionary<string, int>(), 0, null);

    private static WorkingMemoryTrigger Trigger(string channel = "discord-dm") => new("discord-dm", channel, Guid.NewGuid().ToString("N"), Now);

    private WorkingMemoryService Service(ILogger<WorkingMemoryService>? logger = null) =>
        new(this.store, this.reflector, () => this.options, this.time, logger ?? NullLogger<WorkingMemoryService>.Instance);

    [Fact]
    public void OnTurnCompleted_Disabled_EnqueuesNothing()
    {
        this.options = MindOptions(o => o.Enabled = false);
        var service = this.Service();

        service.OnTurnCompleted(Trigger());

        Assert.False(service.HasPendingUpdates);
    }

    [Theory]
    [InlineData("discord-guild")]
    [InlineData("telegram")]
    public void OnTurnCompleted_NonPrivateChannel_EnqueuesNothing(string channel)
    {
        var service = this.Service();

        service.OnTurnCompleted(Trigger(channel));

        Assert.False(service.HasPendingUpdates);
    }

    [Fact]
    public async Task ExecuteAsync_SeveralQueuedTurns_AreCoalescedIntoOneCall()
    {
        var service = this.Service();
        service.OnTurnCompleted(Trigger());
        service.OnTurnCompleted(Trigger());
        service.OnTurnCompleted(Trigger("voice-default"));
        Assert.True(service.HasPendingUpdates);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await ContextRuntimeHarness.WaitUntilAsync(() => !service.HasPendingUpdates, "the queued turns were never processed");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        await this.reflector.Received(1).ApplyAsync(Arg.Any<IReadOnlyList<WorkingMemoryThread>>(), Arg.Any<IReadOnlyList<WorkingMemoryExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await this.store.Received(1).TryWriteWorkingMemoryAsync(Arg.Is<WorkingMemoryVersion>(v => v.Coalesced == 3), Arg.Is(0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_ReadsFromTheLatestCursors_AndPassesItsThreads()
    {
        var previous = new[] { MindThread("wm_a") };
        this.store.GetLatestWorkingMemoryAsync(Arg.Any<CancellationToken>()).Returns(new WorkingMemoryVersion(4, previous, 10, 20, 1, Now.AddMinutes(-5)));

        var status = await this.Service().UpdateAsync([Trigger()], CancellationToken.None);

        Assert.Equal(WorkingMemoryUpdateStatus.Updated, status);
        await this.store.Received(1).ReadWorkingMemoryInputAsync(
            Arg.Is<WorkingMemoryInputQuery>(q => q.AfterMessageId == 10 && q.AfterEventSeq == 20 && q.NotBefore == Now.AddHours(-12) && q.Channels.Count == 4 && !q.Channels.Contains("discord-guild")),
            Arg.Any<CancellationToken>());
        await this.reflector.Received(1).ApplyAsync(previous, Arg.Is<IReadOnlyList<WorkingMemoryExchange>>(e => e.Count == 1 && e[0].Ref == "msg:11"), Now, Arg.Any<CancellationToken>());
        await this.store.Received(1).TryWriteWorkingMemoryAsync(
            Arg.Is<WorkingMemoryVersion>(v => v.Version == 5 && v.MessageCursor == 11 && v.EventCursor == 21 && v.UpdatedAt == Now),
            4,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_NoExchanges_DoesNotCallTheReflector()
    {
        this.store.ReadWorkingMemoryInputAsync(Arg.Any<WorkingMemoryInputQuery>(), Arg.Any<CancellationToken>())
            .Returns(new WorkingMemoryInputRows([], [], 11, 21));

        var status = await this.Service().UpdateAsync([Trigger()], CancellationToken.None);

        Assert.Equal(WorkingMemoryUpdateStatus.NoExchanges, status);
        await this.reflector.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(WorkingMemoryOutcome.Failed)]
    [InlineData(WorkingMemoryOutcome.InvalidOutput)]
    [InlineData(WorkingMemoryOutcome.Runaway)]
    public async Task UpdateAsync_ReflectorDidNotUpdate_KeepsThePreviousVersion(WorkingMemoryOutcome outcome)
    {
        this.reflector.ApplyAsync(Arg.Any<IReadOnlyList<WorkingMemoryThread>>(), Arg.Any<IReadOnlyList<WorkingMemoryExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new WorkingMemoryReflection(outcome, [], 0, new Dictionary<string, int>(), 0, "x"));

        var status = await this.Service().UpdateAsync([Trigger()], CancellationToken.None);

        Assert.Equal(WorkingMemoryUpdateStatus.Failed, status);
        await this.store.DidNotReceiveWithAnyArgs().TryWriteWorkingMemoryAsync(default!, default, default);
    }

    [Fact]
    public async Task UpdateAsync_Conflict_RetriesOnceWithTheNewerVersion()
    {
        this.store.GetLatestWorkingMemoryAsync(Arg.Any<CancellationToken>()).Returns(
            new WorkingMemoryVersion(1, [], 0, 0, 1, Now),
            new WorkingMemoryVersion(2, [MindThread("wm_b")], 5, 6, 1, Now));
        this.store.TryWriteWorkingMemoryAsync(Arg.Any<WorkingMemoryVersion>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(false, true);

        var status = await this.Service().UpdateAsync([Trigger()], CancellationToken.None);

        Assert.Equal(WorkingMemoryUpdateStatus.Updated, status);
        await this.reflector.Received(2).ApplyAsync(Arg.Any<IReadOnlyList<WorkingMemoryThread>>(), Arg.Any<IReadOnlyList<WorkingMemoryExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await this.store.Received(1).TryWriteWorkingMemoryAsync(Arg.Is<WorkingMemoryVersion>(v => v.Version == 3), 2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_ConflictTwice_GivesUp()
    {
        this.store.TryWriteWorkingMemoryAsync(Arg.Any<WorkingMemoryVersion>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(false);

        var status = await this.Service().UpdateAsync([Trigger()], CancellationToken.None);

        Assert.Equal(WorkingMemoryUpdateStatus.Conflict, status);
        await this.store.Received(2).TryWriteWorkingMemoryAsync(Arg.Any<WorkingMemoryVersion>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_SwitchedOffDuringTheCall_DoesNotWrite()
    {
        this.reflector.ApplyAsync(Arg.Any<IReadOnlyList<WorkingMemoryThread>>(), Arg.Any<IReadOnlyList<WorkingMemoryExchange>>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                this.options = MindOptions(o => o.Enabled = false);
                return Updated(MindThread("wm_a"));
            });

        var status = await this.Service().UpdateAsync([Trigger()], CancellationToken.None);

        Assert.Equal(WorkingMemoryUpdateStatus.Disabled, status);
        await this.store.DidNotReceiveWithAnyArgs().TryWriteWorkingMemoryAsync(default!, default, default);
    }

    [Fact]
    public async Task UpdateAsync_Logs_NeverCarryWorkingMemoryText()
    {
        var logger = new CapturingLogger<WorkingMemoryService>();

        await this.Service(logger).UpdateAsync([Trigger()], CancellationToken.None);

        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("zq-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClearAsync_ClearsTheStoreWithTheReason()
    {
        this.store.ClearWorkingMemoryAsync("owner", Now, Arg.Any<CancellationToken>()).Returns(3);

        Assert.Equal(3, await this.Service().ClearAsync("owner", CancellationToken.None));
    }

    [Fact]
    public async Task WaitForIdleAsync_NothingPending_ReturnsTrueAtOnce()
    {
        Assert.True(await this.Service().WaitForIdleAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task WaitForIdleAsync_StillPendingAtTheTimeout_ReturnsFalse()
    {
        var service = this.Service();
        service.OnTurnCompleted(Trigger());

        Assert.False(await service.WaitForIdleAsync(TimeSpan.Zero, CancellationToken.None));
    }
}
