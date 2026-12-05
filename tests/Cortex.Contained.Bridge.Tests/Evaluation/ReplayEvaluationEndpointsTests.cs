using System.Text.Json;
using Cortex.Contained.Bridge.Evaluation;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;

namespace Cortex.Contained.Bridge.Tests.Evaluation;

/// <summary>Replay evaluation: validated input, the password again for confirm/start/resume, the grading grant for decrypted pairs.</summary>
public sealed class ReplayEvaluationEndpointsTests
{
    private const string Password = "owner-password";
    private static readonly DateTimeOffset From = new(2026, 11, 30, 10, 30, 0, TimeSpan.Zero);

    private readonly IReplayAgentClient agent = Substitute.For<IReplayAgentClient>();

    public ReplayEvaluationEndpointsTests()
    {
        this.agent.GetAsync(Arg.Any<CancellationToken>()).Returns(new ReplayEvaluationDto { Status = "completed", ReportJson = """{"runId":"r1"}""" });
        this.agent.FindAsync(Arg.Any<ReplayFindRequestDto>(), Arg.Any<CancellationToken>()).Returns(new ReplayEvaluationDto());
        this.agent.ControlAsync(Arg.Any<ReplayCommandDto>(), Arg.Any<CancellationToken>())
            .Returns(new ReplayCommandResultDto { Ok = true, Run = new ReplayEvaluationDto { Status = "running" } });
        this.agent.GetPairAsync(Arg.Any<ReplayPairRequestDto>(), Arg.Any<CancellationToken>()).Returns(new ReplayPairDto { Exists = true, OwnerMessage = "zqowner" });
        this.agent.ChooseAsync(Arg.Any<ReplayChoiceDto>(), Arg.Any<CancellationToken>()).Returns(new ReplayEvaluationDto());
    }

    private static bool Verify(string? password) => password == Password;

    private static int StatusOf(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;

    private static string BodyOf(IResult result) => JsonSerializer.Serialize(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private static ReplaySessionQueryDto Query(string type = "gym", string? conversation = "discord-voice-default", int hours = 2, string? topic = null) =>
        new(type, conversation, From, From.AddHours(hours), topic);

    [Fact]
    public void Routes_RequireAuthorization_PasswordRoutesAndPairRoutesAreRateLimited()
    {
        var app = WebApplication.CreateBuilder().Build();
        app.MapReplayEvaluationEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToList();

        Assert.Equal(13, endpoints.Count);
        Assert.All(endpoints, e => Assert.NotNull(e.Metadata.GetMetadata<IAuthorizeData>()));
        string? Policy(string route) => endpoints.Single(e => e.RoutePattern.RawText == route).Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        Assert.Equal("reauth", Policy("/api/tenants/{tenantId}/eval/replay/confirm"));
        Assert.Equal("reauth", Policy("/api/tenants/{tenantId}/eval/replay/start"));
        Assert.Equal("reauth", Policy("/api/tenants/{tenantId}/eval/replay/resume"));
        Assert.Equal("eval-grading", Policy("/api/tenants/{tenantId}/eval/replay/pairs/{index:int}"));
        Assert.Equal("eval-grading", Policy("/api/tenants/{tenantId}/eval/replay/pairs/open"));
        Assert.Equal("eval-grading", Policy("/api/tenants/{tenantId}/eval/replay/pairs/{index:int}/choice"));
        Assert.Equal("eval-grading", Policy("/api/tenants/{tenantId}/eval/replay/calibration/submit"));
        Assert.Equal("reauth", Policy("/api/tenants/{tenantId}/eval/replay/simulate"));
        Assert.Equal("eval-grading", Policy("/api/tenants/{tenantId}/eval/replay/simulations/open"));
        Assert.Null(Policy("/api/tenants/{tenantId}/eval/replay"));
    }

    [Fact]
    public async Task Simulate_PasswordAgain_AtMostThreeSessions_RunsInTheBackground()
    {
        Assert.Equal(403, StatusOf(await ReplayEvaluationEndpoints.SimulateAsync(this.agent, Verify, new ReplaySimulateRequest("wrong", ["s1"], null), CancellationToken.None)));
        Assert.Equal(400, StatusOf(await ReplayEvaluationEndpoints.SimulateAsync(this.agent, Verify, new ReplaySimulateRequest(Password, ["s1", "s2", "s3", "s4"], null), CancellationToken.None)));
        await this.agent.DidNotReceive().ControlAsync(Arg.Any<ReplayCommandDto>(), Arg.Any<CancellationToken>());

        Assert.Equal(202, StatusOf(await ReplayEvaluationEndpoints.SimulateAsync(this.agent, Verify, new ReplaySimulateRequest(Password, ["s1"], 150), CancellationToken.None)));
        await this.agent.Received(1).ControlAsync(
            Arg.Is<ReplayCommandDto>(c => c.Action == "simulate" && c.SessionIds.Single() == "s1" && c.BudgetUsd == 150),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OpenSimulation_NeedsTheGrant()
    {
        this.agent.GetSimulationAsync(Arg.Any<ReplaySimulationRequestDto>(), Arg.Any<CancellationToken>()).Returns(new ReplaySimulationDto { Exists = true });

        Assert.Equal(403, StatusOf(await ReplayEvaluationEndpoints.OpenSimulationAsync(this.agent, granted: false, new ReplayOpenSimulationRequest("s1", "S1@m"), CancellationToken.None)));
        await this.agent.DidNotReceive().GetSimulationAsync(Arg.Any<ReplaySimulationRequestDto>(), Arg.Any<CancellationToken>());

        Assert.Equal(200, StatusOf(await ReplayEvaluationEndpoints.OpenSimulationAsync(this.agent, granted: true, new ReplayOpenSimulationRequest("s1", "S1@m"), CancellationToken.None)));
        await this.agent.Received(1).GetSimulationAsync(new ReplaySimulationRequestDto("s1", "S1@m"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Find_InvalidQueries_BadRequestAndNothingRelayed()
    {
        ReplayFindRequestDto[] bad =
        [
            new() { Queries = [] },
            new() { Queries = [Query(type: "chess")] },
            new() { Queries = [Query(hours: -1)] },
            new() { Queries = [Query(conversation: null)] },
            new() { Queries = [Query(hours: 24 * 100)] },
            new() { Queries = [Query(topic: new string('x', 201))] },
            new() { Queries = [.. Enumerable.Repeat(Query(), 13)] },
        ];

        foreach (var body in bad)
        {
            Assert.Equal(400, StatusOf(await ReplayEvaluationEndpoints.FindAsync(this.agent, body, CancellationToken.None)));
        }

        await this.agent.DidNotReceive().FindAsync(Arg.Any<ReplayFindRequestDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Find_TopicWithoutConversation_IsRelayed()
    {
        var body = new ReplayFindRequestDto { Queries = [Query(type: "hardware", conversation: null, hours: 24 * 30, topic: "GPU / RTX / laptop")] };

        Assert.Equal(200, StatusOf(await ReplayEvaluationEndpoints.FindAsync(this.agent, body, CancellationToken.None)));
        await this.agent.Received(1).FindAsync(body, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_WrongPassword_ForbiddenAndNothingRelayed()
    {
        var result = await ReplayEvaluationEndpoints.ConfirmAsync(this.agent, Verify, new ReplayConfirmRequest("wrong", ["s1"], 40), CancellationToken.None);

        Assert.Equal(403, StatusOf(result));
        await this.agent.DidNotReceive().ControlAsync(Arg.Any<ReplayCommandDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_RelaysTheDistinctSessionIdsAndTheBudget()
    {
        var result = await ReplayEvaluationEndpoints.ConfirmAsync(this.agent, Verify, new ReplayConfirmRequest(Password, ["s1", "s2", "s1"], 40), CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
        await this.agent.Received(1).ControlAsync(
            Arg.Is<ReplayCommandDto>(c => c.Action == "confirm" && string.Join(",", c.SessionIds) == "s1,s2" && c.BudgetUsd == 40),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_NoSessionsOrABadBudget_BadRequest()
    {
        ReplayConfirmRequest[] bad =
        [
            new(Password, [], 40),
            new(Password, ["s1"], 0),
            new(Password, ["s1"], 5000),
            new(Password, ["s1"], double.NaN),
        ];

        foreach (var body in bad)
        {
            Assert.Equal(400, StatusOf(await ReplayEvaluationEndpoints.ConfirmAsync(this.agent, Verify, body, CancellationToken.None)));
        }

        await this.agent.DidNotReceive().ControlAsync(Arg.Any<ReplayCommandDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_RunsInTheBackground_Accepted_RefusalIsAConflict()
    {
        var started = await ReplayEvaluationEndpoints.StartAsync(this.agent, Verify, ReplayActions.Start, new ReplayStartRequest(Password, 60), CancellationToken.None);

        Assert.Equal(202, StatusOf(started));
        await this.agent.Received(1).ControlAsync(Arg.Is<ReplayCommandDto>(c => c.Action == "start" && c.BudgetUsd == 60), Arg.Any<CancellationToken>());

        this.agent.ControlAsync(Arg.Any<ReplayCommandDto>(), Arg.Any<CancellationToken>())
            .Returns(new ReplayCommandResultDto { Ok = false, Error = "Confirm the sessions first.", Run = new ReplayEvaluationDto() });
        Assert.Equal(409, StatusOf(await ReplayEvaluationEndpoints.StartAsync(this.agent, Verify, ReplayActions.Resume, new ReplayStartRequest(Password, null), CancellationToken.None)));
    }

    [Fact]
    public async Task Pair_WithoutGrant_ForbiddenWithGrantExpired_AndNothingDecrypted()
    {
        var result = await ReplayEvaluationEndpoints.PairAsync(this.agent, granted: false, 0, CancellationToken.None);

        Assert.Equal(403, StatusOf(result));
        Assert.Contains("\"grantExpired\":true", BodyOf(result), StringComparison.Ordinal);
        Assert.Equal(403, StatusOf(await ReplayEvaluationEndpoints.OpenPairAsync(this.agent, granted: false, new ReplayOpenPairRequest("S1-vs-S0@m", "p0000"), CancellationToken.None)));
        await this.agent.DidNotReceive().GetPairAsync(Arg.Any<ReplayPairRequestDto>(), Arg.Any<CancellationToken>());

        Assert.Equal(200, StatusOf(await ReplayEvaluationEndpoints.PairAsync(this.agent, granted: true, 0, CancellationToken.None)));
        Assert.Equal(400, StatusOf(await ReplayEvaluationEndpoints.OpenPairAsync(this.agent, granted: true, new ReplayOpenPairRequest("S1-vs-S0@m", " "), CancellationToken.None)));
    }

    [Fact]
    public async Task Choice_OnlyABTieOrClear()
    {
        Assert.Equal(400, StatusOf(await ReplayEvaluationEndpoints.ChooseAsync(this.agent, granted: true, 0, new ReplayChoiceRequest("C"), CancellationToken.None)));
        Assert.Equal(400, StatusOf(await ReplayEvaluationEndpoints.ChooseAsync(this.agent, granted: true, -1, new ReplayChoiceRequest("A"), CancellationToken.None)));
        await this.agent.DidNotReceive().ChooseAsync(Arg.Any<ReplayChoiceDto>(), Arg.Any<CancellationToken>());

        Assert.Equal(200, StatusOf(await ReplayEvaluationEndpoints.ChooseAsync(this.agent, granted: true, 2, new ReplayChoiceRequest(null), CancellationToken.None)));
        await this.agent.Received(1).ChooseAsync(new ReplayChoiceDto(2, null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitCalibration_NeedsTheGrant_AndRelaysTheAction()
    {
        Assert.Equal(403, StatusOf(await ReplayEvaluationEndpoints.SubmitCalibrationAsync(this.agent, granted: false, CancellationToken.None)));
        await this.agent.DidNotReceive().ControlAsync(Arg.Any<ReplayCommandDto>(), Arg.Any<CancellationToken>());

        Assert.Equal(200, StatusOf(await ReplayEvaluationEndpoints.SubmitCalibrationAsync(this.agent, granted: true, CancellationToken.None)));
        await this.agent.Received(1).ControlAsync(Arg.Is<ReplayCommandDto>(c => c.Action == "submit-calibration"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Report_IsTheReportJson_404BeforeTheFirst()
    {
        var result = await ReplayEvaluationEndpoints.ReportAsync(this.agent, CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
        Assert.Equal("""{"runId":"r1"}""", Assert.IsType<ContentHttpResult>(result).ResponseContent);
        this.agent.GetAsync(Arg.Any<CancellationToken>()).Returns(new ReplayEvaluationDto());
        Assert.Equal(404, StatusOf(await ReplayEvaluationEndpoints.ReportAsync(this.agent, CancellationToken.None)));
    }

    [Fact]
    public async Task AgentNotConnected_ServiceUnavailable()
    {
        Assert.Equal(503, StatusOf(await ReplayEvaluationEndpoints.StatusAsync(null, CancellationToken.None)));
        Assert.Equal(503, StatusOf(await ReplayEvaluationEndpoints.StartAsync(null, Verify, ReplayActions.Start, new ReplayStartRequest(Password, null), CancellationToken.None)));
        Assert.Equal(503, StatusOf(await ReplayEvaluationEndpoints.CancelAsync(null, CancellationToken.None)));
    }
}
