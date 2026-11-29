using System.Text.Json;
using Cortex.Contained.Bridge.Consolidation;
using Cortex.Contained.Bridge.Endpoints;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using NSubstitute.ExceptionExtensions;

namespace Cortex.Contained.Bridge.Tests.Consolidation;

/// <summary>The "Proposed rule changes" card API: authorization, disconnected agents, validation, outcome mapping.</summary>
public sealed class ConsolidationEndpointsTests
{
    private const string ProposalId = "rp_0123456789abcdef0123456789abcdef";

    private readonly IConsolidationAgentClient agent = Substitute.For<IConsolidationAgentClient>();

    private static int StatusOf(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;

    private static JsonElement BodyOf(IResult result)
    {
        var value = result.GetType().GetProperty("Value")!.GetValue(result);
        return JsonSerializer.SerializeToElement(value, value!.GetType(), JsonSerializerOptions.Web);
    }

    [Fact]
    public void AllConsolidationRoutes_RequireAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        app.MapConsolidationEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();

        Assert.Equal(6, endpoints.Count);
        Assert.All(endpoints, endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>()));
    }

    [Fact]
    public async Task ListProposals_AgentDisconnected_Returns503()
    {
        Assert.Equal(503, StatusOf(await ConsolidationEndpoints.ListProposalsAsync(null, null, CancellationToken.None)));
    }

    [Fact]
    public async Task ListProposals_BadState_Returns400WithoutCallingTheAgent()
    {
        Assert.Equal(400, StatusOf(await ConsolidationEndpoints.ListProposalsAsync(this.agent, "all", CancellationToken.None)));
        await this.agent.DidNotReceive().ListProposalsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("x")]
    [InlineData("rp_XYZ")]
    [InlineData("rp_0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("mr_0123456789abcdef0123456789abcdef")]
    public async Task Decide_InvalidId_Returns400(string proposalId)
    {
        Assert.Equal(400, StatusOf(await ConsolidationEndpoints.DecideAsync(this.agent, proposalId, "approve", CancellationToken.None)));
        await this.agent.DidNotReceive().DecideAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("applied", 200)]
    [InlineData("rejected", 200)]
    [InlineData("stale", 409)]
    [InlineData("not_pending", 409)]
    [InlineData("not_found", 404)]
    [InlineData("write_failed", 500)]
    public async Task Decide_OutcomeIsMappedToAStatus(string outcome, int status)
    {
        this.agent.DecideAsync(ProposalId, "approve", Arg.Any<CancellationToken>())
            .Returns(new RuleProposalDecisionResultDto { ProposalId = ProposalId, Outcome = outcome });

        var result = await ConsolidationEndpoints.DecideAsync(this.agent, ProposalId, "approve", CancellationToken.None);

        Assert.Equal(status, StatusOf(result));
        Assert.Equal(outcome, BodyOf(result).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Decide_AgentThrowsHubException_Returns400()
    {
        this.agent.DecideAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new HubException("bad"));

        Assert.Equal(400, StatusOf(await ConsolidationEndpoints.DecideAsync(this.agent, ProposalId, "reject", CancellationToken.None)));
    }

    [Fact]
    public async Task UpdateSettings_NoBody_Returns400()
    {
        Assert.Equal(400, StatusOf(await ConsolidationEndpoints.UpdateSettingsAsync(this.agent, null, CancellationToken.None)));
    }

    [Fact]
    public async Task UpdateSettings_RejectedByAgent_Returns400WithErrors()
    {
        this.agent.UpdateSettingsAsync(Arg.Any<ConsolidationSettingsPatchDto>(), Arg.Any<CancellationToken>())
            .Returns(new ConsolidationSettingsUpdateResultDto { Applied = false, Errors = ["startTime must be before windowEnd."], Settings = new ConsolidationSettingsDto() });

        var result = await ConsolidationEndpoints.UpdateSettingsAsync(this.agent, new ConsolidationSettingsPatchDto { StartTime = "06:00" }, CancellationToken.None);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal("startTime must be before windowEnd.", BodyOf(result).GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task RunNow_NotStarted_Returns409()
    {
        this.agent.RunNowAsync(Arg.Any<CancellationToken>()).Returns(new ConsolidationRunNowResultDto { Started = false, Reason = "already_running" });

        Assert.Equal(409, StatusOf(await ConsolidationEndpoints.RunNowAsync(this.agent, CancellationToken.None)));
    }
}
