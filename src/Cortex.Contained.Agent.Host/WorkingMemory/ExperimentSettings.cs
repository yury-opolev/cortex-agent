using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>The owner's runtime switches from the Bridge Experiments card (null = use the configured value).</summary>
public sealed record ExperimentOverrides
{
    /// <summary>No overrides.</summary>
    public static readonly ExperimentOverrides None = new();

    /// <summary>Part A (<see cref="WorkingMemoryOptions.Enabled"/>).</summary>
    public bool? WorkingMemory { get; init; }

    /// <summary>Part B (<see cref="WorkingMemoryOptions.CompactWindow"/>).</summary>
    public bool? CompactWindow { get; init; }

    /// <summary>1-hour prompt cache (<see cref="WorkingMemoryOptions.LongCacheTtl"/>).</summary>
    public bool? LongCacheTtl { get; init; }

    /// <summary>Tail placement (<see cref="WorkingMemoryOptions.TailPlacement"/>).</summary>
    public TailPlacement? TailPlacement { get; init; }

    /// <summary>Rich system prompt (<see cref="WorkingMemoryOptions.RichSystemPrompt"/>).</summary>
    public bool? RichSystemPrompt { get; init; }
}

/// <summary>Effective options = configured options overlaid with the owner's overrides.</summary>
public static class ExperimentSettings
{
    /// <summary>A copy of <paramref name="baseline"/> with every non-null override applied.</summary>
    public static WorkingMemoryOptions Resolve(WorkingMemoryOptions baseline, ExperimentOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(overrides);
        var effective = baseline.Copy();
        effective.Enabled = overrides.WorkingMemory ?? effective.Enabled;
        effective.CompactWindow = overrides.CompactWindow ?? effective.CompactWindow;
        effective.LongCacheTtl = overrides.LongCacheTtl ?? effective.LongCacheTtl;
        effective.TailPlacement = overrides.TailPlacement ?? effective.TailPlacement;
        effective.RichSystemPrompt = overrides.RichSystemPrompt ?? effective.RichSystemPrompt;
        return effective;
    }

    /// <summary>The camelCase names of the switches the owner has set.</summary>
    public static IReadOnlyList<string> OverriddenNames(ExperimentOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var names = new List<string>();
        if (overrides.WorkingMemory is not null)
        {
            names.Add("workingMemory");
        }

        if (overrides.CompactWindow is not null)
        {
            names.Add("compactWindow");
        }

        if (overrides.LongCacheTtl is not null)
        {
            names.Add("longCacheTtl");
        }

        if (overrides.TailPlacement is not null)
        {
            names.Add("tailPlacement");
        }

        if (overrides.RichSystemPrompt is not null)
        {
            names.Add("richSystemPrompt");
        }

        return names;
    }
}

/// <summary>The effective options for every consumer (registered as <c>Func&lt;WorkingMemoryOptions&gt;</c> in DI).</summary>
public sealed class ExperimentSettingsProvider
{
    private readonly Func<WorkingMemoryOptions> baseline;
    private readonly Func<ExperimentOverrides> overrides;

    /// <summary>Creates the provider.</summary>
    public ExperimentSettingsProvider(Func<WorkingMemoryOptions> baseline, Func<ExperimentOverrides> overrides)
    {
        this.baseline = baseline;
        this.overrides = overrides;
    }

    /// <summary>The effective options now.</summary>
    public WorkingMemoryOptions Current => ExperimentSettings.Resolve(this.baseline(), this.overrides());
}

/// <summary>Outcome of <see cref="ExperimentSettingsStore.Apply"/>.</summary>
/// <param name="Applied">The change was valid and persisted.</param>
/// <param name="Errors">Validation or save errors.</param>
/// <param name="Current">The overrides in force after the call.</param>
public sealed record ExperimentSettingsApplyResult(bool Applied, IReadOnlyList<string> Errors, ExperimentOverrides Current);

/// <summary>
/// The owner's experiment switches in <c>&lt;state&gt;/experiments-settings.json</c> (state volume, kept by Self-Update),
/// persisted atomically (ConsolidationSettingsStore pattern). Read on every use, so a change applies without a deploy.
/// </summary>
public sealed partial class ExperimentSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    private readonly string filePath;
    private readonly ILogger<ExperimentSettingsStore> logger;
    private readonly Lock syncLock = new();
    private ExperimentOverrides current;

    /// <summary>Loads the overrides from <paramref name="filePath"/> (missing or unreadable = none).</summary>
    public ExperimentSettingsStore(string filePath, ILogger<ExperimentSettingsStore> logger)
    {
        this.filePath = filePath;
        this.logger = logger;
        this.current = this.Load();
    }

    /// <summary>The persisted overrides.</summary>
    public ExperimentOverrides Current
    {
        get
        {
            lock (this.syncLock)
            {
                return this.current;
            }
        }
    }

    /// <summary>Merges <paramref name="patch"/> (null members unchanged), validates and persists it.</summary>
    public ExperimentSettingsApplyResult Apply(ExperimentOverrides patch, bool resetToDefaults)
    {
        ArgumentNullException.ThrowIfNull(patch);
        lock (this.syncLock)
        {
            var start = resetToDefaults ? ExperimentOverrides.None : this.current;
            var next = new ExperimentOverrides
            {
                WorkingMemory = patch.WorkingMemory ?? start.WorkingMemory,
                CompactWindow = patch.CompactWindow ?? start.CompactWindow,
                LongCacheTtl = patch.LongCacheTtl ?? start.LongCacheTtl,
                TailPlacement = patch.TailPlacement ?? start.TailPlacement,
                RichSystemPrompt = patch.RichSystemPrompt ?? start.RichSystemPrompt,
            };
            if (next.TailPlacement is { } placement && !Enum.IsDefined(placement))
            {
                return new ExperimentSettingsApplyResult(false, ["tailPlacement must be after or before."], this.current);
            }

            try
            {
                this.Save(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var errorType = ex.GetType().Name;
                this.LogSaveFailed(errorType);
                return new ExperimentSettingsApplyResult(false, ["The settings could not be saved."], this.current);
            }

            this.current = next;
            return new ExperimentSettingsApplyResult(true, [], next);
        }
    }

    private ExperimentOverrides Load()
    {
        if (!File.Exists(this.filePath))
        {
            return ExperimentOverrides.None;
        }

        try
        {
            var loaded = JsonNode.Parse(File.ReadAllText(this.filePath)) as JsonObject;
            if (loaded is null)
            {
                return ExperimentOverrides.None;
            }

            // An invalid tailPlacement must not discard the other switches (nor, on the next save, overwrite them).
            if (loaded.TryGetPropertyValue("tailPlacement", out var placement) && placement is not null && !IsPlacementName(placement))
            {
                loaded.Remove("tailPlacement");
                this.LogInvalidTailPlacement();
            }

            return loaded.Deserialize<ExperimentOverrides>(Json) ?? ExperimentOverrides.None;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            var errorType = ex.GetType().Name;
            this.LogLoadFailed(errorType);
            return ExperimentOverrides.None;
        }
    }

    private static bool IsPlacementName(JsonNode node) =>
        node is JsonValue value
        && value.TryGetValue<string>(out var name)
        && Enum.GetNames<TailPlacement>().Any(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));

    private void Save(ExperimentOverrides overrides)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read experiments-settings.json ({ErrorType}); using the configured values")]
    private partial void LogLoadFailed(string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "experiments-settings.json holds an undefined tailPlacement; ignoring it")]
    private partial void LogInvalidTailPlacement();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save experiments-settings.json ({ErrorType})")]
    private partial void LogSaveFailed(string errorType);
}
