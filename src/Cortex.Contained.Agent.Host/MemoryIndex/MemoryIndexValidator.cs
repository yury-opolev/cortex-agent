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

    /// <summary>The index contains a digit (no numbers, dates or values).</summary>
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
        if (!lines.All(IsTopicLine))
        {
            return Rejected(MemoryIndexRules.LineShape);
        }

        // Secrets first, so a real token is never reported as "digits". The narrow working-memory check: prose such as
        // "password manager" or "token budget" is a harmless topic keyword; a regex timeout counts as a secret.
        if (lines.Any(WorkingMemorySecretCheck.HasSecret))
        {
            return Rejected(MemoryIndexRules.Secret);
        }

        if (content.Any(char.IsDigit))
        {
            return Rejected(MemoryIndexRules.Digits);
        }

        var parsed = lines.Select(ParseLine).ToList();
        if (parsed.Any(l => WordCount(l.Topic) > MaxWords || l.Keywords.Any(IsTooLong)))
        {
            return Rejected(MemoryIndexRules.TooLong);
        }

        var known = TitleForms(titles);
        return parsed.Any(l => l.Keywords.Any(k => !IsGrounded(k, known)))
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

    // "- " + a non-blank topic without a colon + ":" + non-blank keywords.
    private static bool IsTopicLine(string line)
    {
        if (!line.StartsWith("- ", StringComparison.Ordinal))
        {
            return false;
        }

        var colon = line.IndexOf(':', 2);
        return colon > 2 && !string.IsNullOrWhiteSpace(line[2..colon]) && !string.IsNullOrWhiteSpace(line[(colon + 1)..]);
    }

    private static MemoryIndexValidation Rejected(string rule) => new(rule, string.Empty);

    // A validated topic line: the topic name and its comma-separated keywords (blank ones dropped).
    private static (string Topic, List<string> Keywords) ParseLine(string line)
    {
        var colon = line.IndexOf(':', 2);
        var keywords = line[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return (line[2..colon].Trim(), keywords);
    }

    private static int WordCount(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    // More than five words, or sentence punctuation: a trailing . ! ? or one followed by a space ("Node.js" is fine).
    private static bool IsTooLong(string keyword) =>
        WordCount(keyword) > MaxWords
        || keyword.EndsWith('.') || keyword.EndsWith('!') || keyword.EndsWith('?')
        || keyword.Contains(". ", StringComparison.Ordinal) || keyword.Contains("! ", StringComparison.Ordinal) || keyword.Contains("? ", StringComparison.Ordinal);

    private static bool IsGrounded(string keyword, HashSet<string> titleForms) =>
        Words(keyword).All(word => Forms(word).Any(titleForms.Contains));

    private static HashSet<string> TitleForms(IReadOnlyList<MemoryIndexTitle> titles)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var title in titles)
        {
            foreach (var word in Words(title.Title))
            {
                forms.UnionWith(Forms(word));
            }
        }

        return forms;
    }

    // Lower-cased letter/digit runs: "Node.js" → node, js; "cortex-agent" → cortex, agent.
    private static IEnumerable<string> Words(string text)
    {
        var start = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsLetterOrDigit(text[i]))
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                yield return text[start..i].ToLowerInvariant();
                start = -1;
            }
        }

        if (start >= 0)
        {
            yield return text[start..].ToLowerInvariant();
        }
    }

    // A word and its simple singular forms (trailing "s" / "es"), so "habits" matches "habit" in either direction.
    private static IEnumerable<string> Forms(string word)
    {
        yield return word;
        if (word.Length >= 3 && word.EndsWith('s'))
        {
            yield return word[..^1];
        }

        if (word.Length >= 4 && word.EndsWith("es", StringComparison.Ordinal))
        {
            yield return word[..^2];
        }
    }
}
