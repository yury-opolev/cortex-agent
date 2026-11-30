using System.Text.Json;
using Cortex.Contained.Bridge.Endpoints;
using Cortex.Contained.Bridge.Notify;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using NSubstitute.ExceptionExtensions;

namespace Cortex.Contained.Bridge.Tests.Notify;

/// <summary>The Notifications card API: authorization, disconnected agents, validation and relaying.</summary>
public sealed class NotifyEndpointsTests
{
    private const string RuleId = "mr_0123456789abcdef0123456789abcdef";

    private readonly INotifyAgentClient agent = Substitute.For<INotifyAgentClient>();

    private static int StatusOf(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;

    private static JsonElement BodyOf(IResult result)
    {
        var value = result.GetType().GetProperty("Value")!.GetValue(result);
        return JsonSerializer.SerializeToElement(value, value!.GetType(), JsonSerializerOptions.Web);
    }

    [Fact]
    public void AllNotifyRoutes_RequireAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        app.MapNotifyEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();

        Assert.Equal(7, endpoints.Count);
        Assert.All(endpoints, endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>()));
        Assert.All(endpoints, endpoint => Assert.Contains("/notify", endpoint.RoutePattern.RawText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetSettings_AgentDisconnected_Returns503()
    {
        Assert.Equal(503, StatusOf(await NotifyEndpoints.GetSettingsAsync(null, CancellationToken.None)));
    }

    [Fact]
    public async Task UpdateSettings_NoBody_Returns400()
    {
        Assert.Equal(400, StatusOf(await NotifyEndpoints.UpdateSettingsAsync(this.agent, null, CancellationToken.None)));
    }

    [Fact]
    public async Task UpdateSettings_RejectedByAgent_Returns400WithErrors()
    {
        this.agent.UpdateSettingsAsync(Arg.Any<NotifySettingsPatchDto>(), Arg.Any<CancellationToken>())
            .Returns(new NotifySettingsUpdateResultDto { Applied = false, Errors = ["burstPerMinute must not exceed dailyBudget."], Settings = new NotifySettingsDto() });

        var result = await NotifyEndpoints.UpdateSettingsAsync(this.agent, new NotifySettingsPatchDto { BurstPerMinute = 500 }, CancellationToken.None);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal("burstPerMinute must not exceed dailyBudget.", BodyOf(result).GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task UpdateSettings_Applied_Returns200()
    {
        this.agent.UpdateSettingsAsync(Arg.Any<NotifySettingsPatchDto>(), Arg.Any<CancellationToken>())
            .Returns(new NotifySettingsUpdateResultDto { Applied = true, Settings = new NotifySettingsDto { DailyBudget = 20 } });

        var result = await NotifyEndpoints.UpdateSettingsAsync(this.agent, new NotifySettingsPatchDto { DailyBudget = 20 }, CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
    }

    [Theory]
    [InlineData(null, "rain", null)]
    [InlineData("channel", "x", null)]
    [InlineData("topic", " ", null)]
    [InlineData("topic", "rain", "month")]
    public async Task AddMute_InvalidBody_Returns400WithoutCallingTheAgent(string? keyType, string keyValue, string? duration)
    {
        var result = await NotifyEndpoints.AddMuteAsync(this.agent, new MuteRuleCreateDto { KeyType = keyType, KeyValue = keyValue, Duration = duration }, CancellationToken.None);

        Assert.Equal(400, StatusOf(result));
        await this.agent.DidNotReceive().AddMuteAsync(Arg.Any<MuteRuleCreateDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AddMute_Valid_Relayed()
    {
        this.agent.AddMuteAsync(Arg.Any<MuteRuleCreateDto>(), Arg.Any<CancellationToken>())
            .Returns(new MuteRuleDto { Id = RuleId, KeyType = "topic", KeyValue = "rain", CreatedBy = "bridge", Active = true });

        var result = await NotifyEndpoints.AddMuteAsync(this.agent, new MuteRuleCreateDto { KeyType = "topic", KeyValue = "rain" }, CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(RuleId, BodyOf(result).GetProperty("id").GetString());
    }

    [Fact]
    public async Task AddMute_AgentRejects_Returns400()
    {
        this.agent.AddMuteAsync(Arg.Any<MuteRuleCreateDto>(), Arg.Any<CancellationToken>()).ThrowsAsync(new HubException("keywords: at most 3 words."));

        var result = await NotifyEndpoints.AddMuteAsync(this.agent, new MuteRuleCreateDto { KeyType = "topic", KeyValue = "a b c d" }, CancellationToken.None);

        Assert.Equal(400, StatusOf(result));
    }

    [Theory]
    [InlineData("x")]
    [InlineData("mr_XYZ")]
    [InlineData("mr_0123456789ABCDEF0123456789ABCDEF")]
    public async Task RemoveMute_InvalidId_Returns400(string ruleId)
    {
        Assert.Equal(400, StatusOf(await NotifyEndpoints.RemoveMuteAsync(this.agent, ruleId, CancellationToken.None)));
    }

    [Fact]
    public async Task RemoveMute_UnknownOrKnown_404Or200()
    {
        this.agent.RemoveMuteAsync(RuleId, Arg.Any<CancellationToken>()).Returns(false, true);

        Assert.Equal(404, StatusOf(await NotifyEndpoints.RemoveMuteAsync(this.agent, RuleId, CancellationToken.None)));
        Assert.Equal(200, StatusOf(await NotifyEndpoints.RemoveMuteAsync(this.agent, RuleId, CancellationToken.None)));
    }

    [Fact]
    public async Task Release_Relayed()
    {
        this.agent.ReleaseAsync(Arg.Any<CancellationToken>()).Returns(new NotifyReleaseResultDto { Digested = 2, DigestOutboxId = "ob_1" });

        var result = await NotifyEndpoints.ReleaseAsync(this.agent, CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(2, BodyOf(result).GetProperty("digested").GetInt32());
    }
}
