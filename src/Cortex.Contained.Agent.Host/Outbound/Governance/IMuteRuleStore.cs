using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Persistence of owner mute rules (implemented by <see cref="MessageStore"/>).</summary>
public interface IMuteRuleStore
{
    /// <summary>Adds <paramref name="rule"/>; when a rule with the same key exists (not removed) it is renewed and returned instead.</summary>
    Task<MuteRuleAddResult> AddMuteRuleAsync(MuteRule rule, CancellationToken cancellationToken);

    /// <summary>Rules not removed and not expired at <paramref name="now"/>, oldest first.</summary>
    Task<IReadOnlyList<MuteRule>> ListActiveMuteRulesAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Every rule not removed (expired ones included), newest first.</summary>
    Task<IReadOnlyList<MuteRule>> ListMuteRulesAsync(CancellationToken cancellationToken);

    /// <summary>The rule with <paramref name="ruleId"/> (removed ones included), or null.</summary>
    Task<MuteRule?> GetMuteRuleAsync(string ruleId, CancellationToken cancellationToken);

    /// <summary>Marks the rule removed; false when it does not exist or was already removed.</summary>
    Task<bool> RemoveMuteRuleAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Counts one suppressed send.</summary>
    Task RecordMuteHitAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>Result of <see cref="IMuteRuleStore.AddMuteRuleAsync"/>.</summary>
/// <param name="Rule">The stored rule.</param>
/// <param name="Created">False when an existing rule was renewed.</param>
public sealed record MuteRuleAddResult(MuteRule Rule, bool Created);
