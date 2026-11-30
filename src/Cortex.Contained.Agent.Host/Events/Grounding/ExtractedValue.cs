namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>One concrete value found in a text.</summary>
/// <param name="Start">Offset of the first character in the text.</param>
/// <param name="Length">Characters covered (number plus unit, prefix or tense word).</param>
/// <param name="Kind">What the value states.</param>
/// <param name="Value">The normalised value (see <see cref="GroundingValueKind"/>).</param>
/// <param name="Unit">Base unit of a quantity (<c>kg</c>, <c>km</c>, <c>C</c>, <c>bpm</c>, <c>kcal</c>, <c>steps</c>, currency code); <c>12h</c> for an hour that may be am or pm; otherwise null.</param>
/// <param name="Precision">The displayed resolution in normalised units (0 = exact).</param>
/// <param name="Hedged">Preceded by a hedge word (<c>about</c>, <c>ca.</c>, <c>omkring</c>, …).</param>
/// <param name="Text">The case-folded text of a <see cref="GroundingValueKind.Name"/>.</param>
public readonly record struct ExtractedValue(int Start, int Length, GroundingValueKind Kind, double Value, string? Unit, double Precision, bool Hedged, string? Text = null);

/// <summary>One value taken from a tool result or an owner message (no offsets: evidence text is never kept).</summary>
/// <param name="Kind">What the value states.</param>
/// <param name="Value">The normalised value.</param>
/// <param name="Unit">See <see cref="ExtractedValue.Unit"/>; null for a unit-less number.</param>
/// <param name="Text">Case-folded text of a name or short string.</param>
public readonly record struct EvidenceValue(GroundingValueKind Kind, double Value, string? Unit = null, string? Text = null)
{
    /// <summary>The evidence form of a value extracted from text.</summary>
    public static EvidenceValue From(ExtractedValue value) => new(value.Kind, value.Value, value.Unit, value.Text);
}

/// <summary>What relative dates and timestamps are resolved against.</summary>
/// <param name="Zone">The owner's time zone.</param>
/// <param name="Now">The send (or capture) instant.</param>
public sealed record ExtractionContext(TimeZoneInfo Zone, DateTimeOffset Now)
{
    /// <summary>The owner-local date of <see cref="Now"/>.</summary>
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(this.Now, this.Zone).DateTime);
}

/// <summary>Values found in one text.</summary>
/// <param name="Values">Values in text order.</param>
/// <param name="Truncated">The text or the value list was cut at its cap.</param>
/// <param name="TimedOut">A pattern hit its match timeout; the values are incomplete.</param>
public sealed record ExtractionResult(IReadOnlyList<ExtractedValue> Values, bool Truncated, bool TimedOut);

/// <summary>Evidence values of one tool result and whether the extraction lost any.</summary>
/// <param name="Values">The values found.</param>
/// <param name="Truncated">The body or the value list was cut at a cap.</param>
/// <param name="TimedOut">A pattern hit its match timeout.</param>
public sealed record ExtractionOutcome(IReadOnlyList<EvidenceValue> Values, bool Truncated, bool TimedOut);
