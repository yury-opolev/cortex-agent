namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// Makes agent- or subagent-authored text safe to place in a prompt: newlines collapse, markdown
/// structure is defused and length is capped — enough to identify an item at a glance, never enough
/// to restructure the prompt or carry a payload.
/// </summary>
public static class PromptText
{
    /// <summary>Cap on one piece of agent-authored text.</summary>
    public const int MaxAgentAuthoredTextChars = 160;

    /// <summary>Returns <see cref="Flatten"/> capped at <see cref="MaxAgentAuthoredTextChars"/>.</summary>
    public static string Sanitize(string? text)
    {
        var cleaned = Flatten(text);
        return cleaned.Length <= MaxAgentAuthoredTextChars
            ? cleaned
            : cleaned[..MaxAgentAuthoredTextChars] + "…";
    }

    /// <summary>
    /// Returns <paramref name="text"/> flattened to one line, with <c># ` * "</c> replaced by <c>'</c> and <c>&lt; &gt;</c>
    /// by <c>‹ ›</c> (so it cannot close a fence) — never shortened (working-memory notes have no text cap).
    /// </summary>
    public static string Flatten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var flattened = text.ReplaceLineEndings(" ").Replace('\t', ' ');
        var builder = new System.Text.StringBuilder(flattened.Length);
        foreach (var ch in flattened)
        {
            builder.Append(ch switch { '#' or '`' or '*' or '"' => '\'', '<' => '‹', '>' => '›', _ => ch });
        }

        return builder.ToString().Trim();
    }
}
