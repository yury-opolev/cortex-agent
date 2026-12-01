using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>One memory_verify input.</summary>
/// <param name="Transcript">The review chunk (lines and refs), exactly as the reviewer would see it, without signals.</param>
/// <param name="OwnerMessages">The chunk's owner messages (role <c>user</c>, category <c>Normal</c>): search queries and the only evidence.</param>
/// <param name="MessageRefs">Every <c>msg:</c> ref of the chunk, in line order.</param>
/// <param name="LastMessageAt">Timestamp of the chunk's latest message.</param>
/// <param name="FirstMessageAt">Timestamp of the chunk's earliest message: memories extracted from the chunk are created at or after it.</param>
public sealed record VerifyChunk(ReviewChunk Transcript, IReadOnlyList<MessageRecord> OwnerMessages, IReadOnlyList<string> MessageRefs, DateTimeOffset LastMessageAt, DateTimeOffset FirstMessageAt);

/// <summary>Chunks a day's conversation for memory_verify with the same rules as the review (<see cref="ReviewTranscript.Build"/>).</summary>
public static class VerifyChunks
{
    /// <summary>The day's chunks (empty when there are no messages).</summary>
    public static IReadOnlyList<VerifyChunk> Build(IReadOnlyList<MessageRecord> messages, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(zone);
        var byRef = new Dictionary<string, MessageRecord>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            byRef.TryAdd(MemorySources.Message(message.Id), message);
        }

        return [.. ReviewTranscript.Build(messages, [], zone).Select(chunk =>
        {
            var rows = chunk.Refs.Select(reference => byRef[reference]).ToList();
            return new VerifyChunk(chunk, [.. rows.Where(IsOwner)], chunk.Refs, rows.Max(row => row.Timestamp), rows.Min(row => row.Timestamp));
        })];
    }

    /// <summary>True for the owner's own words (role <c>user</c>, category <c>Normal</c>), as <see cref="RefTrustResolver"/> classifies them.</summary>
    public static bool IsOwner(MessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return string.Equals(message.Role, "user", StringComparison.Ordinal) && message.Category == MessageCategory.Normal;
    }
}
