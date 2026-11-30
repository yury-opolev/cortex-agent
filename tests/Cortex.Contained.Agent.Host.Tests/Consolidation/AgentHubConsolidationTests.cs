using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

/// <summary>The hub's <see cref="IConsolidationHub"/> adapter: a missing service or bad input becomes a <see cref="HubException"/>.</summary>
public sealed class AgentHubConsolidationTests
{
    private readonly AgentHub hub;

    public AgentHubConsolidationTests()
    {
        this.hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionAborted.Returns(CancellationToken.None);
        this.hub.Context = context;
    }

    [Fact]
    public void AgentHub_ComposesTheConsolidationHub()
    {
        Assert.Contains(typeof(IConsolidationHub), typeof(IAgentHub).GetInterfaces());
    }

    [Fact]
    public async Task ServiceMissing_IsAHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetConsolidationSettings());
        await Assert.ThrowsAsync<HubException>(() => this.hub.ListRuleProposals(null));
        await Assert.ThrowsAsync<HubException>(() => this.hub.RunConsolidationNow());
    }

    [Theory]
    [InlineData("rp_0123456789abcdef0123456789abcdef", "apply")]
    [InlineData("nope", "approve")]
    public async Task BadDecisionInput_IsAHubException(string proposalId, string decision)
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.DecideRuleProposal(proposalId, decision));
    }

    [Fact]
    public async Task BadListState_IsAHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.ListRuleProposals("all"));
    }
}
