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

    /// <summary>Returns <paramref name="text"/> flattened to one line, with <c># ` * "</c> replaced by <c>'</c>, <c>&lt; &gt;</c> by <c>‹ ›</c> (so it cannot close a fence) and capped.</summary>
    public static string Sanitize(string? text)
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

        var cleaned = builder.ToString().Trim();
        return cleaned.Length <= MaxAgentAuthoredTextChars
            ? cleaned
            : cleaned[..MaxAgentAuthoredTextChars] + "…";
    }
}
