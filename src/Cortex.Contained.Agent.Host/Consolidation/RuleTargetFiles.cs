using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>The files a proposal may change.</summary>
public interface IRuleTargetFiles
{
    /// <summary>The target's current text, or null when it does not exist or is not allowed.</summary>
    string? Read(string target);

    /// <summary>Replaces the target's text; false when not allowed or the write failed.</summary>
    bool Write(string target, string content);

    /// <summary>Existing skill names (for <c>skill:&lt;name&gt;</c> targets).</summary>
    IReadOnlyList<string> ListSkills();
}

/// <summary><see cref="IRuleTargetFiles"/> over <see cref="SelfNotesStore"/> and <see cref="SkillFileWriter"/>; a skill write invalidates <see cref="SkillRegistry"/>.</summary>
public sealed class RuleTargetFiles : IRuleTargetFiles
{
    private readonly SelfNotesStore selfNotes;
    private readonly SkillFileWriter skills;
    private readonly SkillRegistry registry;

    /// <summary>Creates the target files.</summary>
    public RuleTargetFiles(SelfNotesStore selfNotes, SkillFileWriter skills, SkillRegistry registry)
    {
        this.selfNotes = selfNotes;
        this.skills = skills;
        this.registry = registry;
    }

    /// <inheritdoc />
    public string? Read(string target)
    {
        if (string.Equals(target, RuleTargets.SelfNotes, StringComparison.Ordinal))
        {
            return this.selfNotes.Read();
        }

        return RuleTargets.TryGetSkill(target, out var name) ? this.skills.Read(name) : null;
    }

    /// <inheritdoc />
    public bool Write(string target, string content)
    {
        if (string.Equals(target, RuleTargets.SelfNotes, StringComparison.Ordinal))
        {
            return this.selfNotes.Write(content);
        }

        if (!RuleTargets.TryGetSkill(target, out var name) || !this.skills.Write(name, content))
        {
            return false;
        }

        this.registry.Invalidate();
        return true;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListSkills() => this.skills.ListSkills();
}
