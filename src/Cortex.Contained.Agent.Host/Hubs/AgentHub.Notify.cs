using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Hubs;

/// <summary><see cref="INotifyHub"/>: the Bridge "Notifications" card (settings, status, mutes, send digest now).</summary>
public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task<NotifySettingsDto> GetNotifySettings() => Task.FromResult(this.NotifyControl.GetSettings());

    /// <inheritdoc />
    public Task<NotifySettingsUpdateResultDto> SetNotifySettings(NotifySettingsPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        return Task.FromResult(this.NotifyControl.Update(patch));
    }

    /// <inheritdoc />
    public Task<NotifyStatusDto> GetNotifyStatus() => this.NotifyControl.GetStatusAsync(Context.ConnectionAborted);

    /// <inheritdoc />
    public Task<IReadOnlyList<MuteRuleDto>> ListMuteRules() => this.NotifyControl.ListMutesAsync(Context.ConnectionAborted);

    /// <inheritdoc />
    public async Task<MuteRuleDto> AddMuteRule(MuteRuleCreateDto request)
    {
        try
        {
            return await this.NotifyControl.AddMuteAsync(request, Context.ConnectionAborted).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw new HubException(ex.Message);
        }
    }

    /// <inheritdoc />
    public Task<bool> RemoveMuteRule(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            throw new HubException("ruleId is required.");
        }

        return this.NotifyControl.RemoveMuteAsync(ruleId.Trim(), Context.ConnectionAborted);
    }

    /// <inheritdoc />
    public Task<NotifyReleaseResultDto> ReleaseNotifyQueue() => this.NotifyControl.ReleaseAsync(Context.ConnectionAborted);

    private Outbound.Governance.NotifyControlService NotifyControl =>
        this.notify ?? throw new HubException("Notification settings are not available on this agent.");
}
