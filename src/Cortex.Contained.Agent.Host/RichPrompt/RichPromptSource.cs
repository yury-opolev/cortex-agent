using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>Where the rich system prompt reads memories and skills from.</summary>
public interface IRichPromptSource
{
    /// <summary>Every non-quarantined memory's topic and title, in the memory listing's order (most recently updated first).</summary>
    Task<IReadOnlyList<RichPromptMemory>> ListMemoriesAsync(CancellationToken cancellationToken);

    /// <summary>Every readable skill with its full text, by name.</summary>
    IReadOnlyList<RichPromptSkill> ListSkills();
}

/// <summary>
/// <see cref="IRichPromptSource"/> over the memory management listing (read-only; the replay read the same listing) and
/// the skill registry. Quarantined memories are left out (D10 of the history locator), like the memory index's titles.
/// </summary>
public sealed class RichPromptSource : IRichPromptSource
{
    /// <summary>Memories per listing page (the replay's page size).</summary>
    internal const int PageSize = 200;

    private readonly IMemoryManagementService management;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined;
    private readonly SkillRegistry? skills;

    /// <summary>Creates the source.</summary>
    public RichPromptSource(IMemoryManagementService management, Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined, SkillRegistry? skills)
    {
        this.management = management;
        this.quarantined = quarantined;
        this.skills = skills;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RichPromptMemory>> ListMemoriesAsync(CancellationToken cancellationToken)
    {
        var hidden = await this.quarantined(cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var memories = new List<RichPromptMemory>();
        var offset = 0;
        while (true)
        {
            var page = await this.management.ListAsync(PageSize, offset, cancellationToken).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }

            foreach (var item in page.Items)
            {
                // A memory moved by a concurrent update can show up on two pages: keep its first appearance.
                if (!hidden.Contains(item.MemoryId) && seen.Add(item.MemoryId))
                {
                    memories.Add(new RichPromptMemory(RichPromptText.Topic(item.Tags), RichPromptText.Title(item.Title, item.Content)));
                }
            }

            offset += page.Items.Count;
            if (offset >= page.TotalCount)
            {
                break;
            }
        }

        return memories;
    }

    /// <summary>Every skill by folder: the full text of those last written in a private chat (or baseline), only the name of the rest; by name.</summary>
    public IReadOnlyList<RichPromptSkill> ListSkills() =>
        this.skills is null
            ? []
            : [.. this.skills.ReadSkillDocuments().Select(d => new RichPromptSkill(d.Name, d.Trusted ? d.Content : string.Empty, d.Trusted))];
}
