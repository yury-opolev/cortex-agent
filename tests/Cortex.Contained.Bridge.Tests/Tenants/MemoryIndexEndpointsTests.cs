using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Cortex.Contained.Bridge.Tests.Tenants;

public sealed class MemoryIndexEndpointsTests
{
    private readonly IMemoryIndexClient client = Substitute.For<IMemoryIndexClient>();

    public MemoryIndexEndpointsTests() => this.client.IsConnected.Returns(true);

    private static int StatusOf(IResult result) =>
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;

    [Fact]
    public async Task Get_Connected_Returns200WithTheView()
    {
        var view = new MemoryIndexViewDto { Available = true, Version = 3, Content = "- Health: gym programme", MemoryCount = 4, BuiltAt = DateTimeOffset.UnixEpoch };
        this.client.GetMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns(view);

        var result = await MemoryIndexEndpoints.GetAsync(this.client, "t1");

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(view, Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
    }

    [Fact]
    public async Task Get_TenantMissingOrDisconnected_Returns404()
    {
        Assert.Equal(404, StatusOf(await MemoryIndexEndpoints.GetAsync(null, "t1")));

        this.client.IsConnected.Returns(false);

        Assert.Equal(404, StatusOf(await MemoryIndexEndpoints.GetAsync(this.client, "t1")));
    }

    [Fact]
    public async Task Get_HubFails_Returns503()
    {
        this.client.GetMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns<MemoryIndexViewDto>(_ => throw new InvalidOperationException("boom"));

        Assert.Equal(503, StatusOf(await MemoryIndexEndpoints.GetAsync(this.client, "t1")));
    }

    [Fact]
    public void MapMemoryIndexEndpoints_RouteRequiresAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        app.MapMemoryIndexEndpoints();

        var endpoint = Assert.Single(((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(s => s.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>());

        Assert.NotNull(endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>());
        Assert.Equal("/api/tenants/{tenantId}/memories/index", endpoint.RoutePattern.RawText);
    }
}
