using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Feeds <see cref="IEvidenceValueCache"/> (spec §5): the values of every successful tool result's full body when it
/// is recorded, and the owner-stated values of a run's triggering message. Never throws: a failure is counted and the
/// run's evidence is marked incomplete.
/// </summary>
public sealed partial class EvidenceCapture
{
    // Tools whose result only echoes what the agent itself said, wrote or did (sends, stored messages, delivery
    // reports, recalled memory, notes, todos, tasks, subagent output): never evidence for its own values.
    private static readonly FrozenSet<string> nonEvidenceTools = FrozenSet.ToFrozenSet(
        [
            "send_message", "no_reply", "transfer_session", "revert_transfer",
            "event_get", "history_read", "history_search", "history_list_channels",
            "memory_search", "memory_get", "memory_ingest", "memory_update", "memory_delete",
            "self_notes_read", "self_notes_write", "context_bootstrap_update",
            "todos_read", "todos_write", "todos_delete",
            "list_tasks", "schedule_task", "session_timer",
            "sub_agent_read", "sub_agent_send", "sub_agent_set_goal", "sub_agent_start", "sub_agent_stop",
            "notify_mutes_list", "notify_mute", "notify_unmute",
        ],
        StringComparer.Ordinal);

    private readonly IEvidenceValueCache cache;
    private readonly Func<GroundingOptions> options;
    private readonly TimeZoneInfo zone;
    private readonly TimeProvider time;
    private readonly ILogger<EvidenceCapture> logger;
    private readonly GroundingMetrics? metrics;

    /// <summary>Creates the capture; <paramref name="zone"/> is the owner's zone (<c>OwnerClock.Zone</c>).</summary>
    public EvidenceCapture(IEvidenceValueCache cache, Func<GroundingOptions> options, TimeZoneInfo zone, TimeProvider time, ILogger<EvidenceCapture> logger, GroundingMetrics? metrics = null)
    {
        this.cache = cache;
        this.options = options;
        this.zone = zone;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <summary>Whether grounding is on (also gates the system-prompt note).</summary>
    public bool Enabled => this.options().Enabled;

    /// <summary>True when <paramref name="toolName"/>'s results count as evidence.</summary>
    public static bool IsEvidenceTool(string toolName) => !nonEvidenceTools.Contains(toolName);

    /// <summary>Captures the values of tool result <paramref name="evidenceId"/> (its full, untruncated <paramref name="body"/>).</summary>
    public void CaptureResult(RunProvenance? run, string evidenceId, string toolName, string body)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var opts = this.options();
        if (!opts.Enabled || run is null || string.IsNullOrEmpty(body) || !IsEvidenceTool(toolName))
        {
            return;
        }

        var context = new ExtractionContext(this.zone, this.time.GetUtcNow());
        try
        {
            var outcome = JsonEvidenceExtractor.ExtractWithStatus(body, context, opts.MaxValuesPerResult, opts.MaxEvidenceBytes);
            if (outcome.TimedOut)
            {
                this.metrics?.ExtractFailure("timeout");
            }

            this.cache.AddResult(run, evidenceId, outcome.Values, failed: outcome.Truncated || outcome.TimedOut);
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            this.metrics?.ExtractFailure(ex is RegexMatchTimeoutException ? "timeout" : "exception");
            this.LogExtractFailed(evidenceId, ex.GetType().Name);
            this.cache.AddResult(run, evidenceId, [], failed: true);
        }
    }

    /// <summary>Captures the values the owner stated in the text that started <paramref name="run"/> (see <see cref="OwnerStatedText"/>).</summary>
    public void CaptureOwner(RunProvenance? run, string? ownerText)
    {
        var opts = this.options();
        if (!opts.Enabled || run is null || string.IsNullOrWhiteSpace(ownerText))
        {
            return;
        }

        var extraction = ValueExtractor.Extract(ownerText, new ExtractionContext(this.zone, this.time.GetUtcNow()), opts.MaxValuesPerResult);
        this.cache.AddOwner(run, [.. extraction.Values.Select(EvidenceValue.From)]);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not extract evidence values from {EvidenceId}: {ErrorType}")]
    private partial void LogExtractFailed(string evidenceId, string errorType);
}
