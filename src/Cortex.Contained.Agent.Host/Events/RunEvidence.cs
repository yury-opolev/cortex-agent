using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>
/// The evidence ids (<c>ev_…</c>) of one run's successful tool results, in memory only and safe to append to from
/// concurrent tool calls. It is what a memory written during the run cites as its source. A restart forgets it, so
/// sources are best-effort (empty is acceptable).
/// </summary>
public sealed class RunEvidence
{
    /// <summary>Ids remembered per run; the oldest are dropped first.</summary>
    internal const int MaxKept = 50;

    private readonly Lock gate = new();
    private readonly List<string> ids = [];
    private readonly List<string> inherited = [];

    /// <summary>True when the result of <paramref name="toolName"/> may back a memory (not memory tools, sends, notes and other housekeeping).</summary>
    public static bool CountsAsEvidence(string toolName) => EvidenceCapture.IsEvidenceTool(toolName);

    /// <summary>Appends <paramref name="evidenceId"/> (a successful, recorded tool result).</summary>
    public void Add(string evidenceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceId);
        lock (this.gate)
        {
            this.ids.Add(evidenceId);
            if (this.ids.Count > MaxKept)
            {
                this.ids.RemoveAt(0);
            }
        }
    }

    /// <summary>Appends evidence of another run (e.g. a subagent a follow-up turn reports on), newest first; cited after this run's own and earlier inherited ids.</summary>
    public void Inherit(IReadOnlyList<string> newestFirst)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);
        lock (this.gate)
        {
            this.inherited.AddRange(newestFirst);
        }
    }

    /// <summary>This run's own ids, newest first.</summary>
    public IReadOnlyList<string> Own(int max)
    {
        lock (this.gate)
        {
            return [.. Enumerable.Reverse(this.ids).Take(max)];
        }
    }

    /// <summary>Up to <paramref name="max"/> ids to cite: this run's own, newest first, then the inherited ones.</summary>
    public IReadOnlyList<string> Resolve(int max)
    {
        lock (this.gate)
        {
            return [.. Enumerable.Reverse(this.ids).Concat(this.inherited).Distinct(StringComparer.Ordinal).Take(max)];
        }
    }
}
