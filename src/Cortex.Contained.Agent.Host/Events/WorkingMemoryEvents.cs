using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>Content-free working-memory events, written in the write transaction (never titles or states).</summary>
public static class WorkingMemoryEvents
{
    /// <summary>The event for a written <paramref name="version"/>.</summary>
    public static EventDraft Updated(WorkingMemoryVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var json = WorkingMemoryJson.Serialize(version.Threads);
        return new EventDraft(EventTypes.WorkingMemoryUpdated, AuthorKinds.System)
        {
            Ts = version.UpdatedAt,
            Payload = new JsonObject
            {
                ["version"] = version.Version,
                ["threads"] = version.Threads.Count,
                ["chars"] = json.Length,
                ["sha256"] = EventHashing.Sha256Hex(json),
                ["coalesced"] = version.Coalesced,
                ["messageCursor"] = version.MessageCursor,
                ["eventCursor"] = version.EventCursor,
            },
        };
    }

    /// <summary>The event for a clear (<paramref name="reason"/>: <c>owner</c>, <c>reset</c>, <c>reset_all</c>, <c>purge</c>).</summary>
    public static EventDraft Cleared(string reason, int deletedVersions, int markerVersion, DateTimeOffset at) =>
        new(EventTypes.WorkingMemoryCleared, AuthorKinds.System)
        {
            Ts = at,
            Payload = new JsonObject
            {
                ["reason"] = reason,
                ["deletedVersions"] = deletedVersions,
                ["markerVersion"] = markerVersion,
            },
        };
}
