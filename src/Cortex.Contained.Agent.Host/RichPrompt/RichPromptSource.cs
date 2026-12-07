using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>Where the rich system prompt reads memories and skills from.</summary>
public interface IRichPromptSource
{
    /// <summary>Every non-quarantined memory's topic and title, in the memory listing's order (most recently updated first).</summary>
    Task<IReadOnlyList<RichPromptMemory>> ListMemoriesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Every readable skill, by name: the full text of those that may enter the prompt, only the name (and why) of the rest.
    /// With <paramref name="vetPending"/>, skills whose safety check is pending (failed earlier, or their text changed since
    /// it) are checked again now, concurrently; a failed check leaves them pending.
    /// </summary>
    Task<IReadOnlyList<RichPromptSkill>> ListSkillsAsync(bool vetPending, CancellationToken cancellationToken);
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
    private readonly ISkillVetter? vetter;
    private readonly TimeProvider time;

    /// <summary>Creates the source; <paramref name="vetter"/> (optional) re-checks pending skills.</summary>
    public RichPromptSource(
        IMemoryManagementService management,
        Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined,
        SkillRegistry? skills,
        ISkillVetter? vetter = null,
        TimeProvider? time = null)
    {
        this.management = management;
        this.quarantined = quarantined;
        this.skills = skills;
        this.vetter = vetter;
        this.time = time ?? TimeProvider.System;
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

    /// <inheritdoc />
    public async Task<IReadOnlyList<RichPromptSkill>> ListSkillsAsync(bool vetPending, CancellationToken cancellationToken)
    {
        if (this.skills is null)
        {
            return [];
        }

        var documents = this.skills.ReadSkillDocuments();
        var trusts = await Task.WhenAll(documents.Select(document => this.TrustAsync(document, vetPending, cancellationToken))).ConfigureAwait(false);
        return [.. documents.Select((document, i) => new RichPromptSkill(document.Name, trusts[i] == SkillTrust.Included ? document.Content : string.Empty, trusts[i]))];
    }

    private async Task<SkillTrust> TrustAsync(SkillDocument document, bool vetPending, CancellationToken cancellationToken) =>
        document.Trust == SkillTrust.Pending && vetPending && this.vetter is not null
            ? await SkillProvenance.VetAndRecordAsync(document.DirectoryPath, document.Content, this.vetter, this.time, cancellationToken).ConfigureAwait(false)
            : document.Trust;
}
