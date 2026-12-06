using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>What an update reads: rows after the cursors, in the private channels, not older than <see cref="NotBefore"/>.</summary>
/// <param name="AfterMessageId">Read <c>Messages.Id &gt;</c> this.</param>
/// <param name="AfterEventSeq">Read <c>Events.Seq &gt;</c> this.</param>
/// <param name="NotBefore">Skip rows older than this (now − TTL).</param>
/// <param name="Channels">Private channel ids.</param>
/// <param name="Limit">Newest rows kept per table.</param>
public sealed record WorkingMemoryInputQuery(long AfterMessageId, long AfterEventSeq, DateTimeOffset NotBefore, IReadOnlyCollection<string> Channels, int Limit);

/// <summary>The rows of an update and the cursors to store with its version.</summary>
/// <param name="Messages">Owner/assistant rows (categories Normal, Proactive, External), oldest first.</param>
/// <param name="Events">First <c>delivery_attempted</c> and <c>tool_result</c> events, oldest first.</param>
/// <param name="MessageCursor">Highest <c>Messages.Id</c> at read time.</param>
/// <param name="EventCursor">Highest <c>Events.Seq</c> at read time.</param>
/// <param name="UnverifiedMessageIds">Proactive rows with no recorded origin run (older rows, or stored outside a run): read as external text.</param>
public sealed record WorkingMemoryInputRows(
    IReadOnlyList<MessageRecord> Messages,
    IReadOnlyList<EventRecord> Events,
    long MessageCursor,
    long EventCursor,
    IReadOnlySet<long>? UnverifiedMessageIds = null)
{
    /// <summary>The unverified row ids (never null).</summary>
    public IReadOnlySet<long> UnverifiedMessageIds { get; } = UnverifiedMessageIds ?? new HashSet<long>();
}

/// <summary>Working-memory versions in <c>messages.db</c> (implemented by <c>MessageStore</c>).</summary>
public interface IWorkingMemoryStore
{
    /// <summary>The newest version, or null when none was ever written.</summary>
    Task<WorkingMemoryVersion?> GetLatestWorkingMemoryAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="version"/> when the newest stored version is <paramref name="expectedVersion"/> (0 = none);
    /// <paramref name="version"/>.Version must be <paramref name="expectedVersion"/> + 1. False on a conflict (nothing written).
    /// Keeps the newest 20 versions and appends a content-free <c>working_memory_updated</c> event.
    /// </summary>
    Task<bool> TryWriteWorkingMemoryAsync(WorkingMemoryVersion version, int expectedVersion, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every version and writes an empty marker version (next number, cursors at the current maxima) so the
    /// next update starts after the clear; returns how many non-marker versions were deleted. With nothing stored (or an empty latest version) the clear
    /// is a no-op only while Part A is off; with Part A on the marker still bumps the version (an in-flight writer conflicts), without an event.
    /// </summary>
    Task<int> ClearWorkingMemoryAsync(string reason, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Reads the rows of an update.</summary>
    Task<WorkingMemoryInputRows> ReadWorkingMemoryInputAsync(WorkingMemoryInputQuery query, CancellationToken cancellationToken);
}
