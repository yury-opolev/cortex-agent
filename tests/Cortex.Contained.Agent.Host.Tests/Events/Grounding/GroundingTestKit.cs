using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

/// <summary>Shared fixtures: Sunday 29 November 2026, 13:00 in Paris (UTC+1).</summary>
internal static class GroundingTestKit
{
    private const string TimedOut = "A grounding pattern hit its match timeout (a machine stall): the extracted values are incomplete.";

    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public static ExtractionContext Context => new(Paris, Now);

    public static double Day(int year, int month, int day) => new DateOnly(year, month, day).DayNumber;

    public static ExtractedValue Single(string text) => Assert.Single(Values(text));

    /// <summary>The message-side values of <paramref name="text"/>; fails if a pattern timed out.</summary>
    public static IReadOnlyList<ExtractedValue> Values(string text)
    {
        var result = ValueExtractor.Extract(text, Context);
        Assert.False(result.TimedOut, TimedOut);
        return result.Values;
    }

    /// <summary>The evidence values of <paramref name="body"/>; fails if a pattern timed out.</summary>
    public static IReadOnlyList<EvidenceValue> Evidence(string body)
    {
        var outcome = JsonEvidenceExtractor.ExtractWithStatus(body, Context, maxValues: 500, maxChars: 1_048_576);
        Assert.False(outcome.TimedOut, TimedOut);
        return outcome.Values;
    }

    public static GroundingResult Check(string text, IReadOnlyList<EvidenceValue>? owner = null, bool partial = false, int maxSpans = 40, IReadOnlyList<(string Id, string Body)>? evidence = null) =>
        GroundingMatcher.Match(
            text,
            Values(text),
            owner ?? [],
            [.. (evidence ?? []).Select(e => new EvidenceItem(e.Id, Evidence(e.Body)))],
            maxSpans,
            partial);
}
