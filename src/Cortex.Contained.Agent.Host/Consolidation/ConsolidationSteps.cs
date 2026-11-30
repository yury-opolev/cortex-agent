namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Names of the nightly consolidation steps, in their fixed run order (spec §2.1).</summary>
public static class ConsolidationSteps
{
    /// <summary>(a) Existing maintenance hooks (compaction, run-history purge, proposal expiry).</summary>
    public const string Hooks = "hooks";

    /// <summary>(c) Memory hygiene: contradicted, superseded and expired memories.</summary>
    public const string Hygiene = "memory_hygiene";

    /// <summary>(b) Digest refresh of idle conversations.</summary>
    public const string Digests = "digests";

    /// <summary>(d) Daily review: lessons from the day's feedback.</summary>
    public const string Review = "review";

    /// <summary>(d) Curate: lessons become line-level proposals.</summary>
    public const string Curate = "curate";

    /// <summary>Run order: hygiene runs before digests so a digest never re-cites a fact invalidated the same night.</summary>
    public static readonly IReadOnlyList<string> Order = [Hooks, Hygiene, Digests, Review, Curate];

    /// <summary>Position of <paramref name="stepName"/> in <see cref="Order"/>; unknown names sort last.</summary>
    public static int IndexOf(string stepName)
    {
        for (var i = 0; i < Order.Count; i++)
        {
            if (string.Equals(Order[i], stepName, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return int.MaxValue;
    }
}
