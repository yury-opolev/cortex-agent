using System.Collections.Frozen;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Classifies evidence references (<c>msg:</c>, <c>ev_</c>) by origin.</summary>
public interface IRefTrust
{
    /// <summary>One origin per reference, in order.</summary>
    Task<IReadOnlyList<RefOrigin>> ClassifyAsync(IReadOnlyCollection<string> references, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IRefTrust"/> over stored messages (role/category, metadata only) and events (type and tool name). Tools
/// that read outside content (<c>mcp__*</c>, <c>file_read</c>, <c>grep</c>, <c>run_command</c>,
/// <c>coding_session_history</c>, <c>event_get</c>) are external; anything unresolvable is unknown (fail closed). Signal events (reply outcomes, notifications, invalidations, applied rules) are not trust-bearing and also resolve as unknown.
/// </summary>
public sealed class RefTrustResolver : IRefTrust
{
    private const string McpPrefix = "mcp__";

    private static readonly FrozenSet<string> ExternalTools = FrozenSet.ToFrozenSet(
        ["file_read", "grep", "run_command", "coding_session_history", "event_get"],
        StringComparer.Ordinal);

    private readonly IMessageSourceLookup messages;
    private readonly IEventLog events;

    /// <summary>Creates the resolver.</summary>
    public RefTrustResolver(IMessageSourceLookup messages, IEventLog events)
    {
        this.messages = messages;
        this.events = events;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RefOrigin>> ClassifyAsync(IReadOnlyCollection<string> references, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(references);
        var parsed = references.Select(MemorySources.Parse).ToList();
        var messageIds = parsed.Where(p => p.Kind == MemorySourceKind.Message).Select(p => p.MessageId!.Value).ToList();
        var infos = messageIds.Count == 0
            ? new Dictionary<long, MessageSourceInfo>()
            : await this.messages.GetSourceInfoAsync(messageIds, cancellationToken).ConfigureAwait(false);

        var origins = new List<RefOrigin>(parsed.Count);
        foreach (var reference in parsed)
        {
            origins.Add(reference.Kind switch
            {
                MemorySourceKind.Message => MessageOrigin(infos, reference.MessageId!.Value),
                MemorySourceKind.Event => await this.EventOriginAsync(reference.Reference, cancellationToken).ConfigureAwait(false),
                _ => RefOrigin.Unknown,
            });
        }

        return origins;
    }

    private static RefOrigin MessageOrigin(IReadOnlyDictionary<long, MessageSourceInfo> infos, long id)
    {
        if (!infos.TryGetValue(id, out var info))
        {
            return RefOrigin.Unknown;
        }

        if (string.Equals(info.Role, "user", StringComparison.Ordinal) && info.Category == MessageCategory.Normal)
        {
            return RefOrigin.Owner;
        }

        return string.Equals(info.Role, "assistant", StringComparison.Ordinal) ? RefOrigin.Agent : RefOrigin.External;
    }

    private async Task<RefOrigin> EventOriginAsync(string eventId, CancellationToken cancellationToken)
    {
        var record = await this.events.GetAsync(eventId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return RefOrigin.Unknown;
        }

        if (record.Type is EventTypes.ToolResult or EventTypes.ToolCall)
        {
            var tool = record.Payload["tool"]?.GetValue<string>() ?? string.Empty;
            return tool.StartsWith(McpPrefix, StringComparison.Ordinal) || ExternalTools.Contains(tool) ? RefOrigin.External : RefOrigin.System;
        }

        return record.Type switch
        {
            EventTypes.MessageReceived => RefOrigin.Owner,
            EventTypes.MessageSent => RefOrigin.Agent,
            _ => RefOrigin.Unknown,
        };
    }
}
