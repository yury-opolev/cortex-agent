using System.Globalization;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// Every proactive send of the last <see cref="StateSnapshotConfig.RecentHours"/> on every channel,
/// with provenance (who sent it, state, evidence) — including sends by scheduled tasks and subagents
/// in other sessions — so "I didn't send that" is answerable at a glance.
/// </summary>
public sealed class DeliveriesProjection : IStateProjection
{
    /// <summary>Rows read per build: enough to count what does not fit.</summary>
    internal const int QueryLimit = 50;

    private readonly IEventLog events;
    private readonly IOptionsMonitor<StateSnapshotConfig> options;
    private readonly IStorageState? storage;

    /// <summary>Creates the projection; with <paramref name="storage"/> it never waits for a storage key.</summary>
    public DeliveriesProjection(IEventLog events, IOptionsMonitor<StateSnapshotConfig> options, IStorageState? storage = null)
    {
        this.events = events;
        this.options = options;
        this.storage = storage;
    }

    /// <inheritdoc />
    public string Name => "deliveries";

    /// <inheritdoc />
    public int Order => 20;

    /// <inheritdoc />
    public int BudgetChars => 700;

    /// <inheritdoc />
    public async ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return new StateSection(this.Name, "unavailable (storage locked)", 0);
        }

        var config = this.options.CurrentValue;
        var deliveries = await this.events
            .ListRecentDeliveriesAsync(context.Now.AddHours(-config.RecentHours), QueryLimit, cancellationToken)
            .ConfigureAwait(false);
        if (deliveries.Count == 0)
        {
            return null;
        }

        var lines = deliveries.Select(d => FormatLine(d, context)).ToList();
        var (body, omitted) = StateLines.Fit(lines, budgetChars, config.MaxItemsPerSection);
        return new StateSection(this.Name, body, omitted);
    }

    /// <summary><c>07:01 → discord-dm · by scheduled_task "label" (task t_1) · acknowledged · ev_… (3 evidence)</c>.</summary>
    internal static string FormatLine(RecentDelivery delivery, StateContext context)
    {
        var author = delivery.AuthorKind;
        if (!string.IsNullOrWhiteSpace(delivery.Producer))
        {
            author += " \"" + PromptText.Sanitize(delivery.Producer) + "\"";
        }

        if (!string.IsNullOrWhiteSpace(delivery.AuthorId))
        {
            author += " (" + AuthorIdLabel(delivery.AuthorKind) + " " + PromptText.Sanitize(delivery.AuthorId) + ")";
        }

        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"{StateTime.Clock(delivery.AttemptedAt, context.Now, context.Clock.Zone)} → {delivery.ChannelId ?? "?"} · by {author} · {delivery.State} · {delivery.AttemptEventId} ({delivery.EvidenceCount} evidence)");
        return delivery.Grounding is { } counts
            && GroundingRenderer.TailFragment(counts.Grounded, counts.Owner, counts.Ungrounded, counts.Partial) is { } grounding
            ? line + " · " + grounding
            : line;
    }

    private static string AuthorIdLabel(string authorKind) => authorKind switch
    {
        AuthorKinds.ScheduledTask => "task",
        AuthorKinds.Subagent => "subagent",
        AuthorKinds.Timer => "timer",
        _ => "id",
    };
}
