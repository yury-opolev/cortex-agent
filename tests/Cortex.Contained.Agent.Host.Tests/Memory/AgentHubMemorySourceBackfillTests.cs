using System.Reflection;
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class AgentHubMemorySourceBackfillTests : IDisposable
{
    private readonly IMemoryCreationTimes times = Substitute.For<IMemoryCreationTimes>();
    private readonly IMemorySourceMatcher matcher = Substitute.For<IMemorySourceMatcher>();
    private readonly MemoryConsolidationService consolidation;
    private readonly TaskCompletionSource listed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MemorySourceBackfillService service;

    public AgentHubMemorySourceBackfillTests()
    {
        var memories = Substitute.For<IMemoryService>();
        this.consolidation = new MemoryConsolidationService(Substitute.For<ILlmClient>(), memories, NullLogger<MemoryConsolidationService>.Instance);
        this.times.ListCreationTimesAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await this.listed.Task;
            return (IReadOnlyList<MemoryCreationTime>)[];
        });
        this.service = new MemorySourceBackfillService(this.times, memories, this.matcher, this.consolidation, TimeProvider.System, NullLogger<MemorySourceBackfillService>.Instance);
    }

    public void Dispose() => this.consolidation.Dispose();

    private static AgentHub Hub(MemorySourceBackfillService? backfill)
    {
        var hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        typeof(AgentHub).GetField("memorySourceBackfill", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hub, backfill);
        return hub;
    }

    [Fact]
    public async Task StartMemorySourceBackfill_Starts_ReturnsRunningDtoAndStatusFollowsJob()
    {
        var hub = Hub(this.service);

        var started = await hub.StartMemorySourceBackfill();
        var polled = await hub.GetMemorySourceBackfillStatus();

        Assert.Equal(MemorySourceBackfillStates.Running, started.State);
        Assert.NotNull(started.StartedAt);
        Assert.Equal(MemorySourceBackfillStates.Running, polled.State);
        this.listed.SetResult();
        await this.service.CurrentJob!;
        var done = await hub.GetMemorySourceBackfillStatus();
        Assert.Equal(MemorySourceBackfillStates.Completed, done.State);
        Assert.NotNull(done.FinishedAt);
        Assert.Null(done.Error);
    }

    [Fact]
    public async Task GetMemorySourceBackfillStatus_NeverStarted_IsIdle()
    {
        var status = await Hub(this.service).GetMemorySourceBackfillStatus();

        Assert.Equal(MemorySourceBackfillStates.Idle, status.State);
    }

    [Fact]
    public async Task StartAndGet_ServiceMissing_ThrowHubException()
    {
        var hub = Hub(null);

        await Assert.ThrowsAsync<HubException>(hub.StartMemorySourceBackfill);
        await Assert.ThrowsAsync<HubException>(hub.GetMemorySourceBackfillStatus);
    }
}
