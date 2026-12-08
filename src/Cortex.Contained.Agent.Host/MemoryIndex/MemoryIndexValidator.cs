using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>Names of the memory-index validation rules (step counter <c>index_rejected_&lt;rule&gt;</c>, logs).</summary>
public static class MemoryIndexRules
{
    /// <summary>The raw output is longer than the runaway guard (a malfunction; never truncated).</summary>
    public const string Runaway = "runaway";

    /// <summary>The model stopped at the output-token limit, so the last line may be cut.</summary>
    public const string Truncated = "truncated";

    /// <summary>Nothing is left after normalisation while memories exist.</summary>
    public const string Empty = "empty";

    /// <summary>A line is not <c>- topic: keywords</c>.</summary>
    public const string LineShape = "line_shape";

    /// <summary>The index contains a number that no current title contains (product and model names the titles carry are allowed).</summary>
    public const string Digits = "digits";

    /// <summary>A line holds a real secret shape (<see cref="WorkingMemorySecretCheck"/>: key/token formats, secret-looking assignments, credentialed URLs).</summary>
    public const string Secret = "secret";

    /// <summary>A topic name or keyword is longer than five words, or a keyword looks like a sentence (sentence punctuation).</summary>
    public const string TooLong = "too_long";

    /// <summary>A keyword uses a word that no current (non-quarantined) title contains.</summary>
    public const string Ungrounded = "ungrounded";
}

/// <summary>The result of <see cref="MemoryIndexValidator.Validate"/>.</summary>
/// <param name="Rule">The first rule that failed, or null when valid.</param>
/// <param name="Content">The normalised index when valid; empty otherwise.</param>
public sealed record MemoryIndexValidation(string? Rule, string Content)
{
    /// <summary>True when no rule failed.</summary>
    public bool IsValid => this.Rule is null;
}

/// <summary>
/// Code validation of the model's index (spec "Validate"). Normalisation only trims whitespace, drops blank lines and one
/// wrapping code fence; nothing is ever truncated — an output over the runaway guard is rejected instead. The index is
/// model-written text derived from owner data and shown to the agent on every turn, so besides the format it must stay a
/// compact topic map: topic names and keywords are short (at most five words, no sentence punctuation) and every
/// keyword word comes from a current title (so it can neither smuggle in text nor outlive the memory it came from).
/// </summary>
public static class MemoryIndexValidator
{
    private const string Fence = "```";

    /// <summary>Most words in one topic name or one keyword.</summary>
    public const int MaxWords = 5;

    /// <summary>
    /// Validates <paramref name="output"/> against the current <paramref name="titles"/>; rules in order: runaway, truncated,
    /// empty, line_shape, secret, digits, too_long, ungrounded.
    /// </summary>
    public static MemoryIndexValidation Validate(string output, IReadOnlyList<MemoryIndexTitle> titles, int runawayChars, string? finishReason)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(titles);
        if (output.Length > runawayChars)
        {
            return Rejected(MemoryIndexRules.Runaway);
        }

        if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase)
            || string.Equals(finishReason, "max_tokens", StringComparison.OrdinalIgnoreCase))
        {
            return Rejected(MemoryIndexRules.Truncated);
        }

        var content = Normalize(output);
        if (content.Length == 0)
        {
            return titles.Count > 0 ? Rejected(MemoryIndexRules.Empty) : new MemoryIndexValidation(null, string.Empty);
        }

        var lines = content.Split('\n');
        if (!lines.All(MemoryIndexText.IsTopicLine))
        {
            return Rejected(MemoryIndexRules.LineShape);
        }

        // Secrets first, so a real token is never reported as "digits". The narrow working-memory check: prose such as
        // "password manager" or "token budget" is a harmless topic keyword; a regex timeout counts as a secret.
        if (lines.Any(WorkingMemorySecretCheck.HasSecret))
        {
            return Rejected(MemoryIndexRules.Secret);
        }

        var known = MemoryIndexText.TitleForms(titles);
        if (MemoryIndexText.HasUngroundedDigits(content, known))
        {
            return Rejected(MemoryIndexRules.Digits);
        }

        var parsed = lines.Select(MemoryIndexText.ParseLine).ToList();
        if (parsed.Any(l => IsTooLong(l.Topic) || l.Keywords.Any(IsTooLong)))
        {
            return Rejected(MemoryIndexRules.TooLong);
        }

        return parsed.Any(l => l.Keywords.Any(k => !MemoryIndexText.IsGrounded(k, known)))
            ? Rejected(MemoryIndexRules.Ungrounded)
            : new MemoryIndexValidation(null, content);
    }

    /// <summary>LF line ends, every line trimmed, blank lines dropped, one wrapping <c>```</c> fence removed.</summary>
    public static string Normalize(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var lines = output.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count >= 2 && lines[0].StartsWith(Fence, StringComparison.Ordinal) && string.Equals(lines[^1], Fence, StringComparison.Ordinal))
        {
            lines = lines.GetRange(1, lines.Count - 2);
        }

        return string.Join('\n', lines);
    }

    private static MemoryIndexValidation Rejected(string rule) => new(rule, string.Empty);

    // More than five words, or sentence punctuation (topic names and keywords alike).
    private static bool IsTooLong(string text) => MemoryIndexText.WordCount(text) > MaxWords || HasSentencePunctuation(text);

    // A trailing . ! ? or one followed by a space ("Node.js" is fine).
    private static bool HasSentencePunctuation(string text) =>
        text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?')
        || text.Contains(". ", StringComparison.Ordinal) || text.Contains("! ", StringComparison.Ordinal) || text.Contains("? ", StringComparison.Ordinal);
}
