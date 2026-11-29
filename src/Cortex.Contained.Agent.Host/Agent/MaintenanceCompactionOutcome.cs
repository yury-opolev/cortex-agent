namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Outcome of a compaction (reported to the nightly digest refresh; the live trigger sites ignore it).</summary>
public enum MaintenanceCompactionOutcome
{
    /// <summary>No in-memory session for the conversation.</summary>
    NoSession,

    /// <summary>A turn is generating or messages are pending; nothing was done.</summary>
    Busy,

    /// <summary>The session never writes a digest (scheduled/composer sessions).</summary>
    NotPersisted,

    /// <summary>Not enough history beyond the recent window.</summary>
    TooShort,

    /// <summary>Merged into the digest and evicted.</summary>
    Merged,

    /// <summary>The merge failed; the previous text was kept with a gap and the segment evicted.</summary>
    Fallback,

    /// <summary>A reset, reseed or purge happened meanwhile; nothing written.</summary>
    Superseded,

    /// <summary>Another write advanced the digest version; nothing written.</summary>
    Conflict,

    /// <summary>The caller cancelled (shutdown or an arriving message); history and digest unchanged.</summary>
    Cancelled,

    /// <summary>Storage or unexpected error.</summary>
    Failed,
}
