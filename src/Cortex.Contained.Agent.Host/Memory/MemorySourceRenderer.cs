using System.Globalization;
using System.Text;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>Metadata of one stored message a memory source points at (no text).</summary>
/// <param name="Id">The message row id.</param>
/// <param name="Role">user, assistant, ...</param>
/// <param name="ChannelId">The channel the message belongs to.</param>
/// <param name="Timestamp">When it was sent.</param>
public sealed record MessageSourceInfo(long Id, string Role, string ChannelId, DateTimeOffset Timestamp)
{
    /// <summary>The stored category.</summary>
    public Contracts.Hub.MessageCategory Category { get; init; }
}

/// <summary>Looks up the messages memory sources point at. Implemented by <c>MessageStore</c>.</summary>
public interface IMessageSourceLookup
{
    /// <summary>The stored messages among <paramref name="ids"/>; ids without a row (deleted) are absent.</summary>
    Task<IReadOnlyDictionary<long, MessageSourceInfo>> GetSourceInfoAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken);
}

/// <summary>
/// Renders the compact <c>Source:</c> line of a memory for <c>memory_search</c> and <c>memory_get</c>:
/// role, channel and date resolved from the message store (never message text), at most
/// <see cref="MaxShown"/> references plus "+N more". Rendering never fails: a deleted row renders as
/// <c>msg:&lt;id&gt; (deleted)</c> and an unavailable store as the bare reference.
/// </summary>
public sealed partial class MemorySourceRenderer
{
    /// <summary>Most references shown per memory (chosen by kind, then recency).</summary>
    public const int MaxShown = 2;

    private readonly IMessageSourceLookup? lookup;
    private readonly ILogger<MemorySourceRenderer> logger;

    public MemorySourceRenderer(IMessageSourceLookup? lookup, ILogger<MemorySourceRenderer> logger)
    {
        this.lookup = lookup;
        this.logger = logger;
    }

    /// <summary>The line for each memory's <paramref name="sources"/>, keyed by position, resolved in one lookup.</summary>
    public async Task<IReadOnlyList<string>> RenderLinesAsync(IReadOnlyList<IReadOnlyList<string>> sources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var resolved = await this.ResolveAsync(sources.SelectMany(Shown), cancellationToken).ConfigureAwait(false);
        return sources.Select(s => Render(s, resolved)).ToList();
    }

    /// <summary>The line for one memory.</summary>
    public async Task<string> RenderLineAsync(IReadOnlyList<string> sources, CancellationToken cancellationToken) =>
        (await this.RenderLinesAsync([sources], cancellationToken).ConfigureAwait(false))[0];

    /// <summary>
    /// The line for <paramref name="sources"/> given the resolved rows (<paramref name="resolved"/> null = the
    /// store was unavailable, so message references render bare).
    /// </summary>
    public static string Render(IReadOnlyList<string> sources, IReadOnlyDictionary<long, MessageSourceInfo>? resolved)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            return "Source: unknown";
        }

        var line = new StringBuilder("Source: ");
        line.AppendJoin("; ", Shown(sources).Select(s => Describe(MemorySources.Parse(s), resolved)));
        var hidden = sources.Count - Math.Min(sources.Count, MaxShown);
        if (hidden > 0)
        {
            line.Append(CultureInfo.InvariantCulture, $" +{hidden} more");
        }

        return line.ToString();
    }

    /// <summary>Who wrote a stored row, from the agent's point of view.</summary>
    public static string Who(string role) => role switch
    {
        "user" => "user",
        "assistant" => "you",
        _ => role,
    };

    // The most telling references: owner edit, recorded message, inferred message, then evidence, then the rest;
    // newest first within a kind. Shown in that kind order (stored order within a kind).
    private static IEnumerable<string> Shown(IReadOnlyList<string> sources) =>
        sources
            .Select((reference, index) => (Reference: reference, Index: index, Rank: Rank(MemorySources.Parse(reference).Kind)))
            .OrderBy(s => s.Rank).ThenByDescending(s => s.Index)
            .Take(MaxShown)
            .OrderBy(s => s.Rank).ThenBy(s => s.Index)
            .Select(s => s.Reference);

    private static int Rank(MemorySourceKind kind) => kind switch
    {
        MemorySourceKind.OwnerEdit => 0,
        MemorySourceKind.Message => 1,
        MemorySourceKind.InferredMessage => 2,
        MemorySourceKind.Event => 3,
        _ => 4,
    };

    private static string Describe(MemorySourceRef source, IReadOnlyDictionary<long, MessageSourceInfo>? resolved)
    {
        switch (source.Kind)
        {
            case MemorySourceKind.Message:
            case MemorySourceKind.InferredMessage:
            {
                var id = source.MessageId!.Value;
                var reference = MemorySources.Message(id);
                var prefix = source.Kind == MemorySourceKind.InferredMessage ? "inferred — " : string.Empty;
                if (resolved is null)
                {
                    return prefix + reference;
                }

                if (!resolved.TryGetValue(id, out var row))
                {
                    return prefix + reference + " (deleted)";
                }

                var date = row.Timestamp.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return source.Kind == MemorySourceKind.InferredMessage
                    ? $"{prefix}{Who(row.Role)}, {date} ({reference})"
                    : $"{Who(row.Role)}, {row.ChannelId}, {date} ({reference})";
            }

            case MemorySourceKind.OwnerEdit:
                return "owner edit, " + source.Date;
            case MemorySourceKind.Event:
                return $"tool result ({source.Reference})";
            default:
                return source.Reference;
        }
    }

    private async Task<IReadOnlyDictionary<long, MessageSourceInfo>?> ResolveAsync(IEnumerable<string> references, CancellationToken cancellationToken)
    {
        var ids = references.Select(MemorySources.Parse).Where(s => s.MessageId is not null).Select(s => s.MessageId!.Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<long, MessageSourceInfo>();
        }

        if (this.lookup is null)
        {
            return null;
        }

        try
        {
            return await this.lookup.GetSourceInfoAsync(ids, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogLookupFailed(ids.Count, ex.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory source lookup failed for {Count} message ids ({ErrorType}); sources render unresolved")]
    private partial void LogLookupFailed(int count, string errorType);
}
