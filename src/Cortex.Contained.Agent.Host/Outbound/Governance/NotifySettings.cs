using System.Globalization;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Effective, validated governance settings (<see cref="NotifyOptions"/> overlaid with <see cref="NotifyOverrides"/>).</summary>
public sealed record NotifySettings
{
    /// <summary>The spec defaults.</summary>
    public static NotifySettings Default { get; } = new();

    /// <summary>Governance on.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Start of the active window (owner zone).</summary>
    public TimeOnly ActiveStart { get; init; } = new(8, 0);

    /// <summary>End of the active window (owner zone).</summary>
    public TimeOnly ActiveEnd { get; init; } = new(22, 0);

    /// <summary>Governed sends + digests per owner-local day.</summary>
    public int DailyBudget { get; init; } = 240;

    /// <summary>Governed sends + digests per rolling minute; over it a send is rejected.</summary>
    public int BurstPerMinute { get; init; } = 12;

    /// <summary>Urgent sends per owner-local day.</summary>
    public int UrgentPerDay { get; init; } = 6;

    /// <summary>Default lifetime of a queued item.</summary>
    public int QueueTtlHours { get; init; } = 18;

    /// <summary>Characters per digest item.</summary>
    public int DigestItemChars { get; init; } = 400;

    /// <summary>Characters per digest.</summary>
    public int DigestMaxChars { get; init; } = 3000;

    /// <summary>Digest channel; null = most recent owner channel.</summary>
    public string? DefaultChannel { get; init; }

    /// <summary>Release tick.</summary>
    public int ReleaseTickSeconds { get; init; } = 60;

    /// <summary>Retention of settled queue rows.</summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary><c>08:00–22:00</c>.</summary>
    public string ActiveWindowText => Format(this.ActiveStart) + "–" + Format(this.ActiveEnd);

    /// <summary><c>22:00–08:00</c>.</summary>
    public string QuietWindowText => Format(this.ActiveEnd) + "–" + Format(this.ActiveStart);

    /// <summary><c>HH:mm</c>, invariant.</summary>
    public static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Parses <c>HH:mm</c>.</summary>
    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>
    /// Overlays <paramref name="overrides"/> on <paramref name="options"/> and validates the result. On any error
    /// returns <see cref="Default"/> and the errors (the caller logs or rejects).
    /// </summary>
    public static NotifySettings Resolve(NotifyOptions options, NotifyOverrides overrides, out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(overrides);
        var problems = new List<string>();
        if (!TryParseTime(overrides.ActiveStart ?? options.ActiveHours.Start, out var start))
        {
            problems.Add("activeHours.start must be HH:mm.");
        }

        if (!TryParseTime(overrides.ActiveEnd ?? options.ActiveHours.End, out var end))
        {
            problems.Add("activeHours.end must be HH:mm.");
        }

        var daily = overrides.DailyBudget ?? options.DailyBudget;
        var burst = overrides.BurstPerMinute ?? options.BurstPerMinute;
        if (overrides is { DailyBudget: { } ownerDaily, BurstPerMinute: null } && ownerDaily >= 1 && burst > ownerDaily)
        {
            // A saved daily budget below the (unsaved) burst cap, e.g. a legacy file written before the burst cap existed.
            burst = ownerDaily;
        }

        var channel = overrides.DefaultChannel ?? options.DefaultChannel;
        var settings = new NotifySettings
        {
            Enabled = overrides.Enabled ?? options.Enabled,
            ActiveStart = start,
            ActiveEnd = end,
            DailyBudget = daily,
            BurstPerMinute = burst,
            UrgentPerDay = overrides.UrgentPerDay ?? options.UrgentPerDay,
            QueueTtlHours = options.QueueTtlHours,
            DigestItemChars = options.DigestItemChars,
            DigestMaxChars = options.DigestMaxChars,
            DefaultChannel = string.IsNullOrWhiteSpace(channel) ? null : channel.Trim(),
            ReleaseTickSeconds = options.ReleaseTickSeconds,
            RetentionDays = options.RetentionDays,
        };

        if (problems.Count == 0)
        {
            problems.AddRange(Validate(settings));
        }

        errors = problems;
        return problems.Count == 0 ? settings : Default;
    }

    /// <summary>Bounds of every setting (spec §7).</summary>
    public static IReadOnlyList<string> Validate(NotifySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = new List<string>();
        if (settings.ActiveStart == settings.ActiveEnd)
        {
            errors.Add("activeHours.start and activeHours.end must differ.");
        }

        Range(errors, "dailyBudget", settings.DailyBudget, 1, 1000);
        Range(errors, "burstPerMinute", settings.BurstPerMinute, 1, 1000);
        if (settings.BurstPerMinute > settings.DailyBudget)
        {
            errors.Add("burstPerMinute must not exceed dailyBudget.");
        }

        Range(errors, "urgentPerDay", settings.UrgentPerDay, 0, 100);
        Range(errors, "queueTtlHours", settings.QueueTtlHours, 1, 168);
        Range(errors, "digestItemChars", settings.DigestItemChars, 50, 2000);
        Range(errors, "digestMaxChars", settings.DigestMaxChars, 200, 20000);
        if (settings.DigestMaxChars < settings.DigestItemChars)
        {
            errors.Add("digestMaxChars must be at least digestItemChars.");
        }

        Range(errors, "releaseTickSeconds", settings.ReleaseTickSeconds, 5, 3600);
        Range(errors, "retentionDays", settings.RetentionDays, 1, 365);
        return errors;
    }

    private static void Range(List<string> errors, string name, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors.Add(string.Create(CultureInfo.InvariantCulture, $"{name} must be in [{min}, {max}]."));
        }
    }
}
