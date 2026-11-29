using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>Memory sources for the Bridge Memory page: parsed references, resolved to message metadata (never text).</summary>
public static class MemorySourceDtos
{
    /// <summary>The references as DTOs, not yet resolved against the message store.</summary>
    public static IReadOnlyList<MemorySourceDto> Unresolved(IEnumerable<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources.Select(reference =>
        {
            var parsed = MemorySources.Parse(reference);
            return new MemorySourceDto { Ref = reference, Kind = Kind(parsed.Kind), MessageId = parsed.MessageId, Date = parsed.Date };
        }).ToList();
    }

    /// <summary>
    /// <paramref name="items"/> with their message sources resolved (role, channel, time, History position) or
    /// marked deleted. A failing or missing lookup returns the items unresolved rather than failing the page.
    /// </summary>
    public static async Task<IReadOnlyList<MemoryItem>> ResolveAsync(IReadOnlyList<MemoryItem> items, IMessageSourceLookup? lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        var ids = items.SelectMany(i => i.Sources).Where(s => s.MessageId is not null).Select(s => s.MessageId!.Value).Distinct().ToList();
        if (lookup is null || ids.Count == 0)
        {
            return items;
        }

        IReadOnlyDictionary<long, MessageSourceInfo> rows;
        try
        {
            rows = await lookup.GetSourceInfoAsync(ids, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return items;
        }

        return items.Select(item => item with { Sources = item.Sources.Select(s => Resolve(s, rows)).ToList() }).ToList();
    }

    private static MemorySourceDto Resolve(MemorySourceDto source, IReadOnlyDictionary<long, MessageSourceInfo> rows)
    {
        if (source.MessageId is not { } id)
        {
            return source;
        }

        return rows.TryGetValue(id, out var row)
            ? source with { Role = row.Role, ChannelId = row.ChannelId, Timestamp = row.Timestamp, NewerInChannel = row.NewerVisibleInChannel }
            : source with { Deleted = true };
    }

    private static string Kind(MemorySourceKind kind) => kind switch
    {
        MemorySourceKind.Message => "message",
        MemorySourceKind.InferredMessage => "inferred",
        MemorySourceKind.OwnerEdit => "owner-edit",
        MemorySourceKind.Event => "event",
        _ => "unknown",
    };
}
