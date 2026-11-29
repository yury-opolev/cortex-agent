using System.Buffers;
using Cortex.Contained.Bridge.Consolidation;
using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Mvc;

namespace Cortex.Contained.Bridge.Endpoints;

/// <summary>
/// The "Proposed rule changes" card API (all require authorization), relayed to the tenant's agent:
/// <c>/api/tenants/{tenantId}/proposals</c> (GET, <c>?state=pending|recent</c>), <c>/proposals/{id}/approve</c> and
/// <c>/reject</c> (POST), <c>/consolidation/settings</c> (GET, PUT), <c>/consolidation/run</c> (POST).
/// Approval needs no password re-entry: it is an authenticated owner action behind an in-page confirm, the same bar as
/// editing self-notes directly (PUT /self-notes). Handlers are internal static seams tested without a host.
/// </summary>
internal static class ConsolidationEndpoints
{
    private const string ProposalPrefix = "rp_";
    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdef");

    /// <summary>Maps the endpoints onto <paramref name="app"/>.</summary>
    public static void MapConsolidationEndpoints(this WebApplication app)
    {
        app.MapGet("/api/tenants/{tenantId}/proposals", (string tenantId, string? state, [FromServices] TenantRouter router, CancellationToken ct) =>
            ListProposalsAsync(HubConsolidationAgentClient.For(router.GetClient(tenantId)), state, ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/proposals/{proposalId}/approve", (string tenantId, string proposalId, [FromServices] TenantRouter router, CancellationToken ct) =>
            DecideAsync(HubConsolidationAgentClient.For(router.GetClient(tenantId)), proposalId, "approve", ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/proposals/{proposalId}/reject", (string tenantId, string proposalId, [FromServices] TenantRouter router, CancellationToken ct) =>
            DecideAsync(HubConsolidationAgentClient.For(router.GetClient(tenantId)), proposalId, "reject", ct)).RequireAuthorization();

        app.MapGet("/api/tenants/{tenantId}/consolidation/settings", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            GetSettingsAsync(HubConsolidationAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPut("/api/tenants/{tenantId}/consolidation/settings", (string tenantId, ConsolidationSettingsPatchDto patch, [FromServices] TenantRouter router, CancellationToken ct) =>
            UpdateSettingsAsync(HubConsolidationAgentClient.For(router.GetClient(tenantId)), patch, ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/consolidation/run", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            RunNowAsync(HubConsolidationAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();
    }

    internal static Task<IResult> ListProposalsAsync(IConsolidationAgentClient? agent, string? state, CancellationToken ct)
    {
        if (state is not (null or "pending" or "recent"))
        {
            return Task.FromResult(BadRequest("state must be pending or recent"));
        }

        return agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.ListProposalsAsync(state, ct), Results.Ok);
    }

    internal static Task<IResult> DecideAsync(IConsolidationAgentClient? agent, string? proposalId, string decision, CancellationToken ct)
    {
        if (!IsProposalId(proposalId))
        {
            return Task.FromResult(BadRequest("proposalId is invalid"));
        }

        return agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(() => agent.DecideAsync(proposalId!, decision, ct), DecisionResult);
    }

    internal static Task<IResult> GetSettingsAsync(IConsolidationAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetSettingsAsync(ct), Results.Ok);

    internal static Task<IResult> UpdateSettingsAsync(IConsolidationAgentClient? agent, ConsolidationSettingsPatchDto? patch, CancellationToken ct)
    {
        if (patch is null)
        {
            return Task.FromResult(BadRequest("Request body is required"));
        }

        return agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(() => agent.UpdateSettingsAsync(patch, ct), result => result.Applied ? Results.Ok(result) : Results.Json(result, statusCode: 400));
    }

    internal static Task<IResult> RunNowAsync(IConsolidationAgentClient? agent, CancellationToken ct) =>
        agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(() => agent.RunNowAsync(ct), result => result.Started ? Results.Ok(result) : Results.Json(result, statusCode: 409));

    /// <summary><c>rp_</c> + 32 lowercase hex characters.</summary>
    internal static bool IsProposalId(string? value) =>
        value is { Length: 35 } && value.StartsWith(ProposalPrefix, StringComparison.Ordinal) && !value.AsSpan(ProposalPrefix.Length).ContainsAnyExcept(Hex);

    private static IResult DecisionResult(RuleProposalDecisionResultDto result) => result.Outcome switch
    {
        "applied" or "rejected" => Results.Ok(result),
        "stale" or "not_pending" => Results.Json(result, statusCode: 409),
        "not_found" => Results.Json(result, statusCode: 404),
        _ => Results.Json(result, statusCode: 500),
    };

    private static IResult BadRequest(string error) => Results.Json(new { error }, statusCode: 400);

    private static IResult NotConnected() => Results.Json(new { error = "Agent not connected" }, statusCode: 503);
}
