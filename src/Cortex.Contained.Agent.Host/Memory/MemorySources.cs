using System.Globalization;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>What a memory source reference points at.</summary>
public enum MemorySourceKind
{
    /// <summary><c>msg:&lt;rowId&gt;</c>: a recorded message in <c>messages.db</c>.</summary>
    Message,

    /// <summary><c>inferred:msg:&lt;rowId&gt;</c>: a likely message found by the one-time backfill (not recorded).</summary>
    InferredMessage,

    /// <summary><c>owner-edit:&lt;yyyy-mm-dd&gt;</c>: the owner created or edited the memory in the Bridge.</summary>
    OwnerEdit,

    /// <summary><c>ev_&lt;id&gt;</c>: a tool result in the event log.</summary>
    Event,

    /// <summary>Anything else.</summary>
    Unknown,
}

/// <summary>One parsed source reference.</summary>
/// <param name="Reference">The stored string.</param>
/// <param name="Kind">What it points at.</param>
/// <param name="MessageId">The message row id for <see cref="MemorySourceKind.Message"/> and <see cref="MemorySourceKind.InferredMessage"/>.</param>
/// <param name="Date">The date of an owner edit (<c>yyyy-mm-dd</c>).</param>
public readonly record struct MemorySourceRef(string Reference, MemorySourceKind Kind, long? MessageId, string? Date);

/// <summary>
/// The meaning of a memory's <c>Sources</c> (memory-mcp stores them as opaque strings): reference formats,
/// parsing, and the merge rule (deduplicated, at most <see cref="MaxSources"/>, oldest dropped first).
/// References carry ids only, never text.
/// </summary>
public static class MemorySources
{
    /// <summary>Most references kept per memory.</summary>
    public const int MaxSources = 20;

    /// <summary>Prefix of a recorded message reference.</summary>
    public const string MessagePrefix = "msg:";

    /// <summary>Prefix of a backfilled (inferred) reference.</summary>
    public const string InferredPrefix = "inferred:";

    /// <summary>Prefix of an owner edit.</summary>
    public const string OwnerEditPrefix = "owner-edit:";

    /// <summary>Prefix of an event-log evidence id.</summary>
    public const string EventPrefix = "ev_";

    /// <summary>
    /// The system-prompt rule (truthfulness): check a remembered fact's source before doubting or
    /// retracting it.
    /// </summary>
    public const string TruthfulnessRule =
        "\n\n## Truthfulness about remembered facts\n"
        + "Before you doubt, correct or retract something you remembered, open its source (history_read with the message id, "
        + "or event_get). Retract only if the source contradicts it; if the source is unknown, say you are not sure instead "
        + "of apologising.";

    /// <summary>
    /// The system-prompt memory section: what long-term memory is for, not how to use it. Appended right before
    /// <see cref="TruthfulnessRule"/> while the memory tools are enabled; static, so the prompt cache is unaffected.
    /// </summary>
    public const string MemorySection =
        "\n\n## Memory\n"
        + "You have a long-term memory of what you have learned about the owner across conversations: their preferences, "
        + "facts about their life, plans and past decisions. It is not in this prompt. Look it up with `memory_search` "
        + "whenever what you know about the owner could matter; past conversations themselves are in `history_search`.";

    /// <summary><c>msg:&lt;rowId&gt;</c>.</summary>
    public static string Message(long rowId) => MessagePrefix + rowId.ToString(CultureInfo.InvariantCulture);

    /// <summary><c>inferred:msg:&lt;rowId&gt;</c>.</summary>
    public static string Inferred(long rowId) => InferredPrefix + Message(rowId);

    /// <summary><c>owner-edit:&lt;yyyy-mm-dd&gt;</c> (UTC date).</summary>
    public static string OwnerEdit(DateTimeOffset at) =>
        OwnerEditPrefix + at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Reference prefixes the store's source cap evicts before any other (evidence ids), mirroring <see cref="Merge"/>.</summary>
    public static readonly IReadOnlyCollection<string> EvictFirstPrefixes = [EventPrefix];

    /// <summary>Most evidence ids a single memory write cites.</summary>
    public const int MaxEvidencePerWrite = 5;

     /// <summary>
    /// What the running turn cites for a memory it writes, in storage order (oldest first, so the last entry is the
    /// most prominent): up to <see cref="MaxEvidencePerWrite"/> evidence ids of the run's successful tool results
    /// (oldest to newest; a follow-up on a subagent adds the subagent's before its own newest), then the user message
    /// (<c>msg:&lt;rowId&gt;</c>) when the turn started from one. Empty when there is neither.
    /// </summary>
    public static IReadOnlyList<string> CurrentTurn()
    {
        var run = Events.RunScope.Current;
        if (run is null)
        {
            return [];
        }

        var sources = new List<string>(1 + MaxEvidencePerWrite);
        sources.AddRange(run.Evidence.Resolve(MaxEvidencePerWrite).Reverse());
        if (run.UserMessageRowId is { } rowId && rowId > 0)
        {
            sources.Add(Message(rowId));
        }

        return sources;
    }
   /// <summary>
    /// <paramref name="existing"/> followed by the new references of <paramref name="added"/>, each once
    /// (first position wins), blanks dropped, capped at <see cref="MaxSources"/>: evidence ids are dropped first (oldest first), then other references; owner edits stay.
    /// </summary>
    public static IReadOnlyList<string> Merge(IEnumerable<string>? existing, IEnumerable<string>? added)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>();
        foreach (var reference in (existing ?? []).Concat(added ?? []))
        {
            if (!string.IsNullOrWhiteSpace(reference) && seen.Add(reference))
            {
                merged.Add(reference);
            }
        }

        return merged.Count > MaxSources ? Cap(merged) : merged;
    }

    // Over the cap, owner-edit markers stay (they guard a memory against automatic deletion, mirroring the store's
    // pinned prefixes); evidence ids (ev_) go first, oldest first, then the other references oldest first, so the
    // owner's message and edits outlive tool-result evidence.
    private static List<string> Cap(List<string> merged)
    {
        var pinned = merged.Count(IsOwnerEdit);
        var excess = Math.Max(merged.Count - Math.Max(MaxSources, pinned), 0);
        var drop = new HashSet<int>();
        for (var i = 0; i < merged.Count && drop.Count < excess; i++)
        {
            if (IsEvent(merged[i]))
            {
                drop.Add(i);
            }
        }

        for (var i = 0; i < merged.Count && drop.Count < excess; i++)
        {
            if (!IsOwnerEdit(merged[i]) && !drop.Contains(i))
            {
                drop.Add(i);
            }
        }

        return [.. merged.Where((_, i) => !drop.Contains(i))];
    }

    private static bool IsEvent(string reference) => reference.StartsWith(EventPrefix, StringComparison.Ordinal);
    private static bool IsOwnerEdit(string reference) => reference.StartsWith(OwnerEditPrefix, StringComparison.Ordinal);

    /// <summary>Classifies <paramref name="reference"/>.</summary>
    public static MemorySourceRef Parse(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.StartsWith(InferredPrefix + MessagePrefix, StringComparison.Ordinal))
        {
            return TryId(reference.AsSpan(InferredPrefix.Length + MessagePrefix.Length), out var inferred)
                ? new MemorySourceRef(reference, MemorySourceKind.InferredMessage, inferred, null)
                : Unknown(reference);
        }

        if (reference.StartsWith(MessagePrefix, StringComparison.Ordinal))
        {
            return TryId(reference.AsSpan(MessagePrefix.Length), out var id)
                ? new MemorySourceRef(reference, MemorySourceKind.Message, id, null)
                : Unknown(reference);
        }

        if (reference.StartsWith(OwnerEditPrefix, StringComparison.Ordinal))
        {
            return new MemorySourceRef(reference, MemorySourceKind.OwnerEdit, null, reference[OwnerEditPrefix.Length..]);
        }

        return reference.StartsWith(EventPrefix, StringComparison.Ordinal) && reference.Length > EventPrefix.Length
            ? new MemorySourceRef(reference, MemorySourceKind.Event, null, null)
            : Unknown(reference);
    }

    /// <summary>Row ids of the recorded (<c>msg:</c>) references, in order; inferred ones and other kinds are ignored.</summary>
    public static IReadOnlyList<long> RecordedMessageIds(IEnumerable<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources.Select(Parse).Where(s => s.Kind == MemorySourceKind.Message).Select(s => s.MessageId!.Value).ToList();
    }

    /// <summary>Row ids of every message reference, recorded (<c>msg:</c>) or inferred (<c>inferred:msg:</c>).</summary>
    public static IReadOnlyList<long> ReferencedMessageIds(IEnumerable<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources.Select(Parse).Where(s => s.MessageId is not null).Select(s => s.MessageId!.Value).ToList();
    }

    /// <summary>Both reference forms (<c>msg:</c> and <c>inferred:msg:</c>) for each of <paramref name="messageIds"/>.</summary>
    public static IReadOnlyList<string> ReferencesTo(IEnumerable<long> messageIds)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        return messageIds.SelectMany(id => new[] { Message(id), Inferred(id) }).ToList();
    }

    private static bool TryId(ReadOnlySpan<char> text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private static MemorySourceRef Unknown(string reference) => new(reference, MemorySourceKind.Unknown, null, null);
}
