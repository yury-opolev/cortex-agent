namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// Applies validated <see cref="LineOp"/>s to a file text. Line numbers and headings refer to the text as given (ops do
/// not shift each other). Callers validate first (<see cref="ProposalValidator"/>); invalid ops throw.
/// </summary>
public static class LineOpApplier
{
    /// <summary>The text after <paramref name="ops"/>, lines joined with <c>\n</c>.</summary>
    public static string Apply(string text, IReadOnlyList<LineOp> ops)
    {
        ArgumentNullException.ThrowIfNull(ops);
        var lines = RuleText.SplitLines(text);
        var replaced = new Dictionary<int, string>();
        var removed = new HashSet<int>();
        var inserts = new Dictionary<int, List<string>>();
        foreach (var op in ops)
        {
            switch (op.Op)
            {
                case LineOpKinds.Replace:
                    replaced[op.Line!.Value - 1] = op.NewText!;
                    break;
                case LineOpKinds.Remove:
                    removed.Add(op.Line!.Value - 1);
                    break;
                case LineOpKinds.Add:
                    {
                        var heading = RuleText.FindHeading(lines, op.AfterHeading!)
                            ?? throw new InvalidOperationException("An add op names a heading that does not exist; validate ops first.");
                        var at = RuleText.SectionInsertIndex(lines, heading);
                        if (!inserts.TryGetValue(at, out var added))
                        {
                            added = [];
                            inserts[at] = added;
                        }

                        added.Add(op.NewText!);
                        break;
                    }

                default:
                    throw new InvalidOperationException("Unknown line op; validate ops first.");
            }
        }

        var output = new List<string>(lines.Count + ops.Count);
        for (var i = 0; i <= lines.Count; i++)
        {
            if (inserts.TryGetValue(i, out var added))
            {
                output.AddRange(added);
            }

            if (i == lines.Count || removed.Contains(i))
            {
                continue;
            }

            output.Add(replaced.TryGetValue(i, out var replacement) ? replacement : lines[i]);
        }

        return string.Join('\n', output);
    }
}
