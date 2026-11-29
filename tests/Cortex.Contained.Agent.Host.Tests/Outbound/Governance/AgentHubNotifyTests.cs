using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

/// <summary>The hub's <see cref="INotifyHub"/> adapter: a missing service or bad input becomes a <see cref="HubException"/>.</summary>
public sealed class AgentHubNotifyTests
{
    private readonly AgentHub hub;

    public AgentHubNotifyTests()
    {
        this.hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionAborted.Returns(CancellationToken.None);
        this.hub.Context = context;
    }

    [Fact]
    public async Task GetNotifySettings_ServiceMissing_ThrowsHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetNotifySettings());
    }

    [Fact]
    public async Task ReleaseNotifyQueue_ServiceMissing_ThrowsHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.ReleaseNotifyQueue());
    }

    [Fact]
    public async Task RemoveMuteRule_EmptyId_ThrowsHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.RemoveMuteRule(" "));
    }
}
