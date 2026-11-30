using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Deterministic mute matching (spec §2.8): task id, producer key, or every keyword as a whole word, ignoring case.</summary>
public static class MuteMatcher
{
    /// <summary>Most keywords per topic rule.</summary>
    public const int MaxKeywords = 3;

    private const int MaxKeywordChars = 40;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>True when <paramref name="rule"/> covers a send by <paramref name="producerKey"/> with <paramref name="text"/>.</summary>
    public static bool Matches(MuteRule rule, string producerKey, string text)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(producerKey);
        ArgumentNullException.ThrowIfNull(text);
        return rule.KeyType switch
        {
            MuteKeyTypes.Task => string.Equals(producerKey, "task:" + rule.KeyValue, StringComparison.Ordinal),
            MuteKeyTypes.Producer => string.Equals(producerKey, "producer:" + rule.KeyValue, StringComparison.Ordinal),
            MuteKeyTypes.Topic => TopicMatches(rule.KeyValue.Split(' ', StringSplitOptions.RemoveEmptyEntries), text),
            _ => false,
        };
    }

    /// <summary>Every keyword occurs in <paramref name="text"/> as a whole word (case-insensitive).</summary>
    public static bool TopicMatches(IReadOnlyList<string> keywords, string text)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        ArgumentNullException.ThrowIfNull(text);
        return keywords.Count > 0 && keywords.All(keyword => Regex.IsMatch(
            text,
            @"(?<![\p{L}\p{N}_])" + Regex.Escape(keyword) + @"(?![\p{L}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout));
    }

    /// <summary>Trimmed, lower-case, distinct, sorted keywords (1–3 single words), or null with <paramref name="error"/>.</summary>
    public static IReadOnlyList<string>? NormalizeKeywords(IEnumerable<string>? raw, out string? error)
    {
        var words = (raw ?? Enumerable.Empty<string>())
            .Select(word => word.Trim().ToLowerInvariant())
            .Where(word => word.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (words.Count == 0)
        {
            error = "keywords: give 1 to 3 words.";
            return null;
        }

        if (words.Count > MaxKeywords)
        {
            error = "keywords: at most 3 words.";
            return null;
        }

        if (words.Any(word => word.Length > MaxKeywordChars || !IsWord(word)))
        {
            error = "keywords: one word each (letters, digits, ' and -).";
            return null;
        }

        error = null;
        return words;
    }

    /// <summary>The stored <c>KeyValue</c> of a topic rule.</summary>
    public static string TopicValue(IEnumerable<string> keywords) => string.Join(' ', keywords);

    private static bool IsWord(string word) =>
        char.IsLetterOrDigit(word[0]) && word.All(c => char.IsLetterOrDigit(c) || c is '\'' or '-');
}
