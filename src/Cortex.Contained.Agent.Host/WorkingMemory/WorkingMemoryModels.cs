using System.Text.Json;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>One active thread of the owner's life and conversations.</summary>
public sealed record WorkingMemoryThread
{
    /// <summary>Stable <c>wm_…</c> id, kept while the thread lives.</summary>
    public required string Id { get; init; }

    /// <summary>Short name ("Gym session").</summary>
    public required string Title { get; init; }

    /// <summary>Present-tense notes on what is going on and what is next (never truncated).</summary>
    public required string State { get; init; }

    /// <summary>Canonical channels of the turns that last touched it (set by code).</summary>
    public IReadOnlyList<string> Channels { get; init; } = [];

    /// <summary>When the thread started (set by code from its first refs).</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When a turn last touched it (set by code from its newest refs).</summary>
    public required DateTimeOffset TouchedAt { get; init; }

    /// <summary>Up to 3 <c>msg:</c> / <c>ev_</c> references of the turns that touched it.</summary>
    public IReadOnlyList<string> Refs { get; init; } = [];

    /// <summary>
    /// Up to 3 references of the owner's own messages that back the thread. Only the owner's words create a thread or extend
    /// its life; a thread with none (older data, or edits citing only assistant/external text) is not rendered.
    /// </summary>
    public IReadOnlyList<string> OwnerRefs { get; init; } = [];
}

/// <summary>One stored version of working memory.</summary>
/// <param name="Version">Monotonic version (never reused, also across clears).</param>
/// <param name="Threads">Threads, most relevant first.</param>
/// <param name="MessageCursor">Highest <c>Messages.Id</c> already read by an update.</param>
/// <param name="EventCursor">Highest <c>Events.Seq</c> already read by an update.</param>
/// <param name="Coalesced">Completed turns folded into this update (0 for a clear marker).</param>
/// <param name="UpdatedAt">When it was written.</param>
public sealed record WorkingMemoryVersion(
    int Version,
    IReadOnlyList<WorkingMemoryThread> Threads,
    long MessageCursor,
    long EventCursor,
    int Coalesced,
    DateTimeOffset UpdatedAt);

/// <summary>What an exchange line is.</summary>
public enum WorkingMemoryExchangeKind
{
    /// <summary>The owner's words.</summary>
    Owner,

    /// <summary>Emma's reply or proactive send.</summary>
    Assistant,

    /// <summary>Visible inbound text that is not the owner's (a coding agent).</summary>
    External,

    /// <summary>A tool result (content-free line).</summary>
    Tool,

    /// <summary>A delivery attempt (content-free line).</summary>
    Delivery,
}

/// <summary>One reflector input line.</summary>
/// <param name="Ref"><c>msg:&lt;rowId&gt;</c> or <c>ev_…</c>; the only refs an op may cite.</param>
/// <param name="Kind">What it is.</param>
/// <param name="ChannelId">Canonical channel.</param>
/// <param name="At">When it happened.</param>
/// <param name="Text">Single-line text.</param>
public sealed record WorkingMemoryExchange(string Ref, WorkingMemoryExchangeKind Kind, string ChannelId, DateTimeOffset At, string Text);

/// <summary>A content-free "a private turn completed" item for the update queue.</summary>
/// <param name="ConversationId">The conversation (session key).</param>
/// <param name="ChannelId">The private channel that makes it eligible.</param>
/// <param name="CorrelationId">The turn's correlation id.</param>
/// <param name="CompletedAt">When the turn completed.</param>
public sealed record WorkingMemoryTrigger(string ConversationId, string ChannelId, string CorrelationId, DateTimeOffset CompletedAt);

/// <summary>Storage JSON of the threads.</summary>
public static class WorkingMemoryJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Serializes <paramref name="threads"/>.</summary>
    public static string Serialize(IReadOnlyList<WorkingMemoryThread> threads) => JsonSerializer.Serialize(threads, Options);

    /// <summary>Deserializes threads (empty on null JSON).</summary>
    public static IReadOnlyList<WorkingMemoryThread> Deserialize(string json) =>
        JsonSerializer.Deserialize<List<WorkingMemoryThread>>(json, Options) ?? [];
}

/// <summary>Thread ids: <c>wm_</c> + 8 lowercase hex.</summary>
public static class WorkingMemoryIds
{
    /// <summary>Prefix of a thread id.</summary>
    public const string Prefix = "wm_";

    /// <summary>A new id not in <paramref name="taken"/>.</summary>
    public static string New(IReadOnlySet<string> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        while (true)
        {
            var id = Prefix + Guid.NewGuid().ToString("N")[..8];
            if (!taken.Contains(id))
            {
                return id;
            }
        }
    }
}
