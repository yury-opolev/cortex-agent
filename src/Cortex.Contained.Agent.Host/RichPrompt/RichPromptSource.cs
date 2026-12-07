using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>Where the rich system prompt reads memories and skills from.</summary>
public interface IRichPromptSource
{
    /// <summary>Every non-quarantined memory's topic and title, in the memory listing's order (most recently updated first).</summary>
    Task<IReadOnlyList<RichPromptMemory>> ListMemoriesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Every readable skill, by name: the full text of those whose current text the safety check approved, only the name (and
    /// why) of the rest. With <paramref name="vetPending"/>, a skill with no verdict for its current text is checked now,
    /// one at a time; a failed check leaves it pending.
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
    private readonly SkillVerdictStore? verdicts;
    private readonly TimeProvider time;

    /// <summary>Creates the source; without a <paramref name="vetter"/> and <paramref name="verdicts"/> no skill text is included.</summary>
    public RichPromptSource(
        IMemoryManagementService management,
        Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined,
        SkillRegistry? skills,
        ISkillVetter? vetter = null,
        SkillVerdictStore? verdicts = null,
        TimeProvider? time = null)
    {
        this.management = management;
        this.quarantined = quarantined;
        this.skills = skills;
        this.vetter = vetter;
        this.verdicts = verdicts;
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

        var listed = new List<RichPromptSkill>();
        foreach (var skill in RichPromptText.ReadSkills(this.skills))
        {
            var sha = SkillVerdictStore.Sha256(skill.Content);
            var verdict = this.verdicts?.Get(skill.Name, sha);
            if (verdict is null && vetPending && this.vetter is not null && this.verdicts is not null)
            {
                verdict = await this.VetAsync(skill, sha, cancellationToken).ConfigureAwait(false);
            }

            var trust = verdict?.Verdict switch { "approved" => SkillTrust.Included, "rejected" => SkillTrust.Rejected, _ => SkillTrust.Pending };
            listed.Add(new RichPromptSkill(skill.Name, trust == SkillTrust.Included ? skill.Content : string.Empty, trust));
        }

        return listed;
    }

    private async Task<SkillVerdict?> VetAsync(RichPromptSkill skill, string sha, CancellationToken cancellationToken)
    {
        SkillVettingResult result;
        try
        {
            result = await this.vetter!.VetAsync(skill.Name, skill.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        if (result.Status == SkillVettingStatus.Pending)
        {
            return null;
        }

        var verdict = new SkillVerdict(sha, result.Status == SkillVettingStatus.Approved ? "approved" : "rejected", result.Rules, this.time.GetUtcNow());
        this.verdicts!.Put(skill.Name, verdict);
        return verdict;
    }
}
