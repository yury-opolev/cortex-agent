using System.Globalization;
using System.Text;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>The system-prompt additions and how many memories were only counted because they changed after the session start.</summary>
public sealed record ReplayKnowledge(string Text, int LaterTouched)
{
    public static ReplayKnowledge None { get; } = new(string.Empty, 0);
}

/// <summary>
/// The "large system prompt" additions of S1/S2 (a deliberate stress test, spec "Research constraints"): a memory
/// topic index (first tag → titles), the full text of every skill and, for S2, memory content of the largest topics
/// up to a budget. Membership is by creation: memories created before the session started. A memory consolidation
/// changed after the start (<c>UpdatedAt &gt;= asOf</c>) is only counted toward its topic — its current title and
/// content may hold later facts, so they are never shown (index) or used (detail); their number is reported. The
/// bytes are stable within a session (cache-friendly). Capped at <c>maxTokens</c>, cut at a line end.
/// </summary>
public sealed class ReplayKnowledgeBuilder
{
    internal const int PageSize = 200;
    internal const int CharsPerToken = 4;

    private readonly IMemoryManagementService? memories;
    private readonly SkillRegistry? skills;

    public ReplayKnowledgeBuilder(IMemoryManagementService? memories, SkillRegistry? skills)
    {
        this.memories = memories;
        this.skills = skills;
    }

    public async Task<ReplayKnowledge> BuildAsync(SystemPromptExtras level, DateTimeOffset asOf, int detailTokens, int maxTokens, CancellationToken cancellationToken)
    {
        if (level == SystemPromptExtras.None)
        {
            return ReplayKnowledge.None;
        }

        var items = await this.MemoriesAsync(asOf, cancellationToken).ConfigureAwait(false);
        var skillEntries = this.skills?.GetSkillsSummary() ?? [];
        if (items.Count == 0 && skillEntries.Count == 0)
        {
            return ReplayKnowledge.None;
        }

        var laterTouched = items.Count(m => m.UpdatedAt >= asOf);
        var topics = items.GroupBy(Topic, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();
        if (topics.Count > 0)
        {
            builder.Append(CultureInfo.InvariantCulture, $"## Memory topic index\nWhat your long-term memory holds, by topic, as of {asOf:yyyy-MM-dd}. Search memory before stating a detail.\n");
            foreach (var topic in topics)
            {
                var known = topic.Where(m => m.UpdatedAt < asOf).ToList();
                builder.Append(CultureInfo.InvariantCulture, $"- {topic.Key} ({topic.Count()})");
                if (known.Count > 0)
                {
                    builder.Append(": ").AppendJoin("; ", known.Select(Title));
                }

                builder.Append('\n');
            }
        }

        if (skillEntries.Count > 0)
        {
            builder.Append("\n## Skills (full text)\n");
            foreach (var skill in skillEntries)
            {
                if (this.skills!.ReadSkillContent(skill.Name) is { } content)
                {
                    builder.Append("### ").Append(skill.Name).Append('\n').Append(content.Trim()).Append("\n\n");
                }
            }
        }

        if (level == SystemPromptExtras.IndexSkillsAndTopics && topics.Count > 0)
        {
            builder.Append("\n## Memory detail\n");
            var budget = (long)detailTokens * CharsPerToken;
            long used = 0;
            foreach (var memory in topics.SelectMany(t => t).Where(m => m.UpdatedAt < asOf))
            {
                var line = "- " + Title(memory) + ": " + memory.Content.ReplaceLineEndings(" ") + "\n";
                if (used + line.Length > budget)
                {
                    break;
                }

                builder.Append(line);
                used += line.Length;
            }
        }

        return new ReplayKnowledge(Cut(builder.ToString().Trim(), (long)maxTokens * CharsPerToken), laterTouched);
    }

    /// <summary><paramref name="text"/> cut to at most <paramref name="maxChars"/>, at the last line end that fits.</summary>
    internal static string Cut(string text, long maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var limit = (int)Math.Max(0, maxChars);
        var cut = limit == 0 ? -1 : text.LastIndexOf('\n', limit - 1);
        return cut > 0 ? text[..cut] : text[..limit];
    }

    private static string Topic(MemoryItem memory) => memory.Tags.Count > 0 && !string.IsNullOrWhiteSpace(memory.Tags[0]) ? memory.Tags[0].Trim() : "other";

    private static string Title(MemoryItem memory) =>
        !string.IsNullOrWhiteSpace(memory.Title) ? memory.Title.Trim()
        : memory.Content.Length <= 60 ? memory.Content.ReplaceLineEndings(" ") : memory.Content[..60].ReplaceLineEndings(" ") + "…";

    private async Task<List<MemoryItem>> MemoriesAsync(DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        var items = new List<MemoryItem>();
        if (this.memories is null)
        {
            return items;
        }

        for (var offset = 0; ; offset += PageSize)
        {
            var page = await this.memories.ListAsync(PageSize, offset, cancellationToken).ConfigureAwait(false);
            items.AddRange(page.Items.Where(m => m.CreatedAt < asOf));
            if (page.Items.Count == 0 || offset + page.Items.Count >= page.TotalCount)
            {
                return items;
            }
        }
    }
}
