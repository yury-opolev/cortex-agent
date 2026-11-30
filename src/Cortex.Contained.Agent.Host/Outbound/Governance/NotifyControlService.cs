using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Agent-side facade behind the <c>INotifyHub</c> methods; keeps <c>AgentHub</c> thin and maps to DTOs.</summary>
public sealed class NotifyControlService
{
    private readonly NotifySettingsStore store;
    private readonly Func<NotifyOptions> options;
    private readonly Func<NotifySettings> settings;
    private readonly INotifyStatusSource status;
    private readonly NotifyMuteService mutes;
    private readonly NotifyReleaser releaser;
    private readonly TimeProvider time;
    private readonly string zoneLabel;

    /// <summary>Creates the facade.</summary>
    public NotifyControlService(NotifySettingsStore store, Func<NotifyOptions> options, Func<NotifySettings> settings, INotifyStatusSource status, NotifyMuteService mutes, NotifyReleaser releaser, TimeProvider time, string zoneLabel)
    {
        this.store = store;
        this.options = options;
        this.settings = settings;
        this.status = status;
        this.mutes = mutes;
        this.releaser = releaser;
        this.time = time;
        this.zoneLabel = zoneLabel;
    }

    /// <summary>The effective settings.</summary>
    public NotifySettingsDto GetSettings()
    {
        var current = this.settings();
        return new NotifySettingsDto
        {
            Enabled = current.Enabled,
            ActiveStart = NotifySettings.Format(current.ActiveStart),
            ActiveEnd = NotifySettings.Format(current.ActiveEnd),
            DailyBudget = current.DailyBudget,
            BurstPerMinute = current.BurstPerMinute,
            UrgentPerDay = current.UrgentPerDay,
            DefaultChannel = current.DefaultChannel ?? string.Empty,
            TimeZone = this.zoneLabel,
        };
    }

    /// <summary>Validates, persists and applies a settings change.</summary>
    public NotifySettingsUpdateResultDto Update(NotifySettingsPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var result = this.store.Apply(
            new NotifyOverrides
            {
                Enabled = patch.Enabled,
                ActiveStart = patch.ActiveStart?.Trim(),
                ActiveEnd = patch.ActiveEnd?.Trim(),
                DailyBudget = patch.DailyBudget,
                BurstPerMinute = patch.BurstPerMinute,
                UrgentPerDay = patch.UrgentPerDay,
                DefaultChannel = patch.DefaultChannel?.Trim(),
            },
            patch.ResetToDefaults,
            this.options());
        return new NotifySettingsUpdateResultDto { Applied = result.Applied, Errors = result.Errors, Settings = this.GetSettings() };
    }

    /// <summary>The status.</summary>
    public async Task<NotifyStatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var current = await this.status.GetAsync(cancellationToken).ConfigureAwait(false);
        return new NotifyStatusDto
        {
            Enabled = current.Enabled,
            QuietNow = current.QuietNow,
            ActiveStart = NotifySettings.Format(current.ActiveStart),
            ActiveEnd = NotifySettings.Format(current.ActiveEnd),
            Queued = current.Queued,
            NextDigestAt = current.NextReleaseAt,
            SentToday = current.SentToday,
            DailyBudget = current.DailyBudget,
            SentLastMinute = current.SentLastMinute,
            BurstPerMinute = current.BurstPerMinute,
            UrgentToday = current.UrgentToday,
            UrgentPerDay = current.UrgentPerDay,
            ActiveMutes = current.ActiveMutes,
            TimeZone = this.zoneLabel,
        };
    }

    /// <summary>Every rule not removed.</summary>
    public async Task<IReadOnlyList<MuteRuleDto>> ListMutesAsync(CancellationToken cancellationToken)
    {
        var rules = await this.mutes.ListAsync(cancellationToken).ConfigureAwait(false);
        var now = this.time.GetUtcNow();
        return rules.Select(rule => ToDto(rule, now)).ToList();
    }

    /// <summary>Adds a rule from the Bridge.</summary>
    /// <exception cref="ArgumentException">Invalid input.</exception>
    public async Task<MuteRuleDto> AddMuteAsync(MuteRuleCreateDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rule = await this.mutes.AddAsync(
            new MuteRequest(request.KeyType ?? string.Empty, request.KeyValue ?? string.Empty, null, MuteCreators.Bridge, null, request.Duration),
            cancellationToken).ConfigureAwait(false);
        return ToDto(rule, this.time.GetUtcNow());
    }

    /// <summary>Removes a rule from the Bridge.</summary>
    public Task<bool> RemoveMuteAsync(string ruleId, CancellationToken cancellationToken) =>
        this.mutes.RemoveAsync(ruleId, MuteCreators.Bridge, cancellationToken);

    /// <summary>"Send digest now".</summary>
    public async Task<NotifyReleaseResultDto> ReleaseAsync(CancellationToken cancellationToken)
    {
        var result = await this.releaser.ReleaseAsync(force: true, cancellationToken).ConfigureAwait(false);
        return new NotifyReleaseResultDto { Digested = result.Digested, Expired = result.Expired, DigestOutboxId = result.DigestOutboxId };
    }

    private static MuteRuleDto ToDto(MuteRule rule, DateTimeOffset now) => new()
    {
        Id = rule.Id,
        KeyType = rule.KeyType,
        KeyValue = rule.KeyValue,
        Label = rule.Label,
        CreatedBy = rule.CreatedBy,
        CreatedAt = rule.CreatedAt,
        ExpiresAt = rule.ExpiresAt,
        HitCount = rule.HitCount,
        LastHitAt = rule.LastHitAt,
        Active = rule.IsActive(now),
    };
}
