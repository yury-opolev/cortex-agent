using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class AgentHubWorkingMemoryTests
{
    private readonly AgentHub hub;

    public AgentHubWorkingMemoryTests()
    {
        this.hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionAborted.Returns(CancellationToken.None);
        this.hub.Context = context;
    }

    [Fact]
    public void AgentHub_ComposesTheWorkingMemoryHub()
    {
        Assert.Contains(typeof(IWorkingMemoryHub), typeof(IAgentHub).GetInterfaces());
    }

    [Fact]
    public async Task ServiceMissing_IsAHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetWorkingMemory());
        await Assert.ThrowsAsync<HubException>(() => this.hub.ClearWorkingMemory());
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetExperimentSettings());
        await Assert.ThrowsAsync<HubException>(() => this.hub.SetExperimentSettings(new ExperimentSettingsPatchDto()));
    }

    [Fact]
    public async Task NullPatch_IsAHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.SetExperimentSettings(null!));
    }
}
