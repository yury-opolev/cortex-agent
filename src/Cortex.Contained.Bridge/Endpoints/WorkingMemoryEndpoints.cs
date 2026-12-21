using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Bridge.WorkingMemory;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Mvc;

namespace Cortex.Contained.Bridge.Endpoints;

/// <summary>
/// "On Emma's mind" (requires authorization), relayed to the tenant's agent: <c>/api/tenants/{tenantId}/working-memory</c>
/// (GET) and <c>/working-memory/clear</c> (POST, behind an in-page confirm). Handlers are internal static seams tested
/// without a host.
/// </summary>
internal static class WorkingMemoryEndpoints
{
    /// <summary>Maps the endpoints onto <paramref name="app"/>.</summary>
    public static void MapWorkingMemoryEndpoints(this WebApplication app)
    {
        app.MapGet("/api/tenants/{tenantId}/working-memory", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            GetAsync(HubWorkingMemoryAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/working-memory/clear", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            ClearAsync(HubWorkingMemoryAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();
    }

    internal static Task<IResult> GetAsync(IWorkingMemoryAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetAsync(ct), Results.Ok);

    internal static Task<IResult> ClearAsync(IWorkingMemoryAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.ClearAsync(ct), Results.Ok);

    private static IResult NotConnected() => Results.Json(new { error = "Agent not connected" }, statusCode: 503);
}
