using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>Where the rich system prompt reads memories and skills from.</summary>
public interface IRichPromptSource
{
    /// <summary>Every non-quarantined memory's topic and title, in the memory listing's order (most recently updated first).</summary>
    Task<IReadOnlyList<RichPromptMemory>> ListMemoriesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Every readable skill, by name, at once: the full text of those whose current text the safety check approved, only the
    /// name (and why) of the rest. Skills with no verdict for their current text are vetted by one background pass (never
    /// awaited; at most one at a time, sequential), which invalidates the snapshot when it stored a verdict.
    /// </summary>
    Task<IReadOnlyList<RichPromptSkill>> ListSkillsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IRichPromptSource"/> over the memory management listing (read-only; the replay read the same listing) and
/// the skill registry. Quarantined memories are left out (D10 of the history locator), like the memory index's titles.
/// </summary>
public sealed partial class RichPromptSource : IRichPromptSource
{
    /// <summary>Memories per listing page (the replay's page size).</summary>
    internal const int PageSize = 200;

    private readonly IMemoryManagementService management;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined;
    private readonly SkillRegistry? skills;
    private readonly ISkillVetter? vetter;
    private readonly SkillVerdictStore? verdicts;
    private readonly TimeProvider time;
    private readonly RichPromptGeneration? generation;
    private readonly CancellationToken shutdown;
    private readonly ILogger<RichPromptSource> logger;
    private int running;
    private long emptyPassTicks;

    /// <summary>No new vetting pass starts this long after a pass that stored nothing.</summary>
    internal static readonly TimeSpan EmptyPassCooldown = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Creates the source; without a <paramref name="vetter"/> and <paramref name="verdicts"/> no skill text is included.
    /// <paramref name="generation"/> is invalidated when a vetting pass stored a verdict; <paramref name="shutdown"/> stops a pass.
    /// </summary>
    public RichPromptSource(
        IMemoryManagementService management,
        Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined,
        SkillRegistry? skills,
        ISkillVetter? vetter = null,
        SkillVerdictStore? verdicts = null,
        TimeProvider? time = null,
        RichPromptGeneration? generation = null,
        ILogger<RichPromptSource>? logger = null,
        CancellationToken shutdown = default)
    {
        this.management = management;
        this.quarantined = quarantined;
        this.skills = skills;
        this.vetter = vetter;
        this.verdicts = verdicts;
        this.time = time ?? TimeProvider.System;
        this.generation = generation;
        this.shutdown = shutdown;
        this.logger = logger ?? NullLogger<RichPromptSource>.Instance;
    }

    /// <summary>The latest vetting pass (completed when none runs); for tests.</summary>
    internal Task VettingPass { get; private set; } = Task.CompletedTask;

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
    public Task<IReadOnlyList<RichPromptSkill>> ListSkillsAsync(CancellationToken cancellationToken)
    {
        var listed = new List<RichPromptSkill>();
        var needed = new List<(RichPromptSkill Skill, string Sha)>();
        foreach (var skill in RichPromptText.ReadSkills(this.skills))
        {
            var sha = SkillVerdictStore.Sha256(skill.Content);
            var verdict = this.verdicts?.Get(skill.Name, sha);
            if (verdict is null)
            {
                needed.Add((skill, sha));
            }

            var trust = verdict?.Verdict switch { "approved" => SkillTrust.Included, "rejected" => SkillTrust.Rejected, _ => SkillTrust.Pending };
            listed.Add(new RichPromptSkill(skill.Name, trust == SkillTrust.Included ? skill.Content : string.Empty, trust));
        }

        // Never waited for: a turn must not be delayed by vetting. One pass at a time (and none within the cooldown after a
        // pass that stored nothing, so a failing LLM is not hammered); its results arrive through an invalidation.
        if (needed.Count > 0 && this.vetter is not null && this.verdicts is not null && !this.CoolingDown() && Interlocked.CompareExchange(ref this.running, 1, 0) == 0)
        {
            this.VettingPass = Task.Run(() => this.VetPassAsync(needed), CancellationToken.None);
        }

        return Task.FromResult<IReadOnlyList<RichPromptSkill>>(listed);
    }

    private bool CoolingDown() =>
        Volatile.Read(ref this.emptyPassTicks) is var ticks && ticks != 0 && this.time.GetUtcNow().UtcTicks - ticks < EmptyPassCooldown.Ticks;

    private async Task VetPassAsync(List<(RichPromptSkill Skill, string Sha)> needed)
    {
        var stored = 0;
        try
        {
            foreach (var (skill, sha) in needed)
            {
                if (await this.VetAsync(skill, sha, this.shutdown).ConfigureAwait(false))
                {
                    stored++;
                }
            }

            if (stored > 0)
            {
                this.generation?.Invalidate(RichPromptRefreshReasons.SkillVetted);
            }
            else
            {
                Volatile.Write(ref this.emptyPassTicks, this.time.GetUtcNow().UtcTicks);
            }

            var total = needed.Count;
            this.LogPass(stored, total);
        }
        catch (OperationCanceledException)
        {
            // Shutting down: the skills stay pending for the next start.
        }
        catch (Exception ex)
        {
            var errorType = ex.GetType().Name;
            this.LogPassFailed(errorType);
        }
        finally
        {
            Volatile.Write(ref this.running, 0);
        }
    }

    private async Task<bool> VetAsync(RichPromptSkill skill, string sha, CancellationToken cancellationToken)
    {
        SkillVettingResult result;
        try
        {
            result = await this.vetter!.VetAsync(skill.Name, skill.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        if (result.Status == SkillVettingStatus.Pending)
        {
            return false;
        }

        this.verdicts!.Put(skill.Name, new SkillVerdict(sha, result.Status == SkillVettingStatus.Approved ? "approved" : "rejected", result.Rules, this.time.GetUtcNow()));
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[rich-prompt] skill vetting pass: {Stored} of {Total} skills got a verdict")]
    private partial void LogPass(int stored, int total);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[rich-prompt] skill vetting pass failed: {ErrorType}; the skills stay pending")]
    private partial void LogPassFailed(string errorType);
}
