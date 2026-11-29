using System.Text.Json;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>A lesson as parsed from the reviewer (validated: known kind, ≥ 1 allowed ref, one line ≤ 200 chars).</summary>
/// <param name="Kind">A <see cref="LessonKinds"/> value.</param>
/// <param name="Target">A <see cref="RuleTargets"/> value.</param>
/// <param name="Refs">Cited references (all present in the chunk).</param>
/// <param name="Text">The lesson sentence.</param>
public sealed record ParsedLesson(string Kind, string Target, IReadOnlyList<string> Refs, string Text);

/// <summary>Reviewer output → lessons. Output is data: unknown kinds, refs not in the chunk and unknown skills are dropped or coerced.</summary>
public static class LessonParser
{
    /// <summary>Most lessons per chunk.</summary>
    public const int MaxLessons = 5;

    /// <summary>Longest lesson text.</summary>
    public const int MaxLessonChars = 200;

    /// <summary>The valid lessons of <paramref name="content"/>; empty on malformed output.</summary>
    public static IReadOnlyList<ParsedLesson> Parse(string content, IReadOnlySet<string> allowedRefs, IReadOnlyCollection<string> skills)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(allowedRefs);
        ArgumentNullException.ThrowIfNull(skills);
        var lessons = new List<ParsedLesson>();
        try
        {
            using var document = JsonDocument.Parse(MemoryConsolidationService.StripToJson(content));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("lessons", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return lessons;
            }

            foreach (var item in items.EnumerateArray())
            {
                if (lessons.Count == MaxLessons)
                {
                    break;
                }

                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var kind = Text(item, "kind")?.Trim().ToLowerInvariant();
                var text = SingleLine(Text(item, "lesson"));
                var refs = AllowedRefs(item, allowedRefs);
                if (!LessonKinds.IsKnown(kind) || text.Length == 0 || refs.Count == 0)
                {
                    continue;
                }

                var target = RuleTargets.TryGetSkill(Text(item, "target"), out var skill) && skills.Contains(skill, StringComparer.Ordinal)
                    ? RuleTargets.Skill(skill)
                    : RuleTargets.SelfNotes;
                lessons.Add(new ParsedLesson(kind!, target, refs, text.Length > MaxLessonChars ? text[..MaxLessonChars] : text));
            }
        }
        catch (JsonException)
        {
            lessons.Clear();
        }

        return lessons;
    }

    private static string SingleLine(string? text) =>
        text is null ? string.Empty : text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static List<string> AllowedRefs(JsonElement item, IReadOnlySet<string> allowed)
    {
        var refs = new List<string>();
        if (item.TryGetProperty("refs", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var reference in array.EnumerateArray())
            {
                if (reference.ValueKind == JsonValueKind.String && reference.GetString() is { } value && allowed.Contains(value) && !refs.Contains(value))
                {
                    refs.Add(value);
                }
            }
        }

        return refs;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
