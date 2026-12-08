namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>
/// Word-level helpers shared by the index validator and the pruner, so "is this keyword supported by a current title"
/// has exactly one implementation: lower-cased letter/digit runs, with simple plurals (a trailing "s" / "es") matched
/// both ways.
/// </summary>
public static class MemoryIndexText
{
    /// <summary>Splits a validated line <c>- topic: keyword, keyword</c> into its topic and its non-blank keywords (the shape is already checked).</summary>
    public static (string Topic, List<string> Keywords) ParseLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var colon = line.IndexOf(':', 2);
        var keywords = line[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return (line[2..colon].Trim(), keywords);
    }

    /// <summary>True when <paramref name="line"/> has the shape <c>- topic: keywords</c> (a non-blank topic and non-blank keywords).</summary>
    public static bool IsTopicLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!line.StartsWith("- ", StringComparison.Ordinal))
        {
            return false;
        }

        var colon = line.IndexOf(':', 2);
        return colon > 2 && !string.IsNullOrWhiteSpace(line[2..colon]) && !string.IsNullOrWhiteSpace(line[(colon + 1)..]);
    }

    /// <summary>The word forms of every current title (each word and its singular forms).</summary>
    public static HashSet<string> TitleForms(IEnumerable<MemoryIndexTitle> titles)
    {
        ArgumentNullException.ThrowIfNull(titles);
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

    /// <summary>True when every word of <paramref name="keyword"/> appears (in some form) in the words of the current titles.</summary>
    public static bool IsGrounded(string keyword, HashSet<string> titleForms)
    {
        ArgumentNullException.ThrowIfNull(keyword);
        ArgumentNullException.ThrowIfNull(titleForms);
        return Words(keyword).All(word => Forms(word).Any(titleForms.Contains));
    }

    /// <summary>True when at least one word of <paramref name="text"/> appears (in some form) in the words of the current titles.</summary>
    public static bool HasGroundedWord(string text, HashSet<string> titleForms)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(titleForms);
        return Words(text).Any(word => Forms(word).Any(titleForms.Contains));
    }

    /// <summary>
    /// True when some token of <paramref name="text"/> that contains a digit (lower-cased letter/digit run, e.g. "5090",
    /// "ps5") is not a word of any current title, so product and model names the titles carry ("RTX 5090") stay legal
    /// while invented or reworded numbers ("72 kg") do not.
    /// </summary>
    public static bool HasUngroundedDigits(string text, HashSet<string> titleForms)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(titleForms);
        return Words(text).Any(word => word.Any(char.IsDigit) && !titleForms.Contains(word));
    }

    /// <summary>Whitespace-separated words of <paramref name="text"/>.</summary>
    public static int WordCount(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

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
