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
/// wrapping code fence; nothing is ever truncated — an output over the runaway guard is rejected instead.
/// </summary>
public static class MemoryIndexValidator
{
    private const string Fence = "```";

    /// <summary>Validates <paramref name="output"/>; rules in order: runaway, truncated, empty, line_shape, secret, digits.</summary>
    public static MemoryIndexValidation Validate(string output, int memoryCount, int runawayChars, string? finishReason)
    {
        ArgumentNullException.ThrowIfNull(output);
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
            return memoryCount > 0 ? Rejected(MemoryIndexRules.Empty) : new MemoryIndexValidation(null, string.Empty);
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

        return content.Any(char.IsDigit) ? Rejected(MemoryIndexRules.Digits) : new MemoryIndexValidation(null, content);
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
}
