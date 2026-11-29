using System.Buffers;
using Cortex.Contained.Bridge.Notify;
using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Mvc;

namespace Cortex.Contained.Bridge.Endpoints;

/// <summary>
/// The "Notifications" card API (all require authorization), relayed to the tenant's agent:
/// <c>/api/tenants/{tenantId}/notify/settings</c> (GET, PUT), <c>/status</c>, <c>/mutes</c> (GET, POST),
/// <c>/mutes/{ruleId}</c> (DELETE), <c>/release</c> (POST). Handlers are internal static seams tested without a host.
/// </summary>
internal static class NotifyEndpoints
{
    /// <summary>Longest mute key value accepted.</summary>
    internal const int MaxKeyValueLength = 200;

    private const string RulePrefix = "mr_";
    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdef");

    /// <summary>Maps the endpoints onto <paramref name="app"/>.</summary>
    public static void MapNotifyEndpoints(this WebApplication app)
    {
        app.MapGet("/api/tenants/{tenantId}/notify/settings", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            GetSettingsAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPut("/api/tenants/{tenantId}/notify/settings", (string tenantId, NotifySettingsPatchDto patch, [FromServices] TenantRouter router, CancellationToken ct) =>
            UpdateSettingsAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), patch, ct)).RequireAuthorization();

        app.MapGet("/api/tenants/{tenantId}/notify/status", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            GetStatusAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapGet("/api/tenants/{tenantId}/notify/mutes", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            ListMutesAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/notify/mutes", (string tenantId, MuteRuleCreateDto body, [FromServices] TenantRouter router, CancellationToken ct) =>
            AddMuteAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), body, ct)).RequireAuthorization();

        app.MapDelete("/api/tenants/{tenantId}/notify/mutes/{ruleId}", (string tenantId, string ruleId, [FromServices] TenantRouter router, CancellationToken ct) =>
            RemoveMuteAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ruleId, ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/notify/release", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            ReleaseAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();
    }

    internal static Task<IResult> GetSettingsAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetSettingsAsync(ct), Results.Ok);

    internal static Task<IResult> UpdateSettingsAsync(INotifyAgentClient? agent, NotifySettingsPatchDto? patch, CancellationToken ct)
    {
        if (patch is null)
        {
            return Task.FromResult(BadRequest("Request body is required"));
        }

        return agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(() => agent.UpdateSettingsAsync(patch, ct), result => result.Applied ? Results.Ok(result) : Results.Json(result, statusCode: 400));
    }

    internal static Task<IResult> GetStatusAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetStatusAsync(ct), Results.Ok);

    internal static Task<IResult> ListMutesAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.ListMutesAsync(ct), Results.Ok);

    internal static Task<IResult> AddMuteAsync(INotifyAgentClient? agent, MuteRuleCreateDto? body, CancellationToken ct)
    {
        if (body is null || body.KeyType is not ("task" or "producer" or "topic"))
        {
            return Task.FromResult(BadRequest("keyType must be task, producer or topic"));
        }

        if (string.IsNullOrWhiteSpace(body.KeyValue) || body.KeyValue.Length > MaxKeyValueLength || body.KeyValue.Any(char.IsControl))
        {
            return Task.FromResult(BadRequest("keyValue is required"));
        }

        if (body.Duration is not (null or "today" or "week" or "forever"))
        {
            return Task.FromResult(BadRequest("duration must be today, week or forever"));
        }

        return agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.AddMuteAsync(body, ct), Results.Ok);
    }

    internal static Task<IResult> RemoveMuteAsync(INotifyAgentClient? agent, string? ruleId, CancellationToken ct)
    {
        if (!IsRuleId(ruleId))
        {
            return Task.FromResult(BadRequest("ruleId is invalid"));
        }

        return agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(
                () => agent.RemoveMuteAsync(ruleId!, ct),
                removed => removed ? Results.Ok(new { removed }) : Results.Json(new { error = "Mute rule not found" }, statusCode: 404));
    }

    internal static Task<IResult> ReleaseAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.ReleaseAsync(ct), Results.Ok);

    /// <summary><c>mr_</c> + 32 lowercase hex characters.</summary>
    internal static bool IsRuleId(string? value) =>
        value is { Length: 35 } && value.StartsWith(RulePrefix, StringComparison.Ordinal) && !value.AsSpan(RulePrefix.Length).ContainsAnyExcept(Hex);

    private static IResult BadRequest(string error) => Results.Json(new { error }, statusCode: 400);

    private static IResult NotConnected() => Results.Json(new { error = "Agent not connected" }, statusCode: 503);
}
