using System.Globalization;
using System.Text;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>A memory as the rich system prompt shows it: its topic and its title (never logged).</summary>
/// <param name="Topic">The memory's first tag (<see cref="RichPromptText.Topic"/>).</param>
/// <param name="Title">Its title or stand-in (<see cref="RichPromptText.Title"/>).</param>
public sealed record RichPromptMemory(string Topic, string Title);

/// <summary>Whether a skill's text may enter the rich system prompt.</summary>
public enum SkillTrust
{
    /// <summary>The safety check approved the skill's current text.</summary>
    Included,

    /// <summary>The safety check rejected the skill's current text.</summary>
    Rejected,

    /// <summary>No verdict for the current text yet (not vetted, or the check failed).</summary>
    Pending,
}

/// <summary>A skill and the full text of its <c>SKILL.md</c> (never logged); a skill that is not <see cref="SkillTrust.Included"/> carries no text.</summary>
public sealed record RichPromptSkill(string Name, string Content, SkillTrust Trust = SkillTrust.Included);

/// <summary>
/// The rules of the replay evaluation's "large system prompt" (settings S1/S2, <c>ReplayKnowledgeBuilder</c>), shared by
/// the replay and the live rich system prompt so both show the same topics, titles and skills: the topic is a memory's
/// first non-blank tag, else <c>other</c>; the title is the title, else the content, cut to <see cref="UntitledChars"/> characters plus an ellipsis;
/// both flattened with <see cref="PromptText.Flatten"/> (one line, <c># ` * "</c> defused) because they are the owner's data and
/// must not restructure the prompt; topics are ordered by size, then by name.
/// </summary>
public static class RichPromptText
{
    /// <summary>The topic of a memory without tags.</summary>
    public const string OtherTopic = "other";

    /// <summary>Content characters that stand in for a missing title (the replay's rule).</summary>
    public const int UntitledChars = 60;

    /// <summary>Heading of the full skill texts.</summary>
    public const string SkillsHeading = "## Skills (full text)\n";

    /// <summary>The first non-blank tag (flattened), else <see cref="OtherTopic"/>.</summary>
    public static string Topic(IReadOnlyList<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        return tags.Count > 0 && !string.IsNullOrWhiteSpace(tags[0]) ? PromptText.Flatten(tags[0]) : OtherTopic;
    }

    /// <summary>The flattened title, else the first <see cref="UntitledChars"/> content characters (flattened) plus <c>…</c> when cut.</summary>
    public static string Title(string? title, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!string.IsNullOrWhiteSpace(title))
        {
            return PromptText.Flatten(title);
        }

        return content.Length <= UntitledChars
            ? PromptText.Flatten(content)
            : PromptText.Flatten(content[..UntitledChars]) + "…";
    }

    /// <summary><paramref name="items"/> grouped by topic, largest topic first, then by topic name (ordinal); items keep their order.</summary>
    public static IReadOnlyList<IGrouping<string, T>> GroupByTopic<T>(IEnumerable<T> items, Func<T, string> topic)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(topic);
        return [.. items.GroupBy(topic, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)];
    }

    /// <summary><c>- topic (count): title; title</c>, or <c>- topic (count)</c> when no title is shown.</summary>
    public static string TopicLine(string topic, int count, IReadOnlyList<string> titles)
    {
        ArgumentNullException.ThrowIfNull(titles);
        var head = string.Create(CultureInfo.InvariantCulture, $"- {topic} ({count})");
        return titles.Count == 0 ? head : head + ": " + string.Join("; ", titles);
    }

    /// <summary>Every discovered skill whose <c>SKILL.md</c> can still be read, in the registry's order (by name).</summary>
    public static IReadOnlyList<RichPromptSkill> ReadSkills(SkillRegistry? skills)
    {
        if (skills is null)
        {
            return [];
        }

        var read = new List<RichPromptSkill>();
        foreach (var entry in skills.GetSkillsSummary())
        {
            if (skills.ReadSkillContent(entry.Name) is { } content)
            {
                read.Add(new RichPromptSkill(entry.Name, content));
            }
        }

        return read;
    }

    /// <summary>Appends <see cref="SkillsHeading"/> and, per skill, <c>### name</c> and its trimmed text followed by a blank line.</summary>
    public static void AppendSkills(StringBuilder builder, IReadOnlyList<RichPromptSkill> skills)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(skills);
        builder.Append(SkillsHeading);
        foreach (var skill in skills)
        {
            builder.Append("### ").Append(skill.Name).Append('\n').Append(skill.Content.Trim()).Append("\n\n");
        }
    }
}
