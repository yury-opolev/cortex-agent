using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cortex.Contained.Bridge.Hub;

/// <summary>Notifications-card calls into the agent (<see cref="INotifyHub"/>).</summary>
public sealed partial class HubClient
{
    /// <summary>Effective governance settings.</summary>
    public async Task<NotifySettingsDto> GetNotifySettingsAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifySettingsDto>(nameof(IAgentHub.GetNotifySettings), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates, persists and applies a settings change.</summary>
    public async Task<NotifySettingsUpdateResultDto> SetNotifySettingsAsync(NotifySettingsPatchDto patch, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifySettingsUpdateResultDto>(nameof(IAgentHub.SetNotifySettings), patch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queue, budget and mute counts.</summary>
    public async Task<NotifyStatusDto> GetNotifyStatusAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifyStatusDto>(nameof(IAgentHub.GetNotifyStatus), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every mute rule not removed.</summary>
    public async Task<IReadOnlyList<MuteRuleDto>> ListMuteRulesAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<IReadOnlyList<MuteRuleDto>>(nameof(IAgentHub.ListMuteRules), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a mute rule.</summary>
    public async Task<MuteRuleDto> AddMuteRuleAsync(MuteRuleCreateDto request, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<MuteRuleDto>(nameof(IAgentHub.AddMuteRule), request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a mute rule.</summary>
    public async Task<bool> RemoveMuteRuleAsync(string ruleId, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<bool>(nameof(IAgentHub.RemoveMuteRule), ruleId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends the queued notifications now as one digest.</summary>
    public async Task<NotifyReleaseResultDto> ReleaseNotifyQueueAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifyReleaseResultDto>(nameof(IAgentHub.ReleaseNotifyQueue), cancellationToken).ConfigureAwait(false);
    }
}
