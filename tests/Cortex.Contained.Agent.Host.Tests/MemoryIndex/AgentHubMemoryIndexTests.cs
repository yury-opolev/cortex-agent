using System.Reflection;
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class AgentHubMemoryIndexTests
{
    private readonly AgentHub hub;

    public AgentHubMemoryIndexTests()
    {
        this.hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionAborted.Returns(CancellationToken.None);
        this.hub.Context = context;
    }

    [Fact]
    public void MemoryHub_DeclaresGetMemoryIndex()
    {
        Assert.NotNull(typeof(IMemoryHub).GetMethod(nameof(IMemoryHub.GetMemoryIndex)));
        Assert.Contains(typeof(IMemoryHub), typeof(IAgentHub).GetInterfaces());
    }

    [Fact]
    public async Task ServiceMissing_IsAHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetMemoryIndex());
    }

    [Fact]
    public async Task GetMemoryIndex_ReturnsTheOwnerView()
    {
        var store = Substitute.For<IMemoryIndexStore>();
        store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>())
            .Returns(new MemoryIndexVersion(3, "- Health: gym programme", "fp", 4, DateTimeOffset.UnixEpoch, MemoryIndexSources.Nightly));
        typeof(AgentHub).GetField("memoryIndex", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(this.hub, new MemoryIndexControlService(store, TimeProvider.System, NullLogger<MemoryIndexControlService>.Instance));

        var view = await this.hub.GetMemoryIndex();

        Assert.Equal(3, view.Version);
        Assert.Equal("- Health: gym programme", view.Content);
        Assert.Equal(4, view.MemoryCount);
    }
}
