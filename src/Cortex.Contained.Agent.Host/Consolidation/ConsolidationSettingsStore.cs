using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Owner overrides from the Bridge (null = use the configured value).</summary>
public sealed record ConsolidationOverrides
{
    /// <summary>No overrides.</summary>
    public static readonly ConsolidationOverrides None = new();

    /// <summary>Nightly job on/off.</summary>
    public bool? Enabled { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? StartTime { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? WindowEnd { get; init; }

    /// <summary>Auto-apply low-risk proposals.</summary>
    public bool? AutoApplyLowRisk { get; init; }

    /// <summary>LLM calls per night.</summary>
    public int? MaxLlmCalls { get; init; }

    /// <summary><c>|</c>-separated paused steps (not edited by the Bridge; set in the file).</summary>
    public string? PausedSteps { get; init; }
}

/// <summary>Effective options = configured options overlaid with the owner's overrides.</summary>
public static class ConsolidationSettings
{
    /// <summary>A copy of <paramref name="baseline"/> with every non-null override applied.</summary>
    public static ConsolidationOptions Resolve(ConsolidationOptions baseline, ConsolidationOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(overrides);
        var effective = baseline.Copy();
        effective.Enabled = overrides.Enabled ?? effective.Enabled;
        effective.StartTime = overrides.StartTime ?? effective.StartTime;
        effective.WindowEnd = overrides.WindowEnd ?? effective.WindowEnd;
        effective.AutoApplyLowRisk = overrides.AutoApplyLowRisk ?? effective.AutoApplyLowRisk;
        effective.MaxLlmCalls = overrides.MaxLlmCalls ?? effective.MaxLlmCalls;
        effective.PausedSteps = overrides.PausedSteps ?? effective.PausedSteps;
        return effective;
    }
}

/// <summary>The effective options for every consumer (registered as <c>Func&lt;ConsolidationOptions&gt;</c> in DI).</summary>
public sealed class ConsolidationSettingsProvider
{
    private readonly Func<ConsolidationOptions> baseline;
    private readonly Func<ConsolidationOverrides> overrides;

    /// <summary>Creates the provider.</summary>
    public ConsolidationSettingsProvider(Func<ConsolidationOptions> baseline, Func<ConsolidationOverrides> overrides)
    {
        this.baseline = baseline;
        this.overrides = overrides;
    }

    /// <summary>The effective options now.</summary>
    public ConsolidationOptions Current => ConsolidationSettings.Resolve(this.baseline(), this.overrides());
}

/// <summary>Outcome of <see cref="ConsolidationSettingsStore.Apply"/>.</summary>
/// <param name="Applied">The change was valid and persisted.</param>
/// <param name="Errors">Validation or save errors.</param>
/// <param name="Current">The overrides in force after the call.</param>
public sealed record ConsolidationSettingsApplyResult(bool Applied, IReadOnlyList<string> Errors, ConsolidationOverrides Current);

/// <summary>
/// The owner's overrides in <c>&lt;state&gt;/consolidation-settings.json</c> (state volume, kept by Self-Update),
/// validated against the configured options before being persisted atomically (NotifySettingsStore pattern).
/// </summary>
public sealed partial class ConsolidationSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string filePath;
    private readonly ILogger<ConsolidationSettingsStore> logger;
    private readonly Lock syncLock = new();
    private ConsolidationOverrides current;

    /// <summary>Loads the overrides from <paramref name="filePath"/> (missing or unreadable = none).</summary>
    public ConsolidationSettingsStore(string filePath, ILogger<ConsolidationSettingsStore> logger)
    {
        this.filePath = filePath;
        this.logger = logger;
        this.current = this.Load();
    }

    /// <summary>The persisted overrides.</summary>
    public ConsolidationOverrides Current
    {
        get
        {
            lock (this.syncLock)
            {
                return this.current;
            }
        }
    }

    /// <summary>Merges <paramref name="patch"/> (null members unchanged), validates the result against <paramref name="baseline"/> and persists it.</summary>
    public ConsolidationSettingsApplyResult Apply(ConsolidationOverrides patch, bool resetToDefaults, ConsolidationOptions baseline)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(baseline);
        lock (this.syncLock)
        {
            var start = resetToDefaults ? ConsolidationOverrides.None : this.current;
            var next = new ConsolidationOverrides
            {
                Enabled = patch.Enabled ?? start.Enabled,
                StartTime = patch.StartTime ?? start.StartTime,
                WindowEnd = patch.WindowEnd ?? start.WindowEnd,
                AutoApplyLowRisk = patch.AutoApplyLowRisk ?? start.AutoApplyLowRisk,
                MaxLlmCalls = patch.MaxLlmCalls ?? start.MaxLlmCalls,
                // The Bridge never carries pausedSteps, so a reset must not drop a hand-set value.
                PausedSteps = patch.PausedSteps ?? this.current.PausedSteps,
            };
            var errors = ConsolidationSettings.Resolve(baseline, next).Validate();
            if (errors.Count > 0)
            {
                return new ConsolidationSettingsApplyResult(false, errors, this.current);
            }

            try
            {
                this.Save(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var errorType = ex.GetType().Name;
                this.LogSaveFailed(errorType);
                return new ConsolidationSettingsApplyResult(false, ["The settings could not be saved."], this.current);
            }

            this.current = next;
            return new ConsolidationSettingsApplyResult(true, [], next);
        }
    }

    private ConsolidationOverrides Load()
    {
        if (!File.Exists(this.filePath))
        {
            return ConsolidationOverrides.None;
        }

        try
        {
            return JsonSerializer.Deserialize<ConsolidationOverrides>(File.ReadAllText(this.filePath), Json) ?? ConsolidationOverrides.None;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            var errorType = ex.GetType().Name;
            this.LogLoadFailed(errorType);
            return ConsolidationOverrides.None;
        }
    }

    private void Save(ConsolidationOverrides overrides)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read consolidation-settings.json ({ErrorType}); using the configured values")]
    private partial void LogLoadFailed(string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save consolidation-settings.json ({ErrorType})")]
    private partial void LogSaveFailed(string errorType);
}
