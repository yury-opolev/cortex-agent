namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// Proactivity governance exposed by the agent (the Bridge "Notifications" card on the tenant Settings page). Part of
/// the composed <see cref="IAgentHub"/> surface.
/// </summary>
public interface INotifyHub
{
    /// <summary>The effective governance settings and the owner zone.</summary>
    Task<NotifySettingsDto> GetNotifySettings();

    /// <summary>Validates, persists (agent state volume) and applies a settings change.</summary>
    Task<NotifySettingsUpdateResultDto> SetNotifySettings(NotifySettingsPatchDto patch);

    /// <summary>Queue, budget, urgent and mute counts.</summary>
    Task<NotifyStatusDto> GetNotifyStatus();

    /// <summary>Every mute rule not removed (expired ones included).</summary>
    Task<IReadOnlyList<MuteRuleDto>> ListMuteRules();

    /// <summary>Adds (or renews) a mute rule; invalid input is a hub error.</summary>
    Task<MuteRuleDto> AddMuteRule(MuteRuleCreateDto request);

    /// <summary>Removes a mute rule; false when it does not exist.</summary>
    Task<bool> RemoveMuteRule(string ruleId);

    /// <summary>Sends every queued item now as one digest.</summary>
    Task<NotifyReleaseResultDto> ReleaseNotifyQueue();
}
