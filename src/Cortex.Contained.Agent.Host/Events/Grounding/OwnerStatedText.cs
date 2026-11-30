using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Which part of a run's triggering text the owner stated (spec §2.2, owner-stated values). Pure.</summary>
public static class OwnerStatedText
{
    private const string InstructionsMarker = "Instructions:";
    private const string DescriptionMarker = "Description:";

    /// <summary>
    /// The owner's words in <paramref name="text"/>: a user message or a timer intent entirely; for a scheduled task the
    /// description and the instructions (not the generated header with run counts and times); nothing for subagent
    /// completions and coding-agent injections, which are not the owner's words.
    /// </summary>
    public static string? For(AgentMessageSource source, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        switch (source)
        {
            case AgentMessageSource.User:
            case AgentMessageSource.SessionTimer:
                return text;
            case AgentMessageSource.ScheduledTask:
                var parts = new List<string>(2);
                foreach (var line in text.Split('\n'))
                {
                    if (line.StartsWith(DescriptionMarker, StringComparison.Ordinal))
                    {
                        parts.Add(line[DescriptionMarker.Length..].Trim());
                    }
                }

                var instructions = text.LastIndexOf("\n" + InstructionsMarker, StringComparison.Ordinal);
                parts.Add(instructions >= 0 ? text[(instructions + InstructionsMarker.Length + 1)..].Trim() : text);
                return string.Join('\n', parts);
            default:
                return null;
        }
    }
}
