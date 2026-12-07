using System.Text;
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>Where a stored index version came from (column <c>Source</c>).</summary>
public static class MemoryIndexSources
{
    /// <summary>Built by the nightly <c>memory_index</c> step.</summary>
    public const string Nightly = "nightly";

    /// <summary>The empty marker a clear leaves behind (never rendered or shown).</summary>
    public const string Cleared = "cleared";

    /// <summary>Written by the pruner when a memory was deleted or retitled: keywords no current title supports were dropped (no LLM).</summary>
    public const string Prune = "prune";
}

/// <summary>Why the index was cleared or pruned (event <c>memory_index_cleared.reason</c>, logs).</summary>
public static class MemoryIndexClearReasons
{
    /// <summary>Memory is switched off (nightly step).</summary>
    public const string MemoryDisabled = "memory_disabled";

    /// <summary>The owner deleted all memories.</summary>
    public const string MemoryReset = "memory_reset";

    /// <summary>The owner reset the whole tenant.</summary>
    public const string ResetAll = "reset_all";

    /// <summary>Memories were imported.</summary>
    public const string Import = "import";

    /// <summary>A history purge deleted the memories that depended on the purged messages.</summary>
    public const string HistoryPurge = "history_purge";

    /// <summary>The owner deleted quarantined memories on the Recall page (clear), or any single memory was deleted (prune).</summary>
    public const string MemoryDelete = "memory_delete";

    /// <summary>A memory's title (or an untitled memory's first 80 content characters) was edited (prune).</summary>
    public const string MemoryEdit = "memory_edit";
}

/// <summary>Outcomes of a <c>memory_index</c> run (metric tag <c>outcome</c>; step counter <c>index_&lt;outcome&gt;</c>).</summary>
public static class MemoryIndexOutcomes
{
    /// <summary>A new version was stored (also an empty one for zero memories).</summary>
    public const string Built = "built";

    /// <summary>Same (id, title) pairs as the live version: no call.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>The output failed validation; the previous index is kept.</summary>
    public const string Rejected = "rejected";

    /// <summary>Memory is disabled and a built index was cleared.</summary>
    public const string Cleared = "cleared";

    /// <summary>The call failed (provider error, empty answer, timeout); the previous index is kept.</summary>
    public const string Failed = "failed";

    /// <summary>A clear happened during the build; the build was dropped.</summary>
    public const string Conflict = "conflict";

    /// <summary>A deleted or retitled memory took keywords with it; the stored index was pruned (no LLM).</summary>
    public const string Pruned = "pruned";
}

/// <summary>One stored version of the memory index.</summary>
/// <param name="Version">+1 per write (markers included), so versions stay monotonic.</param>
/// <param name="Content">The topic lines (<c>- topic: keyword, …</c>), empty for zero memories and for markers.</param>
/// <param name="Fingerprint">SHA-256 of the (id, title) pairs it was built from; null for markers.</param>
/// <param name="MemoryCount">Memories it was built from.</param>
/// <param name="BuiltAt">When it was written.</param>
/// <param name="Source">A <see cref="MemoryIndexSources"/> value.</param>
public sealed record MemoryIndexVersion(int Version, string Content, string? Fingerprint, int MemoryCount, DateTimeOffset BuiltAt, string Source)
{
    /// <summary>True for the empty marker a clear leaves behind.</summary>
    public bool IsMarker => string.Equals(this.Source, MemoryIndexSources.Cleared, StringComparison.Ordinal);
}

/// <summary>A memory as the index sees it (the title stays in memory; never logged).</summary>
/// <param name="MemoryId">Memory id.</param>
/// <param name="Title">Its title, or a stand-in from its content (<see cref="MemoryIndexTitles.For"/>).</param>
public sealed record MemoryIndexTitle(string MemoryId, string Title);

/// <summary>Stand-in titles and the content-free fingerprint of a set of titles.</summary>
public static class MemoryIndexTitles
{
    /// <summary>Content characters that stand in for a missing title (the spec's derivation; titles themselves are never cut).</summary>
    public const int UntitledChars = 80;

    /// <summary>The trimmed title, or — when it is blank — the first <see cref="UntitledChars"/> characters of the trimmed content (never splitting a surrogate pair).</summary>
    public static string For(string? title, string? content)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            return title.Trim();
        }

        var text = (content ?? string.Empty).Trim();
        if (text.Length <= UntitledChars)
        {
            return text;
        }

        var end = char.IsHighSurrogate(text[UntitledChars - 1]) ? UntitledChars - 1 : UntitledChars;
        return text[..end];
    }

    /// <summary>SHA-256 hex over <c>id U+001F title U+001E</c> of every title, sorted by id (ordinal).</summary>
    public static string Fingerprint(IEnumerable<MemoryIndexTitle> titles)
    {
        ArgumentNullException.ThrowIfNull(titles);
        var builder = new StringBuilder();
        foreach (var title in titles.OrderBy(t => t.MemoryId, StringComparer.Ordinal))
        {
            builder.Append(title.MemoryId).Append('\u001F').Append(title.Title).Append('\u001E');
        }

        return EventHashing.Sha256Hex(builder.ToString());
    }
}
