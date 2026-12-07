using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Tools;

/// <summary>
/// Hooks of the file tools into the skills folder. Skills may be written from any channel, but they reach the private
/// system prompt in full (rich system prompt), so every write under a skill folder records its origin
/// (<see cref="SkillProvenance"/>) and a write from outside the private chats is sent to the safety check
/// (<see cref="ISkillVetter"/>) right after it; the record is pending until then and stays pending when the check fails.
/// The record itself (<c>.origin</c>) cannot be written, edited or deleted through the tools. Paths are compared
/// resolved, so <c>./skills</c>, <c>skills/../skills</c> and a leading slash are caught. Shell commands
/// (<c>run_command</c>) are not parsed and stay out of scope (guild-tools follow-up).
/// </summary>
internal sealed class SkillWriteGuard
{
    private readonly string skillsRoot;
    private readonly Func<string?, bool> isPrivateChannel;
    private readonly ISkillVetter? vetter;
    private readonly TimeProvider time;

    public SkillWriteGuard(string skillsRoot, Func<string?, bool> isPrivateChannel, ISkillVetter? vetter = null, TimeProvider? time = null)
    {
        this.skillsRoot = Path.GetFullPath(skillsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        this.isPrivateChannel = isPrivateChannel;
        this.vetter = vetter;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>A refusal message when <paramref name="resolvedPath"/> is, or lies inside, a provenance record under the skills folder; else null.</summary>
    public string? Refuse(string resolvedPath) =>
        this.RelativeSegments(resolvedPath).Any(segment => string.Equals(segment, SkillProvenance.FileName, StringComparison.OrdinalIgnoreCase))
            ? $"Refused: {SkillProvenance.FileName} is maintained by the system."
            : null;

    /// <summary>
    /// Records the origin of a write under an existing skill folder (no-op elsewhere). A private write is private, except that
    /// a private <paramref name="isEdit"/> of a skill from another origin leaves it there (the rest of its text is not the
    /// owner's); anything else is recorded as pending and vetted now.
    /// </summary>
    public async Task RecordAsync(string resolvedPath, string? channelId, bool isEdit, CancellationToken cancellationToken)
    {
        if (this.SkillDirectory(resolvedPath) is not { } directory || !Directory.Exists(directory))
        {
            return;
        }

        var skillFile = Path.Combine(directory, "SKILL.md");
        var content = File.Exists(skillFile) ? File.ReadAllText(skillFile) : null;
        var sha = content is null ? null : SkillProvenance.Sha256(content);
        var existing = SkillProvenance.Read(directory);
        if (this.isPrivateChannel(channelId) && !(isEdit && existing is not null && !string.Equals(existing.Origin, SkillProvenance.PrivateOrigin, StringComparison.Ordinal)))
        {
            SkillProvenance.WritePrivate(directory, sha);
            return;
        }

        SkillProvenance.WriteOther(directory, sha, null, this.time.GetUtcNow());
        if (content is not null)
        {
            await SkillProvenance.VetAndRecordAsync(directory, content, this.vetter, this.time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes the record of an otherwise empty skill folder so it can be deleted.</summary>
    public void ForgetIfOnlySidecar(string resolvedDirectory)
    {
        if (this.SkillDirectory(resolvedDirectory) is not { } directory
            || !string.Equals(Path.GetFullPath(resolvedDirectory).TrimEnd(Path.DirectorySeparatorChar), directory, StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(directory))
        {
            return;
        }

        var entries = Directory.GetFileSystemEntries(directory);
        if (entries.Length == 1 && string.Equals(Path.GetFileName(entries[0]), SkillProvenance.FileName, StringComparison.Ordinal))
        {
            File.Delete(entries[0]);
        }
    }

    private string[] RelativeSegments(string resolvedPath)
    {
        var full = Path.GetFullPath(resolvedPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.StartsWith(this.skillsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return full[(this.skillsRoot.Length + 1)..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private string? SkillDirectory(string resolvedPath) =>
        this.RelativeSegments(resolvedPath) is [var first, ..] && first.Length > 0 ? Path.Combine(this.skillsRoot, first) : null;
}
