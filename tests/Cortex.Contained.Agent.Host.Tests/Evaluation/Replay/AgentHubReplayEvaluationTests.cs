using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class AgentHubReplayEvaluationTests
{
    private readonly AgentHub hub;

    public AgentHubReplayEvaluationTests()
    {
        this.hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionAborted.Returns(CancellationToken.None);
        this.hub.Context = context;
    }

    [Fact]
    public void AgentHub_ComposesTheReplayEvaluationHub()
    {
        Assert.Contains(typeof(IReplayEvaluationHub), typeof(IAgentHub).GetInterfaces());
    }

    [Fact]
    public async Task ServiceMissing_IsAHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetReplayEvaluation());
        await Assert.ThrowsAsync<HubException>(() => this.hub.FindReplaySessions(new ReplayFindRequestDto()));
        await Assert.ThrowsAsync<HubException>(() => this.hub.ControlReplayEvaluation(new ReplayCommandDto { Action = ReplayActions.Start }));
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetReplayPair(new ReplayPairRequestDto { Index = 0 }));
        await Assert.ThrowsAsync<HubException>(() => this.hub.SubmitReplayChoice(new ReplayChoiceDto(0, "A")));
                await Assert.ThrowsAsync<HubException>(() => this.hub.GetReplaySimulation(new ReplaySimulationRequestDto("s", "S1@m")));
    }
}
