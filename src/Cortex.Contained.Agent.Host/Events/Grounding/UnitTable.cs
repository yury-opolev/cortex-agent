using System.Collections.Frozen;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>A unit: the kind it gives a number, its base unit and the factor to that base.</summary>
/// <param name="Kind"><see cref="GroundingValueKind.Duration"/>, <see cref="GroundingValueKind.Quantity"/> or <see cref="GroundingValueKind.Percent"/>.</param>
/// <param name="BaseUnit">Base unit of a quantity; null for durations (minutes) and percentages.</param>
/// <param name="Factor">Multiplier from this unit to the base unit.</param>
public readonly record struct UnitInfo(GroundingValueKind Kind, string? BaseUnit, double Factor);

/// <summary>
/// English and Danish unit aliases (spec §3). Lookups are lower-case. A bare <c>m</c> is not a unit: it means
/// minutes in <c>7h47m</c> (handled by the compound-duration pattern) and metres elsewhere.
/// </summary>
public static class UnitTable
{
    /// <summary>Base unit of temperatures (degrees Celsius).</summary>
    public const string Celsius = "C";

    private static readonly UnitInfo Hours = new(GroundingValueKind.Duration, null, 60);
    private static readonly UnitInfo Minutes = new(GroundingValueKind.Duration, null, 1);
    private static readonly UnitInfo Seconds = new(GroundingValueKind.Duration, null, 1.0 / 60);
    private static readonly UnitInfo Millis = new(GroundingValueKind.Duration, null, 1.0 / 60_000);
    private static readonly UnitInfo Kilograms = new(GroundingValueKind.Quantity, "kg", 1);
    private static readonly UnitInfo Grams = new(GroundingValueKind.Quantity, "kg", 0.001);
    private static readonly UnitInfo Kilometres = new(GroundingValueKind.Quantity, "km", 1);
    private static readonly UnitInfo Metres = new(GroundingValueKind.Quantity, "km", 0.001);
    private static readonly UnitInfo Miles = new(GroundingValueKind.Quantity, "km", 1.609344);
    private static readonly UnitInfo Degrees = new(GroundingValueKind.Quantity, Celsius, 1);
    private static readonly UnitInfo Bpm = new(GroundingValueKind.Quantity, "bpm", 1);
    private static readonly UnitInfo Kcal = new(GroundingValueKind.Quantity, "kcal", 1);
    private static readonly UnitInfo Steps = new(GroundingValueKind.Quantity, "steps", 1);
    private static readonly UnitInfo PercentUnit = new(GroundingValueKind.Percent, null, 1);

    // Minutes, seconds, hours → minutes; kilo- and base unit → kilo-.
    private static readonly double[] DurationFactors = [1, 1.0 / 60, 60];
    private static readonly double[] MetricFactors = [1, 0.001];
    private static readonly double[] UnitFactor = [1];

    private static readonly FrozenDictionary<string, UnitInfo> suffixes = new Dictionary<string, UnitInfo>(StringComparer.Ordinal)
    {
        ["h"] = Hours, ["hr"] = Hours, ["hrs"] = Hours, ["hour"] = Hours, ["hours"] = Hours, ["t"] = Hours, ["time"] = Hours, ["timer"] = Hours,
        ["min"] = Minutes, ["mins"] = Minutes, ["minute"] = Minutes, ["minutes"] = Minutes, ["minut"] = Minutes, ["minutter"] = Minutes,
        ["s"] = Seconds, ["sec"] = Seconds, ["secs"] = Seconds, ["second"] = Seconds, ["seconds"] = Seconds, ["sek"] = Seconds, ["sekund"] = Seconds, ["sekunder"] = Seconds,
        ["ms"] = Millis,
        ["kg"] = Kilograms, ["kilo"] = Kilograms, ["kilos"] = Kilograms, ["kilogram"] = Kilograms, ["kilograms"] = Kilograms,
        ["g"] = Grams, ["gram"] = Grams, ["grams"] = Grams,
        ["km"] = Kilometres, ["kilometer"] = Kilometres, ["kilometers"] = Kilometres, ["kilometre"] = Kilometres, ["kilometres"] = Kilometres,
        ["meter"] = Metres, ["meters"] = Metres, ["metre"] = Metres, ["metres"] = Metres,
        ["mi"] = Miles, ["mile"] = Miles, ["miles"] = Miles,
        ["°"] = Degrees, ["°c"] = Degrees, ["degrees"] = Degrees, ["grader"] = Degrees,
        ["bpm"] = Bpm,
        ["kcal"] = Kcal, ["calories"] = Kcal, ["kalorier"] = Kcal,
        ["steps"] = Steps, ["step"] = Steps, ["skridt"] = Steps,
        ["%"] = PercentUnit, ["pct"] = PercentUnit, ["percent"] = PercentUnit, ["procent"] = PercentUnit,
        ["kr"] = Currency("DKK"), ["dkk"] = Currency("DKK"), ["eur"] = Currency("EUR"), ["euro"] = Currency("EUR"), ["euros"] = Currency("EUR"),
        ["€"] = Currency("EUR"), ["usd"] = Currency("USD"), ["gbp"] = Currency("GBP"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, UnitInfo> prefixes = new Dictionary<string, UnitInfo>(StringComparer.Ordinal)
    {
        ["€"] = Currency("EUR"), ["$"] = Currency("USD"), ["£"] = Currency("GBP"),
        ["kr"] = Currency("DKK"), ["dkk"] = Currency("DKK"), ["eur"] = Currency("EUR"), ["usd"] = Currency("USD"), ["gbp"] = Currency("GBP"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Percentages.</summary>
    public static UnitInfo Percent => PercentUnit;

    /// <summary>The unit written after a number (lower-case alias), if any.</summary>
    public static bool TrySuffix(string alias, out UnitInfo unit) => suffixes.TryGetValue(alias, out unit);

    /// <summary>The currency written before a number (lower-case alias or symbol), if any.</summary>
    public static bool TryPrefix(string alias, out UnitInfo unit) => prefixes.TryGetValue(alias, out unit);

    /// <summary>
    /// The values a unit-less evidence number may express a message value as (spec §4): the dimension's common
    /// units, each with the factor from that unit to the base unit.
    /// </summary>
    public static IReadOnlyList<double> CommonFactors(GroundingValueKind kind, string? baseUnit) => (kind, baseUnit) switch
    {
        (GroundingValueKind.Duration, _) => DurationFactors,
        (GroundingValueKind.Quantity, "kg" or "km") => MetricFactors,
        _ => UnitFactor,
    };

    private static UnitInfo Currency(string code) => new(GroundingValueKind.Quantity, code, 1);
}
