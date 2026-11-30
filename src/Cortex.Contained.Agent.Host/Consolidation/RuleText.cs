using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Kinds of <see cref="LineOp"/>.</summary>
public static class LineOpKinds
{
    /// <summary>Add one line at the end of an existing section.</summary>
    public const string Add = "add";

    /// <summary>Replace one existing line (precondition: its current text).</summary>
    public const string Replace = "replace";

    /// <summary>Remove one existing line (precondition: its current text).</summary>
    public const string Remove = "remove";
}

/// <summary>One line-level edit of a self-notes or skill file (never a whole-file write).</summary>
/// <param name="Op">A <see cref="LineOpKinds"/> value.</param>
public sealed record LineOp(string Op)
{
    /// <summary>1-based line number for replace/remove.</summary>
    public int? Line { get; init; }

    /// <summary>Existing heading (without <c>#</c>) for add.</summary>
    public string? AfterHeading { get; init; }

    /// <summary>The current text of <see cref="Line"/> (precondition).</summary>
    public string? OldText { get; init; }

    /// <summary>The new single line for add/replace.</summary>
    public string? NewText { get; init; }
}

/// <summary>Targets of a proposal: the self-notes file or an existing skill.</summary>
public static class RuleTargets
{
    /// <summary>The self-notes file.</summary>
    public const string SelfNotes = "self-notes";

    /// <summary>Prefix of a skill target (<c>skill:&lt;dir name&gt;</c>).</summary>
    public const string SkillPrefix = "skill:";

    /// <summary>The target of skill <paramref name="name"/>.</summary>
    public static string Skill(string name) => SkillPrefix + name;

    /// <summary>True when <paramref name="target"/> is a skill target; <paramref name="name"/> is its directory name.</summary>
    public static bool TryGetSkill(string? target, out string name)
    {
        if (target is not null && target.StartsWith(SkillPrefix, StringComparison.Ordinal) && target.Length > SkillPrefix.Length)
        {
            name = target[SkillPrefix.Length..];
            return true;
        }

        name = string.Empty;
        return false;
    }
}

/// <summary>Pure helpers over markdown rule files: lines, headings, normalisation, hashes and similarity.</summary>
public static partial class RuleText
{
    /// <summary>The lines of <paramref name="text"/> (CRLF and LF both split; no trimming).</summary>
    public static IReadOnlyList<string> SplitLines(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }

    /// <summary><paramref name="text"/> with right-aligned 1-based line numbers (<c>"   1| …"</c>), as shown to the curator.</summary>
    public static string Numbered(string text)
    {
        var lines = SplitLines(text);
        var builder = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            builder.Append(CultureInfo.InvariantCulture, $"{i + 1,4}| ").Append(lines[i]).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>True for a markdown heading line.</summary>
    public static bool IsHeading(string line) => line.TrimStart().StartsWith('#');

    /// <summary>The heading text without <c>#</c> and spaces.</summary>
    public static string HeadingName(string line) => line.Trim().TrimStart('#').Trim();

    /// <summary>Index of the heading named <paramref name="heading"/> (case-insensitive, with or without <c>#</c>), or null.</summary>
    public static int? FindHeading(IReadOnlyList<string> lines, string heading)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(heading);
        var wanted = HeadingName(heading);
        for (var i = 0; i < lines.Count; i++)
        {
            if (IsHeading(lines[i]) && string.Equals(HeadingName(lines[i]), wanted, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>The name of the nearest heading at or above line index <paramref name="index"/>, or null.</summary>
    public static string? HeadingAbove(IReadOnlyList<string> lines, int index)
    {
        ArgumentNullException.ThrowIfNull(lines);
        for (var i = Math.Min(index, lines.Count - 1); i >= 0; i--)
        {
            if (IsHeading(lines[i]))
            {
                return HeadingName(lines[i]);
            }
        }

        return null;
    }

    /// <summary>Where an added line goes: after the last non-blank line of the section that starts at <paramref name="headingIndex"/>.</summary>
    public static int SectionInsertIndex(IReadOnlyList<string> lines, int headingIndex)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var last = headingIndex;
        for (var i = headingIndex + 1; i < lines.Count && !IsHeading(lines[i]); i++)
        {
            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                last = i;
            }
        }

        return last + 1;
    }

    /// <summary>Trimmed, whitespace collapsed, lower case.</summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return WhiteSpace().Replace(text.Trim(), " ").ToLowerInvariant();
    }

    /// <summary>SHA-256 hex of <see cref="Normalize"/>(<paramref name="text"/>).</summary>
    public static string Hash(string text) => EventHashing.Sha256Hex(Normalize(text));

    /// <summary>The rejection-memory hash of one op (removals are hashed apart from additions of the same text).</summary>
    public static string OpHash(LineOp op)
    {
        ArgumentNullException.ThrowIfNull(op);
        return string.Equals(op.Op, LineOpKinds.Remove, StringComparison.Ordinal)
            ? Hash("remove: " + (op.OldText ?? string.Empty))
            : Hash(op.NewText ?? string.Empty);
    }

    /// <summary>Jaccard similarity of the lower-case word sets (letters and digits) of two lines.</summary>
    public static double Jaccard(string a, string b)
    {
        var left = Tokens(a);
        var right = Tokens(b);
        if (left.Count == 0 && right.Count == 0)
        {
            return 1;
        }

        var shared = left.Count(right.Contains);
        var union = left.Count + right.Count - shared;
        return union == 0 ? 0 : (double)shared / union;
    }

    private static HashSet<string> Tokens(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
