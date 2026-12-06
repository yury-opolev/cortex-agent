using Cortex.Contained.Bridge.Endpoints;
using Cortex.Contained.Bridge.WorkingMemory;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace Cortex.Contained.Bridge.Tests.WorkingMemory;

/// <summary>The "On Emma's mind" and Experiments API: authorization, disconnected agents, validation, relaying.</summary>
public sealed class WorkingMemoryEndpointsTests
{
    private readonly IWorkingMemoryAgentClient agent = Substitute.For<IWorkingMemoryAgentClient>();

    private static int StatusOf(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;

    private static ExperimentSettingsDto Settings() => new() { WorkingMemory = true, TailPlacement = "after" };

    [Fact]
    public void AllWorkingMemoryRoutes_RequireAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        app.MapWorkingMemoryEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();

        Assert.Equal(4, endpoints.Count);
        Assert.All(endpoints, endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>()));
    }

    [Fact]
    public async Task AgentDisconnected_Returns503()
    {
        Assert.Equal(503, StatusOf(await WorkingMemoryEndpoints.GetAsync(null, CancellationToken.None)));
        Assert.Equal(503, StatusOf(await WorkingMemoryEndpoints.ClearAsync(null, CancellationToken.None)));
        Assert.Equal(503, StatusOf(await WorkingMemoryEndpoints.GetExperimentsAsync(null, CancellationToken.None)));
        Assert.Equal(503, StatusOf(await WorkingMemoryEndpoints.UpdateExperimentsAsync(null, new ExperimentSettingsPatchDto(), CancellationToken.None)));
    }

    [Fact]
    public async Task Get_RelaysTheView()
    {
        this.agent.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkingMemoryViewDto { Available = true, Version = 3 });

        Assert.Equal(200, StatusOf(await WorkingMemoryEndpoints.GetAsync(this.agent, CancellationToken.None)));
    }

    [Fact]
    public async Task Clear_RelaysTheResult()
    {
        this.agent.ClearAsync(Arg.Any<CancellationToken>()).Returns(new WorkingMemoryClearResultDto { DeletedVersions = 2 });

        Assert.Equal(200, StatusOf(await WorkingMemoryEndpoints.ClearAsync(this.agent, CancellationToken.None)));
        await this.agent.Received(1).ClearAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateExperiments_NoBody_Returns400WithoutCallingTheAgent()
    {
        Assert.Equal(400, StatusOf(await WorkingMemoryEndpoints.UpdateExperimentsAsync(this.agent, null, CancellationToken.None)));
        await this.agent.DidNotReceiveWithAnyArgs().UpdateExperimentsAsync(default!, default);
    }

    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 400)]
    public async Task UpdateExperiments_MapsAppliedToTheStatus(bool applied, int status)
    {
        this.agent.UpdateExperimentsAsync(Arg.Any<ExperimentSettingsPatchDto>(), Arg.Any<CancellationToken>())
            .Returns(new ExperimentSettingsUpdateResultDto { Applied = applied, Settings = Settings() });

        Assert.Equal(status, StatusOf(await WorkingMemoryEndpoints.UpdateExperimentsAsync(this.agent, new ExperimentSettingsPatchDto { TailPlacement = "before" }, CancellationToken.None)));
    }
}
