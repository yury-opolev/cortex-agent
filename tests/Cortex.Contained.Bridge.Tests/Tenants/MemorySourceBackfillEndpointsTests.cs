using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Cortex.Contained.Bridge.Tests.Tenants;

public sealed class MemorySourceBackfillEndpointsTests
{
    private readonly IMemorySourceBackfillClient client = Substitute.For<IMemorySourceBackfillClient>();

    private static int StatusOf(IResult result) =>
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;

    private static MemorySourceBackfillStatusDto ValueOf(IResult result) =>
        Assert.IsType<MemorySourceBackfillStatusDto>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    public MemorySourceBackfillEndpointsTests() => this.client.IsConnected.Returns(true);

    [Fact]
    public async Task Start_Connected_Returns202WithStatus()
    {
        var status = new MemorySourceBackfillStatusDto { State = MemorySourceBackfillStates.Running, Total = 5 };
        this.client.StartMemorySourceBackfillAsync(Arg.Any<CancellationToken>()).Returns(status);

        var result = await MemorySourceBackfillEndpoints.StartAsync(this.client, "t1");

        Assert.Equal(202, StatusOf(result));
        Assert.Equal(status, ValueOf(result));
    }

    [Fact]
    public async Task Get_Connected_Returns200WithStatus()
    {
        var status = new MemorySourceBackfillStatusDto { State = MemorySourceBackfillStates.Completed, Total = 5, Checked = 5, Matched = 2 };
        this.client.GetMemorySourceBackfillStatusAsync(Arg.Any<CancellationToken>()).Returns(status);

        var result = await MemorySourceBackfillEndpoints.GetStatusAsync(this.client, "t1");

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(status, ValueOf(result));
    }

    [Fact]
    public async Task StartAndGet_TenantMissing_Return404()
    {
        Assert.Equal(404, StatusOf(await MemorySourceBackfillEndpoints.StartAsync(null, "t1")));
        Assert.Equal(404, StatusOf(await MemorySourceBackfillEndpoints.GetStatusAsync(null, "t1")));
    }

    [Fact]
    public async Task StartAndGet_TenantDisconnected_Return404()
    {
        this.client.IsConnected.Returns(false);

        Assert.Equal(404, StatusOf(await MemorySourceBackfillEndpoints.StartAsync(this.client, "t1")));
        Assert.Equal(404, StatusOf(await MemorySourceBackfillEndpoints.GetStatusAsync(this.client, "t1")));
    }

    [Fact]
    public async Task StartAndGet_HubFails_Return503()
    {
        this.client.StartMemorySourceBackfillAsync(Arg.Any<CancellationToken>()).Returns<MemorySourceBackfillStatusDto>(_ => throw new InvalidOperationException("boom"));
        this.client.GetMemorySourceBackfillStatusAsync(Arg.Any<CancellationToken>()).Returns<MemorySourceBackfillStatusDto>(_ => throw new InvalidOperationException("boom"));

        Assert.Equal(503, StatusOf(await MemorySourceBackfillEndpoints.StartAsync(this.client, "t1")));
        Assert.Equal(503, StatusOf(await MemorySourceBackfillEndpoints.GetStatusAsync(this.client, "t1")));
    }

    [Fact]
    public void MapMemorySourceBackfillRoutes_BothRoutesRequireAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        app.MapMemorySourceBackfillEndpoints();

        var endpoints = ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(s => s.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToList();

        Assert.Equal(2, endpoints.Count);
        Assert.All(endpoints, e => Assert.NotNull(e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()));
        Assert.All(endpoints, e => Assert.Equal("/api/tenants/{tenantId}/memories/source-backfill", e.RoutePattern.RawText));
    }
}
