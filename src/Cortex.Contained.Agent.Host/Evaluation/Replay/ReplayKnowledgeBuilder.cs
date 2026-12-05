using System.Globalization;
using System.Text;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// The "large system prompt" additions of S1/S2 (a deliberate stress test, spec "Research constraints"): a memory
/// topic index (first tag → titles), the full text of every skill and, for S2, memory content of the largest topics
/// up to a budget. Built from memories last updated before the session started, so the bytes are stable within a
/// session (cache-friendly) and nothing later leaks. Capped at <c>maxTokens</c>, cut at a line end.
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

    public async Task<string> BuildAsync(SystemPromptExtras level, DateTimeOffset asOf, int detailTokens, int maxTokens, CancellationToken cancellationToken)
    {
        if (level == SystemPromptExtras.None)
        {
            return string.Empty;
        }

        var items = await this.MemoriesAsync(asOf, cancellationToken).ConfigureAwait(false);
        var skillEntries = this.skills?.GetSkillsSummary() ?? [];
        if (items.Count == 0 && skillEntries.Count == 0)
        {
            return string.Empty;
        }

        var topics = items.GroupBy(Topic, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();
        if (topics.Count > 0)
        {
            builder.Append(CultureInfo.InvariantCulture, $"## Memory topic index\nWhat your long-term memory holds, by topic, as of {asOf:yyyy-MM-dd}. Search memory before stating a detail.\n");
            foreach (var topic in topics)
            {
                builder.Append(CultureInfo.InvariantCulture, $"- {topic.Key} ({topic.Count()}): ").AppendJoin("; ", topic.Select(Title)).Append('\n');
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
            foreach (var memory in topics.SelectMany(t => t))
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

        return Cut(builder.ToString().Trim(), (long)maxTokens * CharsPerToken);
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
            items.AddRange(page.Items.Where(m => m.UpdatedAt < asOf));
            if (page.Items.Count == 0 || offset + page.Items.Count >= page.TotalCount)
            {
                return items;
            }
        }
    }
}
