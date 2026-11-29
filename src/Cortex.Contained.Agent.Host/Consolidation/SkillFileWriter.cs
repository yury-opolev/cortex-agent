using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// Reads and rewrites existing <c>&lt;skills&gt;/&lt;name&gt;/SKILL.md</c> files only: the name must be a plain directory
/// name, the resolved path must stay under the skills root, the file must exist, and neither the directory nor the
/// file may be a reparse point (symlink/junction). The skills root itself must not be a link either; this is re-checked on every call, so a root swapped for a link after construction is refused. Writes are atomic (temp file + move).
/// </summary>
public sealed partial class SkillFileWriter
{
    private const string FileName = "SKILL.md";
    private readonly string root;

    /// <summary>Creates the writer over <paramref name="skillsRoot"/>.</summary>
    public SkillFileWriter(string skillsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsRoot);
        this.root = Path.GetFullPath(skillsRoot);
    }

    /// <summary>True for <c>[A-Za-z0-9][A-Za-z0-9._-]{0,63}</c> without <c>..</c>.</summary>
    public static bool IsValidName(string? name) =>
        name is not null && SkillName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    /// <summary>Existing skill directory names, sorted.</summary>
    public IReadOnlyList<string> ListSkills()
    {
        if (!this.RootIsSafe())
        {
            return [];
        }

        return [.. Directory.EnumerateDirectories(this.root)
            .Select(directory => Path.GetFileName(directory))
            .OfType<string>()
            .Where(name => this.Resolve(name) is not null)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>The skill's text, or null.</summary>
    public string? Read(string name)
    {
        var path = this.Resolve(name);
        return path is null ? null : File.ReadAllText(path);
    }

    /// <summary>Replaces an existing skill's text; false when the name or path is invalid or the write failed.</summary>
    public bool Write(string name, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = this.Resolve(name);
        if (path is null)
        {
            return false;
        }

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (IOException)
        {
            File.Delete(temp);
            return false;
        }
    }

    private bool RootIsSafe() =>
        Directory.Exists(this.root) && !IsReparsePoint(this.root) && Directory.ResolveLinkTarget(this.root, returnFinalTarget: true) is null;

    private string? Resolve(string name)
    {
        if (!IsValidName(name) || !this.RootIsSafe())
        {
            return null;
        }

        var directory = Path.GetFullPath(Path.Combine(this.root, name));
        if (!directory.StartsWith(this.root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return null;
        }

        var file = Path.Combine(directory, FileName);
        if (!File.Exists(file) || IsReparsePoint(directory) || IsReparsePoint(file) || File.ResolveLinkTarget(file, returnFinalTarget: true) is not null)
        {
            return null;
        }

        return file;
    }

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillName();
}
