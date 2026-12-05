using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Bridge.WorkingMemory;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Mvc;

namespace Cortex.Contained.Bridge.Endpoints;

/// <summary>
/// "On Emma's mind" and Settings → Experiments (all require authorization), relayed to the tenant's agent:
/// <c>/api/tenants/{tenantId}/working-memory</c> (GET), <c>/working-memory/clear</c> (POST, behind an in-page confirm),
/// <c>/experiments</c> (GET, PUT). Handlers are internal static seams tested without a host.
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

        app.MapGet("/api/tenants/{tenantId}/experiments", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            GetExperimentsAsync(HubWorkingMemoryAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPut("/api/tenants/{tenantId}/experiments", (string tenantId, ExperimentSettingsPatchDto patch, [FromServices] TenantRouter router, CancellationToken ct) =>
            UpdateExperimentsAsync(HubWorkingMemoryAgentClient.For(router.GetClient(tenantId)), patch, ct)).RequireAuthorization();
    }

    internal static Task<IResult> GetAsync(IWorkingMemoryAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetAsync(ct), Results.Ok);

    internal static Task<IResult> ClearAsync(IWorkingMemoryAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.ClearAsync(ct), Results.Ok);

    internal static Task<IResult> GetExperimentsAsync(IWorkingMemoryAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetExperimentsAsync(ct), Results.Ok);

    internal static Task<IResult> UpdateExperimentsAsync(IWorkingMemoryAgentClient? agent, ExperimentSettingsPatchDto? patch, CancellationToken ct)
    {
        if (agent is null)
        {
            return Task.FromResult(NotConnected());
        }

        if (patch is null)
        {
            return Task.FromResult(Results.Json(new { error = "Request body is required" }, statusCode: 400));
        }

        return RecallEndpoints.RelayAsync(() => agent.UpdateExperimentsAsync(patch, ct), result => result.Applied ? Results.Ok(result) : Results.Json(result, statusCode: 400));
    }

    private static IResult NotConnected() => Results.Json(new { error = "Agent not connected" }, statusCode: 503);
}
