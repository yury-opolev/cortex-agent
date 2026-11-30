using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Outcome of <see cref="NotifySettingsStore.Apply"/>.</summary>
/// <param name="Applied">False when validation or persistence failed (overrides unchanged).</param>
/// <param name="Errors">Owner-readable errors.</param>
/// <param name="Current">Overrides after the call.</param>
public sealed record NotifySettingsApplyResult(bool Applied, IReadOnlyList<string> Errors, NotifyOverrides Current);

/// <summary>
/// The owner's governance overrides from the Bridge card, in <c>&lt;state&gt;/notify-settings.json</c> (state volume,
/// outside the tool sandbox, kept by Self-Update). A change is validated against the configured options before it is
/// persisted atomically; <see cref="Current"/> returns a new instance after every applied change, which is how
/// <see cref="NotifySettingsProvider"/> notices it. A missing or unreadable file means no overrides.
/// </summary>
public sealed partial class NotifySettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string filePath;
    private readonly ILogger<NotifySettingsStore> logger;
    private readonly Lock syncLock = new();
    private NotifyOverrides current;

    /// <summary>Loads the overrides from <paramref name="filePath"/>.</summary>
    public NotifySettingsStore(string filePath, ILogger<NotifySettingsStore> logger)
    {
        this.filePath = filePath;
        this.logger = logger;
        this.current = this.Load();
    }

    /// <summary>The persisted overrides.</summary>
    public NotifyOverrides Current
    {
        get
        {
            lock (this.syncLock)
            {
                return this.current;
            }
        }
    }

    /// <summary>Merges <paramref name="patch"/> (null members unchanged) into the overrides, validates against <paramref name="baseline"/> and persists.</summary>
    public NotifySettingsApplyResult Apply(NotifyOverrides patch, bool resetToDefaults, NotifyOptions baseline)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(baseline);
        lock (this.syncLock)
        {
            var previous = this.current;
            var next = Merge(resetToDefaults ? NotifyOverrides.None : previous, patch);
            NotifySettings.Resolve(baseline, next, out var errors);
            if (errors.Count > 0)
            {
                return new NotifySettingsApplyResult(false, errors, previous);
            }

            try
            {
                this.Persist(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                this.LogWriteFailed(this.filePath, ex.Message);
                return new NotifySettingsApplyResult(false, [$"Could not save the notification settings: {ex.Message}"], previous);
            }

            this.current = next;
            this.LogApplied();
            return new NotifySettingsApplyResult(true, [], next);
        }
    }

    private static NotifyOverrides Merge(NotifyOverrides baseOverrides, NotifyOverrides patch) => baseOverrides with
    {
        Enabled = patch.Enabled ?? baseOverrides.Enabled,
        ActiveStart = patch.ActiveStart ?? baseOverrides.ActiveStart,
        ActiveEnd = patch.ActiveEnd ?? baseOverrides.ActiveEnd,
        DailyBudget = patch.DailyBudget ?? baseOverrides.DailyBudget,
        BurstPerMinute = patch.BurstPerMinute ?? baseOverrides.BurstPerMinute,
        UrgentPerDay = patch.UrgentPerDay ?? baseOverrides.UrgentPerDay,
        DefaultChannel = patch.DefaultChannel ?? baseOverrides.DefaultChannel,
    };

    private NotifyOverrides Load()
    {
        try
        {
            if (File.Exists(this.filePath))
            {
                return JsonSerializer.Deserialize<NotifyOverrides>(File.ReadAllText(this.filePath), Json) ?? NotifyOverrides.None;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            this.LogReadFailed(this.filePath, ex.Message);
        }

        return NotifyOverrides.None;
    }

    private void Persist(NotifyOverrides overrides)
    {
        var directory = Path.GetDirectoryName(this.filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = this.filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(overrides, Json));
        File.Move(temp, this.filePath, overwrite: true);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[notify-settings] read failed for {Path}: {Reason}; using the configured defaults")]
    private partial void LogReadFailed(string path, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "[notify-settings] write failed for {Path}: {Reason}")]
    private partial void LogWriteFailed(string path, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "[notify-settings] overrides applied")]
    private partial void LogApplied();
}
