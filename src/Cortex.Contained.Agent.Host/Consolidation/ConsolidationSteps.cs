namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Names of the nightly consolidation steps, in their fixed run order (spec §2.1).</summary>
public static class ConsolidationSteps
{
    /// <summary>(a) Existing maintenance hooks (compaction, run-history purge, proposal expiry).</summary>
    public const string Hooks = "hooks";

    /// <summary>(c) Memory hygiene: contradicted, superseded and expired memories.</summary>
    public const string Hygiene = "memory_hygiene";

    /// <summary>(c2) Memory verify: related memories checked against the owner's words of the previous days.</summary>
    public const string Verify = "memory_verify";

    /// <summary>(c3) Memory index: the topic map of what the memories are about, shown to the agent on every turn.</summary>
    public const string Index = "memory_index";

    /// <summary>(b) Digest refresh of idle conversations.</summary>
    public const string Digests = "digests";

    /// <summary>(d) Daily review: lessons from the day's feedback.</summary>
    public const string Review = "review";

    /// <summary>(d) Curate: lessons become line-level proposals.</summary>
    public const string Curate = "curate";

    /// <summary>
    /// Run order: hygiene and verify run before digests so a digest never re-cites a fact invalidated or corrected the same
    /// night; the index follows verify so it maps the memories as corrected that night.
    /// </summary>
    public static readonly IReadOnlyList<string> Order = [Hooks, Hygiene, Verify, Index, Digests, Review, Curate];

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
