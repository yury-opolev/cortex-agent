using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>A request to mute.</summary>
/// <param name="KeyType">A <see cref="MuteKeyTypes"/> value.</param>
/// <param name="KeyValue">Task id, producer key without <c>producer:</c>, or keywords (space/comma separated).</param>
/// <param name="Label">Owner-facing label (task description, producer label).</param>
/// <param name="CreatedBy">A <see cref="MuteCreators"/> value.</param>
/// <param name="SourceMessageRowId">The owner's request message (chat).</param>
/// <param name="Duration">A <see cref="MuteDurations"/> value; null = forever.</param>
public sealed record MuteRequest(string KeyType, string KeyValue, string? Label, string CreatedBy, long? SourceMessageRowId, string? Duration);

/// <summary>Adds, removes and lists owner mute rules; validates input and records the <c>notify_mute_*</c> events.</summary>
public sealed partial class NotifyMuteService
{
    private const int MaxValueChars = 120;
    private static readonly char[] KeywordSeparators = [' ', ','];

    private readonly IMuteRuleStore store;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<NotifyMuteService> logger;
    private readonly NotifyEventRecorder? events;

    /// <summary>Creates the service.</summary>
    public NotifyMuteService(IMuteRuleStore store, TimeProvider time, TimeZoneInfo zone, ILogger<NotifyMuteService> logger, NotifyEventRecorder? events = null)
    {
        this.store = store;
        this.time = time;
        this.zone = zone;
        this.logger = logger;
        this.events = events;
    }

    /// <summary>Validates and stores a rule (renewing an existing one with the same key).</summary>
    /// <exception cref="ArgumentException">Invalid scope, value or duration (owner-readable message).</exception>
    public async Task<MuteRule> AddAsync(MuteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!MuteKeyTypes.IsValid(request.KeyType))
        {
            throw new ArgumentException("scope must be task, producer or topic.", nameof(request));
        }

        if (!MuteDurations.IsValid(request.Duration))
        {
            throw new ArgumentException("duration must be today, week or forever.", nameof(request));
        }

        var value = Value(request);
        var now = this.time.GetUtcNow();
        var rule = new MuteRule(EventIds.NewMuteRuleId(), request.KeyType, value)
        {
            Label = string.IsNullOrWhiteSpace(request.Label) ? null : Truncate(request.Label.Trim()),
            CreatedBy = request.CreatedBy,
            SourceMessageRowId = request.SourceMessageRowId,
            ExpiresAt = MuteDurations.ExpiresAt(request.Duration, now, this.zone),
            CreatedAt = now,
        };

        var added = await this.store.AddMuteRuleAsync(rule, cancellationToken).ConfigureAwait(false);
        if (added.Created && this.events is not null)
        {
            await this.events.MuteAddedAsync(added.Rule, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogAdded(added.Rule.Id, added.Rule.KeyType, request.CreatedBy, added.Created);
        return added.Rule;
    }

    /// <summary>Removes a rule; <paramref name="by"/> is a <see cref="MuteCreators"/> value.</summary>
    public async Task<bool> RemoveAsync(string ruleId, string by, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        var removed = await this.store.RemoveMuteRuleAsync(ruleId, this.time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (removed && this.events is not null)
        {
            await this.events.MuteRemovedAsync(ruleId, by, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogRemoved(ruleId, by, removed);
        return removed;
    }

    /// <summary>Every rule not removed (expired ones included), newest first.</summary>
    public Task<IReadOnlyList<MuteRule>> ListAsync(CancellationToken cancellationToken) => this.store.ListMuteRulesAsync(cancellationToken);

    private static string Value(MuteRequest request)
    {
        if (request.KeyType == MuteKeyTypes.Topic)
        {
            var words = MuteMatcher.NormalizeKeywords(request.KeyValue.Split(KeywordSeparators, StringSplitOptions.RemoveEmptyEntries), out var error);
            return words is null ? throw new ArgumentException(error, nameof(request)) : MuteMatcher.TopicValue(words);
        }

        var value = request.KeyValue.Trim();
        if (value.Length is 0 or > MaxValueChars || value.Any(char.IsControl))
        {
            throw new ArgumentException("The mute key is empty or invalid.", nameof(request));
        }

        if (request.KeyType == MuteKeyTypes.Producer && value == "main")
        {
            throw new ArgumentException("Your own messages cannot be muted by producer; mute a topic instead.", nameof(request));
        }

        return value;
    }

    private static string Truncate(string text) => text.Length <= MaxValueChars ? text : text[..MaxValueChars];

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: mute {RuleId} ({KeyType}) by {CreatedBy}, created={Created}")]
    private partial void LogAdded(string ruleId, string keyType, string createdBy, bool created);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: mute {RuleId} removed by {By}: {Removed}")]
    private partial void LogRemoved(string ruleId, string by, bool removed);
}
