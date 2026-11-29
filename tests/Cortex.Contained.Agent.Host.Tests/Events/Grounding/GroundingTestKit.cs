using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

/// <summary>Shared fixtures: Sunday 29 November 2026, 13:00 in Paris (UTC+1).</summary>
internal static class GroundingTestKit
{
    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public static ExtractionContext Context => new(Paris, Now);

    public static double Day(int year, int month, int day) => new DateOnly(year, month, day).DayNumber;

    public static ExtractedValue Single(string text)
    {
        var values = ValueExtractor.Extract(text, Context).Values;
        return Assert.Single(values);
    }

    public static IReadOnlyList<EvidenceValue> Evidence(string body) =>
        JsonEvidenceExtractor.Extract(body, Context, maxValues: 500, maxChars: 1_048_576);

    public static GroundingResult Check(string text, IReadOnlyList<EvidenceValue>? owner = null, bool partial = false, int maxSpans = 40, IReadOnlyList<(string Id, string Body)>? evidence = null) =>
        GroundingMatcher.Match(
            text,
            ValueExtractor.Extract(text, Context).Values,
            owner ?? [],
            [.. (evidence ?? []).Select(e => new EvidenceItem(e.Id, Evidence(e.Body)))],
            maxSpans,
            partial);
}
