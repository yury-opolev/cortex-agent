using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.MemoryIndex;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>Content-free memory-index events, written in the store's write transaction (never topics, keywords or titles).</summary>
public static class MemoryIndexEvents
{
    /// <summary>The event for a written <paramref name="version"/>.</summary>
    public static EventDraft Updated(MemoryIndexVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new EventDraft(EventTypes.MemoryIndexUpdated, AuthorKinds.System)
        {
            Ts = version.BuiltAt,
            Payload = new JsonObject
            {
                ["version"] = version.Version,
                ["memoryCount"] = version.MemoryCount,
                ["words"] = WordCount(version.Content),
                ["chars"] = version.Content.Length,
                ["sha256"] = EventHashing.Sha256Hex(version.Content),
                ["source"] = version.Source,
            },
        };
    }

    /// <summary>The event for a clear that deleted <paramref name="deletedVersions"/> built versions.</summary>
    public static EventDraft Cleared(string reason, int deletedVersions, int markerVersion, DateTimeOffset at) =>
        new(EventTypes.MemoryIndexCleared, AuthorKinds.System)
        {
            Ts = at,
            Payload = new JsonObject
            {
                ["reason"] = reason,
                ["deletedVersions"] = deletedVersions,
                ["markerVersion"] = markerVersion,
            },
        };

    /// <summary>Whitespace-separated words of <paramref name="content"/>.</summary>
    internal static int WordCount(string content) =>
        content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}
