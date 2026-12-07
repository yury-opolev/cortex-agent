using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Tenants;

/// <summary>The agent-side memory index, as the Bridge endpoint uses it.</summary>
public interface IMemoryIndexClient
{
    /// <summary>True while the agent connection is up.</summary>
    bool IsConnected { get; }

    /// <summary>The live memory index (empty when none is built).</summary>
    Task<MemoryIndexViewDto> GetMemoryIndexAsync(CancellationToken cancellationToken);
}

/// <summary>Memory index endpoint (Recall page "What Emma knows about"): the read-only topic map.</summary>
public static class MemoryIndexEndpoints
{
    /// <summary>The route.</summary>
    public const string Route = "/api/tenants/{tenantId}/memories/index";

    /// <summary>Maps <c>GET</c> on <see cref="Route"/> (authorized).</summary>
    public static void MapMemoryIndexEndpoints(this WebApplication app)
    {
        app.MapGet(Route, (string tenantId, [Microsoft.AspNetCore.Mvc.FromServices] TenantRouter router) => GetAsync(router.GetClient(tenantId), tenantId))
            .RequireAuthorization();
    }

    /// <summary>The index; 200, 404 when the tenant is unavailable, 503 when the agent call fails.</summary>
    public static async Task<IResult> GetAsync(IMemoryIndexClient? client, string tenantId)
    {
        if (client is null || !client.IsConnected)
        {
            return Results.NotFound(new { error = $"Tenant '{tenantId}' not available" });
        }

        try
        {
            return Results.Ok(await client.GetMemoryIndexAsync(CancellationToken.None).ConfigureAwait(false));
        }
        catch
        {
            return Results.StatusCode(503);
        }
    }
}
