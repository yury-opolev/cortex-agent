using System.Collections.Frozen;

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

    // A memory is not evidence for itself.
    private static readonly FrozenSet<string> memoryTools = FrozenSet.ToFrozenSet(
        ["memory_search", "memory_get", "memory_ingest", "memory_update", "memory_delete"],
        StringComparer.Ordinal);

    private readonly Lock gate = new();
    private readonly List<string> ids = [];
    private IReadOnlyList<string> inherited = [];

    /// <summary>True when the result of <paramref name="toolName"/> may back a memory.</summary>
    public static bool CountsAsEvidence(string toolName) => !memoryTools.Contains(toolName);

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

    /// <summary>Evidence of another run (e.g. the subagent a follow-up turn reports on), newest first; used after this run's own.</summary>
    public void Inherit(IReadOnlyList<string> newestFirst)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);
        lock (this.gate)
        {
            this.inherited = newestFirst;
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
