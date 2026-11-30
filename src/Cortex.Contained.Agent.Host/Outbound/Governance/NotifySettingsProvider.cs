namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// The effective <see cref="NotifySettings"/>: configured options overlaid with the owner's overrides, recomputed only
/// when either input instance changes (<c>IOptionsMonitor.CurrentValue</c> and the overrides store hand out new
/// instances on change). An invalid combination logs a warning and yields <see cref="NotifySettings.Default"/>.
/// </summary>
public sealed partial class NotifySettingsProvider
{
    private readonly Func<NotifyOptions> options;
    private readonly Func<NotifyOverrides> overrides;
    private readonly ILogger<NotifySettingsProvider> logger;
    private readonly Lock syncLock = new();
    private NotifyOptions? lastOptions;
    private NotifyOverrides? lastOverrides;
    private NotifySettings last = NotifySettings.Default;

    /// <summary>Creates the provider; a null <paramref name="overrides"/> means no Bridge overrides.</summary>
    public NotifySettingsProvider(Func<NotifyOptions> options, Func<NotifyOverrides>? overrides, ILogger<NotifySettingsProvider> logger)
    {
        this.options = options;
        this.overrides = overrides ?? (static () => NotifyOverrides.None);
        this.logger = logger;
    }

    /// <summary>The settings in force now.</summary>
    public NotifySettings Current
    {
        get
        {
            var currentOptions = this.options();
            var currentOverrides = this.overrides();
            lock (this.syncLock)
            {
                if (ReferenceEquals(currentOptions, this.lastOptions) && ReferenceEquals(currentOverrides, this.lastOverrides))
                {
                    return this.last;
                }

                var settings = NotifySettings.Resolve(currentOptions, currentOverrides, out var errors);
                if (errors.Count > 0)
                {
                    var joined = string.Join("; ", errors);
                    this.LogInvalid(joined);
                }

                this.lastOptions = currentOptions;
                this.lastOverrides = currentOverrides;
                this.last = settings;
                return settings;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[notify] invalid governance settings ({Errors}); using the defaults")]
    private partial void LogInvalid(string errors);
}
