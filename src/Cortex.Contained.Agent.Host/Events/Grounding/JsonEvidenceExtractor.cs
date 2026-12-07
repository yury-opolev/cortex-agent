using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Evidence values of one tool result body (spec §3, evidence side). A JSON body is walked leaf by leaf: numbers take
/// a unit from their key (<c>minutesAsleep</c> → minutes, <c>durationMs</c> → ms, …), ISO-8601 strings and epoch
/// numbers under time-like keys become a date and a clock time in the owner zone (a timestamp without an offset is
/// owner-local), short strings become names and are scanned like message text. Any other body is scanned like message
/// text. Pure; bounded by <c>maxChars</c> and <c>maxValues</c>.
/// </summary>
public static partial class JsonEvidenceExtractor
{
    /// <summary>Longest string leaf scanned for values.</summary>
    internal const int MaxStringLeafChars = 200;

    /// <summary>Longest string leaf kept as a name.</summary>
    internal const int MaxNameChars = 120;

    private const int MaxDepth = 64;

    /// <summary>Characters of a non-JSON body (or of one long string leaf) scanned at most.</summary>
    private const int MaxScanChars = 100_000;

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = MaxDepth, AllowTrailingCommas = true };

    /// <summary>The evidence values of <paramref name="body"/>.</summary>
    /// <param name="body">The full tool result text.</param>
    /// <param name="context">Owner zone and instant.</param>
    /// <param name="maxValues">Values returned at most.</param>
    /// <param name="maxChars">Characters of <paramref name="body"/> read at most.</param>
    public static IReadOnlyList<EvidenceValue> Extract(string body, ExtractionContext context, int maxValues, int maxChars) =>
        ExtractWithStatus(body, context, maxValues, maxChars).Values;

    /// <summary>
    /// The evidence values of <paramref name="body"/> and whether the extraction lost any: <c>Truncated</c> when the
    /// body was cut at <paramref name="maxChars"/>, a cap was hit or the text scan was cut; <c>TimedOut</c> when a
    /// pattern hit its timeout. Either makes the run's evidence incomplete.
    /// </summary>
    public static ExtractionOutcome ExtractWithStatus(string body, ExtractionContext context, int maxValues, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(context);
        var state = new State { Truncated = body.Length > maxChars };
        var text = state.Truncated ? body[..maxChars] : body;
        var values = new List<EvidenceValue>();
        if (!TryJson(text, context, maxValues, values, state))
        {
            values.Clear();
            ScanText(text, context, maxValues, values, state);
        }

        if (values.Count > maxValues)
        {
            values.RemoveRange(maxValues, values.Count - maxValues);
            state.Truncated = true;
        }

        return new ExtractionOutcome(values, state.Truncated, state.TimedOut);
    }

    // Text scan: bounded well below the body cap, in chunks that end at a line or word break.
    private static void ScanText(string text, ExtractionContext context, int maxValues, List<EvidenceValue> values, State state)
    {
        var limit = Math.Min(text.Length, MaxScanChars);
        state.Truncated |= text.Length > limit;
        var position = 0;
        while (position < limit && values.Count < maxValues)
        {
            var length = Math.Min(ValueExtractor.MaxTextChars, limit - position);
            if (position + length < limit)
            {
                var cut = text.LastIndexOfAny(['\n', ' '], position + length - 1, length);
                if (cut > position)
                {
                    length = cut - position + 1;
                }
            }

            var result = ValueExtractor.Extract(text.Substring(position, length), context, maxValues - values.Count, length);
            values.AddRange(result.Values.Select(EvidenceValue.From));
            state.Truncated |= result.Truncated;
            state.TimedOut |= result.TimedOut;
            position += length;
        }

        state.Truncated |= position < limit;
    }

    /// <summary>The lower-case words of a JSON key: <c>minutesAsleep</c> → <c>minutes, asleep</c>.</summary>
    internal static IReadOnlyList<string> KeyWords(string key)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }

            if (current.Length > 0 && char.IsUpper(c) && (char.IsLower(key[i - 1]) || (i + 1 < key.Length && char.IsLower(key[i + 1]))))
            {
                Flush();
            }

            current.Append(char.ToLowerInvariant(c));
        }

        Flush();
        return words;

        void Flush()
        {
            if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
    }

    /// <summary>The unit a key gives its number, if any.</summary>
    internal static UnitInfo? UnitFromKey(string key)
    {
        foreach (var word in KeyWords(key))
        {
            UnitInfo? unit = word switch
            {
                "ms" or "millis" or "milliseconds" => new UnitInfo(GroundingValueKind.Duration, null, 1.0 / 60_000),
                "seconds" or "second" or "sec" or "secs" => new UnitInfo(GroundingValueKind.Duration, null, 1.0 / 60),
                "minutes" or "minute" or "min" or "mins" => new UnitInfo(GroundingValueKind.Duration, null, 1),
                "hours" or "hour" or "hrs" => new UnitInfo(GroundingValueKind.Duration, null, 60),
                "kg" or "kilograms" => new UnitInfo(GroundingValueKind.Quantity, "kg", 1),
                "km" or "kilometers" or "kilometres" => new UnitInfo(GroundingValueKind.Quantity, "km", 1),
                "steps" => new UnitInfo(GroundingValueKind.Quantity, "steps", 1),
                "percent" or "pct" or "percentage" => UnitTable.Percent,
                "bpm" or "heart" => new UnitInfo(GroundingValueKind.Quantity, "bpm", 1),
                "temp" or "temperature" or "celsius" => new UnitInfo(GroundingValueKind.Quantity, UnitTable.Celsius, 1),
                "kcal" or "calories" => new UnitInfo(GroundingValueKind.Quantity, "kcal", 1),
                _ => null,
            };
            if (unit is not null)
            {
                return unit;
            }
        }

        return null;
    }

    /// <summary>True for keys that name an instant (<c>time</c>, <c>date</c>, <c>start</c>, <c>end</c>, <c>…At</c>, <c>timestamp</c>).</summary>
    internal static bool IsTimeKey(string key) =>
        KeyWords(key).Any(word => word is "time" or "date" or "start" or "end" or "at" or "timestamp" or "ts");

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$", RegexOptions.CultureInvariant, ValueExtractor.RegexTimeoutMs)]
    private static partial Regex IsoTimestampRegex();

    private static bool TryJson(string text, ExtractionContext context, int maxValues, List<EvidenceValue> values, State state)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '['))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text, DocumentOptions);
            Walk(document.RootElement, key: null, context, maxValues, values, state);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Walk(JsonElement element, string? key, ExtractionContext context, int maxValues, List<EvidenceValue> values, State state)
    {
        if (values.Count >= maxValues)
        {
            state.Truncated = true;
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Walk(property.Value, property.Name, context, maxValues, values, state);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, key, context, maxValues, values, state);
                }

                break;
            case JsonValueKind.Number when element.TryGetDouble(out var number):
                AddNumber(number, key, context, values);
                break;
            case JsonValueKind.String:
                AddString(element.GetString() ?? string.Empty, context, values, state);
                break;
        }
    }

    private static void AddNumber(double number, string? key, ExtractionContext context, List<EvidenceValue> values)
    {
        if (key is not null && IsTimeKey(key) && EpochInstant(number) is { } instant)
        {
            AddInstant(TimeZoneInfo.ConvertTime(instant, context.Zone).DateTime, values);
            return;
        }

        if (key is not null && UnitFromKey(key) is { } unit)
        {
            values.Add(new EvidenceValue(unit.Kind, number * unit.Factor, unit.BaseUnit));
            return;
        }

        values.Add(new EvidenceValue(GroundingValueKind.Number, number));
    }

    private static void AddString(string value, ExtractionContext context, List<EvidenceValue> values, State state)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (text.Length <= 40 && IsoTimestampRegex().IsMatch(text) && TryInstant(text, context, out var local, out var hasTime))
        {
            if (hasTime)
            {
                AddInstant(local, values);
            }
            else
            {
                values.Add(new EvidenceValue(GroundingValueKind.CalendarDate, DateOnly.FromDateTime(local).DayNumber));
            }

            return;
        }

        if (text.Length <= MaxNameChars)
        {
            values.Add(new EvidenceValue(GroundingValueKind.Name, 0, Text: text.ToLowerInvariant()));
        }

        var found = new List<EvidenceValue>();
        ScanText(text, context, ValueExtractor.DefaultMaxValues, found, state);
        values.AddRange(found.Where(v => v.Kind != GroundingValueKind.Name));
    }

    private sealed class State
    {
        public bool Truncated { get; set; }

        public bool TimedOut { get; set; }
    }

    private static void AddInstant(DateTime local, List<EvidenceValue> values)
    {
        values.Add(new EvidenceValue(GroundingValueKind.CalendarDate, DateOnly.FromDateTime(local).DayNumber));
        values.Add(new EvidenceValue(GroundingValueKind.ClockTime, (local.Hour * 60) + local.Minute));
    }

    private static DateTimeOffset? EpochInstant(double number)
    {
        if (number is >= 1e12 and < 1e14)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)number);
        }

        return number is >= 1e9 and < 1e11 ? DateTimeOffset.FromUnixTimeSeconds((long)number) : null;
    }

    private static bool TryInstant(string text, ExtractionContext context, out DateTime local, out bool hasTime)
    {
        hasTime = text.Length > 10;
        var withZone = text.EndsWith('Z') || (text.Length > 19 && (text[^6] is '+' or '-' || text[^5] is '+' or '-'));
        if (withZone && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
        {
            local = TimeZoneInfo.ConvertTime(instant, context.Zone).DateTime;
            return true;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out local);
    }
}
