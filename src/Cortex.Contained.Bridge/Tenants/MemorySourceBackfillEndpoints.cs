using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Tenants;

/// <summary>The agent-side memory source backfill job, as the Bridge endpoints use it.</summary>
public interface IMemorySourceBackfillClient
{
    /// <summary>True while the agent connection is up.</summary>
    bool IsConnected { get; }

    /// <summary>Starts the job (or joins the running one) and returns its status.</summary>
    Task<MemorySourceBackfillStatusDto> StartMemorySourceBackfillAsync(CancellationToken cancellationToken);

    /// <summary>The job's state and progress.</summary>
    Task<MemorySourceBackfillStatusDto> GetMemorySourceBackfillStatusAsync(CancellationToken cancellationToken);
}

/// <summary>Memory source backfill endpoints (Recall page): start a background job, poll its status.</summary>
public static class MemorySourceBackfillEndpoints
{
    private const string Route = "/api/tenants/{tenantId}/memories/source-backfill";

    /// <summary>Maps <c>POST</c> (start, 202) and <c>GET</c> (status) on the source-backfill route.</summary>
    public static void MapMemorySourceBackfillEndpoints(this WebApplication app)
    {
        app.MapPost(Route, (string tenantId, [Microsoft.AspNetCore.Mvc.FromServices] TenantRouter router) => StartAsync(router.GetClient(tenantId), tenantId))
            .RequireAuthorization();
        app.MapGet(Route, (string tenantId, [Microsoft.AspNetCore.Mvc.FromServices] TenantRouter router) => GetStatusAsync(router.GetClient(tenantId), tenantId))
            .RequireAuthorization();
    }

    /// <summary>Starts the job; 202 with its status, 404 when the tenant is unavailable, 503 when the agent call fails.</summary>
    public static Task<IResult> StartAsync(IMemorySourceBackfillClient? client, string tenantId) =>
        CallAsync(client, tenantId, c => c.StartMemorySourceBackfillAsync(CancellationToken.None), accepted: true);

    /// <summary>The job status; 200, 404 when the tenant is unavailable, 503 when the agent call fails.</summary>
    public static Task<IResult> GetStatusAsync(IMemorySourceBackfillClient? client, string tenantId) =>
        CallAsync(client, tenantId, c => c.GetMemorySourceBackfillStatusAsync(CancellationToken.None), accepted: false);

    private static async Task<IResult> CallAsync(
        IMemorySourceBackfillClient? client,
        string tenantId,
        Func<IMemorySourceBackfillClient, Task<MemorySourceBackfillStatusDto>> call,
        bool accepted)
    {
        if (client is null || !client.IsConnected)
        {
            return Results.NotFound(new { error = $"Tenant '{tenantId}' not available" });
        }

        try
        {
            var status = await call(client).ConfigureAwait(false);
            return accepted ? Results.Accepted(null as string, status) : Results.Ok(status);
        }
        catch
        {
            return Results.StatusCode(503);
        }
    }
}
