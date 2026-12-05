using Cortex.Contained.Bridge.Auth;
using Cortex.Contained.Bridge.Endpoints;
using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Mvc;

namespace Cortex.Contained.Bridge.Evaluation;

/// <summary>Body of <c>…/eval/replay/confirm</c>: the Bridge password again, the chosen candidate sessions and the budget.</summary>
public sealed record ReplayConfirmRequest(string? Password, IReadOnlyList<string>? SessionIds, double? BudgetUsd);

/// <summary>Body of <c>…/eval/replay/start</c> and <c>/resume</c>: the password again and optionally a new budget.</summary>
public sealed record ReplayStartRequest(string? Password, double? BudgetUsd);

/// <summary>Body of <c>…/eval/replay/pairs/{index}/choice</c>: <c>A</c>, <c>B</c>, <c>tie</c> or null (clear).</summary>
public sealed record ReplayChoiceRequest(string? Choice);

/// <summary>Body of <c>…/eval/replay/pairs/open</c>: any judged pair by comparison and point.</summary>
public sealed record ReplayOpenPairRequest(string? ComparisonId, string? PointId);

/// <summary>Body of <c>…/eval/replay/simulate</c>: the password again, 1–3 confirmed sessions and optionally a new budget.</summary>
public sealed record ReplaySimulateRequest(string? Password, IReadOnlyList<string>? SessionIds, double? BudgetUsd);

/// <summary>Body of <c>…/eval/replay/simulations/open</c>.</summary>
public sealed record ReplayOpenSimulationRequest(string? SessionId, string? ConfigurationId);

/// <summary>
/// "Replay evaluation" API on the Recall page (all require authorization; the agent does the work, the Bridge validates
/// and relays): <c>/api/tenants/{tenantId}/eval/replay</c> (GET status, ids and numbers only) and <c>/report</c> (GET,
/// the report JSON), <c>/find</c> (POST), <c>/confirm</c>, <c>/start</c>, <c>/resume</c> (POST, password again, rate
/// limited), <c>/cancel</c> (POST), and with the grading grant of <c>/eval/grading/session</c> (rate limited; pairs are
/// decrypted text, so <c>no-store</c>) <c>/pairs/{index}</c>, <c>/pairs/open</c>, <c>/pairs/{index}/choice</c>,
/// <c>/calibration/submit</c> and <c>/simulations/open</c>. Start, resume and <c>/simulate</c> (POST, password again)
/// answer 202: the run is a background job in the agent, polled through the status.
/// </summary>
internal static class ReplayEvaluationEndpoints
{
    public const int MaxQueries = 12;
    public const int MaxRangeDays = 92;
    public const int MaxTextLength = 200;
    public const int MaxSessions = 100;
    public const int MaxSimulatedSessions = 3;
    public const double MaxBudgetUsd = 1000;

    private const string Route = "/api/tenants/{tenantId}/eval/replay";
    private const string BudgetError = "The budget must be more than 0 and at most 1000 USD.";
    private static readonly string[] SessionTypes = ["gym", "ai-topics", "hardware", "other"];
    private static readonly string[] Choices = ["A", "B", "tie"];
    private static readonly string[] StartActions = [ReplayActions.Start, ReplayActions.Resume];

    /// <summary>Maps the endpoints onto <paramref name="app"/>.</summary>
    public static void MapReplayEvaluationEndpoints(this WebApplication app)
    {
        app.MapGet(Route, (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            StatusAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapGet(Route + "/report", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            ReportAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPost(Route + "/find", (string tenantId, ReplayFindRequestDto body, [FromServices] TenantRouter router, CancellationToken ct) =>
            FindAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), body, ct)).RequireAuthorization();

        app.MapPost(Route + "/confirm", (string tenantId, ReplayConfirmRequest body, HttpContext http, [FromServices] TenantRouter router, [FromServices] SessionManager sessions, CancellationToken ct) =>
            ConfirmAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Reauthenticate(sessions, http), body, ct))
            .RequireAuthorization().RequireRateLimiting(ReauthRateLimit.PolicyName);

        foreach (var action in StartActions)
        {
            app.MapPost(Route + "/" + action, (string tenantId, ReplayStartRequest body, HttpContext http, [FromServices] TenantRouter router, [FromServices] SessionManager sessions, CancellationToken ct) =>
                StartAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Reauthenticate(sessions, http), action, body, ct))
                .RequireAuthorization().RequireRateLimiting(ReauthRateLimit.PolicyName);
        }

        app.MapPost(Route + "/cancel", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            CancelAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPost(Route + "/pairs/{index:int}", async (string tenantId, int index, HttpContext http, [FromServices] TenantRouter router, [FromServices] GradingGrants grants, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return await PairAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Granted(grants, http), index, ct).ConfigureAwait(false);
        }).RequireAuthorization().RequireRateLimiting(GradingRateLimit.PolicyName);

        app.MapPost(Route + "/pairs/open", async (string tenantId, ReplayOpenPairRequest body, HttpContext http, [FromServices] TenantRouter router, [FromServices] GradingGrants grants, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return await OpenPairAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Granted(grants, http), body, ct).ConfigureAwait(false);
        }).RequireAuthorization().RequireRateLimiting(GradingRateLimit.PolicyName);

        app.MapPost(Route + "/pairs/{index:int}/choice", (string tenantId, int index, ReplayChoiceRequest body, HttpContext http, [FromServices] TenantRouter router, [FromServices] GradingGrants grants, CancellationToken ct) =>
            ChooseAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Granted(grants, http), index, body, ct))
            .RequireAuthorization().RequireRateLimiting(GradingRateLimit.PolicyName);

        app.MapPost(Route + "/calibration/submit", (string tenantId, HttpContext http, [FromServices] TenantRouter router, [FromServices] GradingGrants grants, CancellationToken ct) =>
            SubmitCalibrationAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Granted(grants, http), ct))
            .RequireAuthorization().RequireRateLimiting(GradingRateLimit.PolicyName);

        app.MapPost(Route + "/simulate", (string tenantId, ReplaySimulateRequest body, HttpContext http, [FromServices] TenantRouter router, [FromServices] SessionManager sessions, CancellationToken ct) =>
            SimulateAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Reauthenticate(sessions, http), body, ct))
            .RequireAuthorization().RequireRateLimiting(ReauthRateLimit.PolicyName);

        app.MapPost(Route + "/simulations/open", async (string tenantId, ReplayOpenSimulationRequest body, HttpContext http, [FromServices] TenantRouter router, [FromServices] GradingGrants grants, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return await OpenSimulationAsync(HubReplayAgentClient.For(router.GetClient(tenantId)), EvaluationRunEndpoints.Granted(grants, http), body, ct).ConfigureAwait(false);
        }).RequireAuthorization().RequireRateLimiting(GradingRateLimit.PolicyName);
    }

    internal static Task<IResult> StatusAsync(IReplayAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetAsync(ct), Results.Ok);

    /// <summary>The report JSON (ids and numbers only) for reading or download; 404 before the first report.</summary>
    internal static Task<IResult> ReportAsync(IReplayAgentClient? agent, CancellationToken ct) =>
        agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(
                () => agent.GetAsync(ct),
                run => run.ReportJson is null
                    ? Results.Json(new { error = "No report yet." }, statusCode: 404)
                    : Results.Text(run.ReportJson, "application/json; charset=utf-8"));

    internal static async Task<IResult> FindAsync(IReplayAgentClient? agent, ReplayFindRequestDto? body, CancellationToken ct)
    {
        if (ValidateFind(body) is { } error)
        {
            return BadRequest(error);
        }

        return agent is null ? NotConnected() : await RecallEndpoints.RelayAsync(() => agent.FindAsync(body!, ct), Results.Ok).ConfigureAwait(false);
    }

    /// <summary>Null when every query is usable, else what to fix.</summary>
    internal static string? ValidateFind(ReplayFindRequestDto? body)
    {
        var queries = body?.Queries ?? [];
        if (queries.Count is 0 or > MaxQueries)
        {
            return $"Give 1–{MaxQueries} queries.";
        }

        foreach (var query in queries)
        {
            if (query is null || !SessionTypes.Contains(query.Type, StringComparer.Ordinal))
            {
                return "The session type must be gym, ai-topics, hardware or other.";
            }

            if (query.To <= query.From || query.To - query.From > TimeSpan.FromDays(MaxRangeDays))
            {
                return $"Each query needs an end after its start, at most {MaxRangeDays} days later.";
            }

            if (string.IsNullOrWhiteSpace(query.ConversationId) && string.IsNullOrWhiteSpace(query.Topic))
            {
                return "Each query needs a conversation or a topic.";
            }

            if ((query.ConversationId?.Length ?? 0) > MaxTextLength || (query.Topic?.Length ?? 0) > MaxTextLength)
            {
                return $"Conversation ids and topics have at most {MaxTextLength} characters.";
            }
        }

        return null;
    }

    internal static async Task<IResult> ConfirmAsync(IReplayAgentClient? agent, Func<string?, bool> verifyPassword, ReplayConfirmRequest? body, CancellationToken ct)
    {
        if (body is null)
        {
            return BadRequest($"Select 1–{MaxSessions} sessions.");
        }

        var ids = (body.SessionIds ?? []).Select(id => id?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count is 0 or > MaxSessions || ids.Any(id => id.Length is 0 or > MaxTextLength))
        {
            return BadRequest($"Select 1–{MaxSessions} sessions.");
        }

        if (!ValidBudget(body.BudgetUsd))
        {
            return BadRequest(BudgetError);
        }

        if (!verifyPassword(body.Password))
        {
            return WrongPassword();
        }

        return await RelayCommandAsync(agent, new ReplayCommandDto { Action = ReplayActions.Confirm, SessionIds = ids, BudgetUsd = body.BudgetUsd }, accepted: false, ct).ConfigureAwait(false);
    }

    internal static async Task<IResult> StartAsync(IReplayAgentClient? agent, Func<string?, bool> verifyPassword, string action, ReplayStartRequest? body, CancellationToken ct)
    {
        if (!ValidBudget(body?.BudgetUsd))
        {
            return BadRequest(BudgetError);
        }

        if (!verifyPassword(body?.Password))
        {
            return WrongPassword();
        }

        return await RelayCommandAsync(agent, new ReplayCommandDto { Action = action, BudgetUsd = body?.BudgetUsd }, accepted: true, ct).ConfigureAwait(false);
    }

    internal static Task<IResult> CancelAsync(IReplayAgentClient? agent, CancellationToken ct) =>
        RelayCommandAsync(agent, new ReplayCommandDto { Action = ReplayActions.Cancel }, accepted: false, ct);

    internal static async Task<IResult> PairAsync(IReplayAgentClient? agent, bool granted, int index, CancellationToken ct)
    {
        if (!granted)
        {
            return EvaluationRunEndpoints.GrantExpired();
        }

        if (index < 0)
        {
            return BadRequest("No such pair.");
        }

        return agent is null
            ? NotConnected()
            : await RecallEndpoints.RelayAsync(() => agent.GetPairAsync(new ReplayPairRequestDto { Index = index }, ct), Results.Ok).ConfigureAwait(false);
    }

    internal static async Task<IResult> OpenPairAsync(IReplayAgentClient? agent, bool granted, ReplayOpenPairRequest? body, CancellationToken ct)
    {
        if (!granted)
        {
            return EvaluationRunEndpoints.GrantExpired();
        }

        if (!ValidKey(body?.ComparisonId) || !ValidKey(body?.PointId))
        {
            return BadRequest("Choose a comparison and a point.");
        }

        var request = new ReplayPairRequestDto { ComparisonId = body!.ComparisonId!.Trim(), PointId = body.PointId!.Trim() };
        return agent is null ? NotConnected() : await RecallEndpoints.RelayAsync(() => agent.GetPairAsync(request, ct), Results.Ok).ConfigureAwait(false);
    }

    internal static async Task<IResult> ChooseAsync(IReplayAgentClient? agent, bool granted, int index, ReplayChoiceRequest? body, CancellationToken ct)
    {
        if (!granted)
        {
            return EvaluationRunEndpoints.GrantExpired();
        }

        var choice = body?.Choice;
        if (index < 0 || (choice is not null && !Choices.Contains(choice, StringComparer.Ordinal)))
        {
            return BadRequest("Choose A, B or tie.");
        }

        return agent is null
            ? NotConnected()
            : await RecallEndpoints.RelayAsync(() => agent.ChooseAsync(new ReplayChoiceDto(index, choice), ct), Results.Ok).ConfigureAwait(false);
    }

    /// <summary>The owner is done choosing: the judge's choices are revealed and the agreement goes into the report (grant, not the password again).</summary>
    internal static Task<IResult> SubmitCalibrationAsync(IReplayAgentClient? agent, bool granted, CancellationToken ct) =>
        granted
            ? RelayCommandAsync(agent, new ReplayCommandDto { Action = ReplayActions.SubmitCalibration }, accepted: false, ct)
            : Task.FromResult(EvaluationRunEndpoints.GrantExpired());

    internal static async Task<IResult> SimulateAsync(IReplayAgentClient? agent, Func<string?, bool> verifyPassword, ReplaySimulateRequest? body, CancellationToken ct)
    {
        var ids = (body?.SessionIds ?? []).Select(id => id?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        if (body is null || ids.Count is 0 or > MaxSimulatedSessions || ids.Any(id => id.Length is 0 or > MaxTextLength))
        {
            return BadRequest($"Choose 1–{MaxSimulatedSessions} of the confirmed sessions to simulate.");
        }

        if (!ValidBudget(body.BudgetUsd))
        {
            return BadRequest(BudgetError);
        }

        if (!verifyPassword(body.Password))
        {
            return WrongPassword();
        }

        return await RelayCommandAsync(agent, new ReplayCommandDto { Action = ReplayActions.Simulate, SessionIds = ids, BudgetUsd = body.BudgetUsd }, accepted: true, ct).ConfigureAwait(false);
    }

    internal static async Task<IResult> OpenSimulationAsync(IReplayAgentClient? agent, bool granted, ReplayOpenSimulationRequest? body, CancellationToken ct)
    {
        if (!granted)
        {
            return EvaluationRunEndpoints.GrantExpired();
        }

        if (!ValidKey(body?.SessionId) || !ValidKey(body?.ConfigurationId))
        {
            return BadRequest("Choose a session and a configuration.");
        }

        var request = new ReplaySimulationRequestDto(body!.SessionId!.Trim(), body.ConfigurationId!.Trim());
        return agent is null ? NotConnected() : await RecallEndpoints.RelayAsync(() => agent.GetSimulationAsync(request, ct), Results.Ok).ConfigureAwait(false);
    }

    internal static bool ValidBudget(double? budget) =>
        budget is null || (double.IsFinite(budget.Value) && budget.Value > 0 && budget.Value <= MaxBudgetUsd);

    private static bool ValidKey(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxTextLength;

    // A refusal by the run (already running, not confirmed, …) is a 409 carrying the run, like the evaluation run.
    private static async Task<IResult> RelayCommandAsync(IReplayAgentClient? agent, ReplayCommandDto command, bool accepted, CancellationToken ct) =>
        agent is null
            ? NotConnected()
            : await RecallEndpoints.RelayAsync(
                () => agent.ControlAsync(command, ct),
                result => !result.Ok
                    ? Results.Json(result, statusCode: 409)
                    : accepted ? Results.Accepted(null as string, result) : Results.Ok(result)).ConfigureAwait(false);

    private static IResult BadRequest(string error) => Results.Json(new { error }, statusCode: 400);

    private static IResult WrongPassword() => Results.Json(new { error = "The password is not correct." }, statusCode: 403);

    private static IResult NotConnected() => Results.Json(new { error = "Agent not connected" }, statusCode: 503);
}
