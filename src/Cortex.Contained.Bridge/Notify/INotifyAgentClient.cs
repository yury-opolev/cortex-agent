using Cortex.Contained.Bridge.Hub;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Notify;

/// <summary>The agent calls the Notifications endpoints make (a seam over <see cref="HubClient"/> for tests).</summary>
public interface INotifyAgentClient
{
    /// <summary>Effective settings.</summary>
    Task<NotifySettingsDto> GetSettingsAsync(CancellationToken cancellationToken);

    /// <summary>Settings change.</summary>
    Task<NotifySettingsUpdateResultDto> UpdateSettingsAsync(NotifySettingsPatchDto patch, CancellationToken cancellationToken);

    /// <summary>Status.</summary>
    Task<NotifyStatusDto> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Mute rules.</summary>
    Task<IReadOnlyList<MuteRuleDto>> ListMutesAsync(CancellationToken cancellationToken);

    /// <summary>Adds a mute rule.</summary>
    Task<MuteRuleDto> AddMuteAsync(MuteRuleCreateDto request, CancellationToken cancellationToken);

    /// <summary>Removes a mute rule.</summary>
    Task<bool> RemoveMuteAsync(string ruleId, CancellationToken cancellationToken);

    /// <summary>Sends the queue now.</summary>
    Task<NotifyReleaseResultDto> ReleaseAsync(CancellationToken cancellationToken);
}

/// <summary>Adapts a connected <see cref="HubClient"/> to <see cref="INotifyAgentClient"/>.</summary>
public sealed class HubNotifyAgentClient(HubClient client) : INotifyAgentClient
{
    /// <summary>The adapter for <paramref name="client"/>, or null when it is missing or disconnected.</summary>
    public static INotifyAgentClient? For(HubClient? client) => client is { IsConnected: true } ? new HubNotifyAgentClient(client) : null;

    /// <inheritdoc />
    public Task<NotifySettingsDto> GetSettingsAsync(CancellationToken cancellationToken) => client.GetNotifySettingsAsync(cancellationToken);

    /// <inheritdoc />
    public Task<NotifySettingsUpdateResultDto> UpdateSettingsAsync(NotifySettingsPatchDto patch, CancellationToken cancellationToken) => client.SetNotifySettingsAsync(patch, cancellationToken);

    /// <inheritdoc />
    public Task<NotifyStatusDto> GetStatusAsync(CancellationToken cancellationToken) => client.GetNotifyStatusAsync(cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MuteRuleDto>> ListMutesAsync(CancellationToken cancellationToken) => client.ListMuteRulesAsync(cancellationToken);

    /// <inheritdoc />
    public Task<MuteRuleDto> AddMuteAsync(MuteRuleCreateDto request, CancellationToken cancellationToken) => client.AddMuteRuleAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<bool> RemoveMuteAsync(string ruleId, CancellationToken cancellationToken) => client.RemoveMuteRuleAsync(ruleId, cancellationToken);

    /// <inheritdoc />
    public Task<NotifyReleaseResultDto> ReleaseAsync(CancellationToken cancellationToken) => client.ReleaseNotifyQueueAsync(cancellationToken);
}
