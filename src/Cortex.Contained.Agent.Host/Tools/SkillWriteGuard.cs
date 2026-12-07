namespace Cortex.Contained.Agent.Host.Tools;

/// <summary>
/// Keeps the skills folder the owner's: a turn on a channel that is not private (guild, unknown, none — subagent and
/// scheduled runs without a private channel included) cannot create, overwrite, edit or delete anything under it, because
/// skills reach the private system prompt in full (rich system prompt). Compared on the RESOLVED path, so <c>./skills</c>,
/// <c>skills/../skills</c> and a leading slash are caught. Private writes record their origin
/// (<see cref="Agent.SkillProvenance"/>). Shell commands (<c>run_command</c>) are not parsed and stay out of scope
/// (guild-tools follow-up); a skill written that way keeps whatever origin record it had.
/// </summary>
internal sealed class SkillWriteGuard
{
    private readonly string skillsRoot;
    private readonly Func<string?, bool> isPrivateChannel;

    public SkillWriteGuard(string skillsRoot, Func<string?, bool> isPrivateChannel)
    {
        this.skillsRoot = Path.GetFullPath(skillsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        this.isPrivateChannel = isPrivateChannel;
    }

    /// <summary>A refusal message when <paramref name="resolvedPath"/> is the skills folder or under it and the turn is not private; else null.</summary>
    public string? Refuse(string resolvedPath, string? channelId) =>
        this.IsUnderSkills(resolvedPath) && !this.isPrivateChannel(channelId)
            ? "Refused: skills can only be changed from your private chats, not from this channel."
            : null;

    /// <summary>Records the origin of a write under an existing skill folder (no-op elsewhere).</summary>
    public void Record(string resolvedPath, string? channelId)
    {
        if (this.SkillDirectory(resolvedPath) is { } directory && Directory.Exists(directory))
        {
            Agent.SkillProvenance.Record(directory, this.isPrivateChannel(channelId));
        }
    }

    /// <summary>Removes the sidecar of an otherwise empty skill folder so it can be deleted.</summary>
    public void ForgetIfOnlySidecar(string resolvedDirectory)
    {
        if (this.SkillDirectory(resolvedDirectory) is not { } directory
            || !string.Equals(Path.GetFullPath(resolvedDirectory).TrimEnd(Path.DirectorySeparatorChar), directory, StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(directory))
        {
            return;
        }

        var entries = Directory.GetFileSystemEntries(directory);
        if (entries.Length == 1 && string.Equals(Path.GetFileName(entries[0]), Agent.SkillProvenance.FileName, StringComparison.Ordinal))
        {
            File.Delete(entries[0]);
        }
    }

    private bool IsUnderSkills(string resolvedPath)
    {
        var full = Path.GetFullPath(resolvedPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(full, this.skillsRoot, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(this.skillsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private string? SkillDirectory(string resolvedPath)
    {
        if (!this.IsUnderSkills(resolvedPath))
        {
            return null;
        }

        var relative = Path.GetFullPath(resolvedPath)[this.skillsRoot.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return first.Length == 0 ? null : Path.Combine(this.skillsRoot, first);
    }
}
