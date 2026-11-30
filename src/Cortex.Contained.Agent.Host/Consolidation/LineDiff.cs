namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Kinds of <see cref="DiffLine"/>.</summary>
public static class DiffLineKinds
{
    /// <summary>Unchanged line shown for context.</summary>
    public const string Context = "context";

    /// <summary>New line.</summary>
    public const string Added = "added";

    /// <summary>Removed (or replaced) line.</summary>
    public const string Removed = "removed";

    /// <summary>Unchanged lines left out.</summary>
    public const string Gap = "gap";
}

/// <summary>One line of a unified diff.</summary>
/// <param name="Kind">A <see cref="DiffLineKinds"/> value.</param>
/// <param name="OldLine">1-based line in the current file (context/removed).</param>
/// <param name="NewLine">1-based line in the result (context/added).</param>
/// <param name="Text">Line text (plain text; the UI renders it with <c>x-text</c>).</param>
public sealed record DiffLine(string Kind, int? OldLine, int? NewLine, string Text);

/// <summary>
/// The unified diff of line ops over a file (spec §6), computed agent-side where the file lives. Ops are line-level, so
/// no LCS is needed: removed/replaced/added lines are marked directly, 2 lines of context are kept around changes and
/// everything else collapses into gaps. Call only when <see cref="ProposalValidator.PreconditionsHold"/> is true.
/// </summary>
public static class LineDiff
{
    /// <summary>Context lines kept on each side of a change.</summary>
    public const int ContextLines = 2;

    /// <summary>The diff of applying <paramref name="ops"/> to <paramref name="fileText"/>.</summary>
    public static IReadOnlyList<DiffLine> ForOps(string fileText, IReadOnlyList<LineOp> ops)
    {
        ArgumentNullException.ThrowIfNull(ops);
        var lines = RuleText.SplitLines(fileText);
        var replaced = ops.Where(o => string.Equals(o.Op, LineOpKinds.Replace, StringComparison.Ordinal))
            .ToDictionary(o => o.Line!.Value - 1, o => o.NewText!);
        var removed = ops.Where(o => string.Equals(o.Op, LineOpKinds.Remove, StringComparison.Ordinal))
            .Select(o => o.Line!.Value - 1)
            .ToHashSet();
        var inserts = new Dictionary<int, List<string>>();
        foreach (var op in ops.Where(o => string.Equals(o.Op, LineOpKinds.Add, StringComparison.Ordinal)))
        {
            if (RuleText.FindHeading(lines, op.AfterHeading!) is not { } heading)
            {
                continue;
            }

            var at = RuleText.SectionInsertIndex(lines, heading);
            if (!inserts.TryGetValue(at, out var texts))
            {
                texts = [];
                inserts[at] = texts;
            }

            texts.Add(op.NewText!);
        }

        var full = new List<DiffLine>();
        var newLine = 1;
        for (var i = 0; i <= lines.Count; i++)
        {
            if (inserts.TryGetValue(i, out var added))
            {
                foreach (var text in added)
                {
                    full.Add(new DiffLine(DiffLineKinds.Added, null, newLine++, text));
                }
            }

            if (i == lines.Count)
            {
                break;
            }

            if (removed.Contains(i))
            {
                full.Add(new DiffLine(DiffLineKinds.Removed, i + 1, null, lines[i]));
            }
            else if (replaced.TryGetValue(i, out var replacement))
            {
                full.Add(new DiffLine(DiffLineKinds.Removed, i + 1, null, lines[i]));
                full.Add(new DiffLine(DiffLineKinds.Added, null, newLine++, replacement));
            }
            else
            {
                full.Add(new DiffLine(DiffLineKinds.Context, i + 1, newLine++, lines[i]));
            }
        }

        var keep = new bool[full.Count];
        for (var i = 0; i < full.Count; i++)
        {
            if (full[i].Kind == DiffLineKinds.Context)
            {
                continue;
            }

            for (var j = Math.Max(0, i - ContextLines); j <= Math.Min(full.Count - 1, i + ContextLines); j++)
            {
                keep[j] = true;
            }
        }

        var result = new List<DiffLine>();
        for (var i = 0; i < full.Count; i++)
        {
            if (keep[i])
            {
                result.Add(full[i]);
            }
            else if (result.Count == 0 || result[^1].Kind != DiffLineKinds.Gap)
            {
                result.Add(new DiffLine(DiffLineKinds.Gap, null, null, "…"));
            }
        }

        return result;
    }
}
