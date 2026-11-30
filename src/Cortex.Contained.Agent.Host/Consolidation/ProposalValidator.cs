using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Why a curated op was dropped (metric tag <c>rule</c>, step counter <c>dropped_&lt;rule&gt;</c>).</summary>
public static class ProposalDropRules
{
    /// <summary>Missing or contradictory fields, unknown op.</summary>
    public const string Shape = "shape";

    /// <summary>Replace/remove whose <c>oldText</c> is not the current line.</summary>
    public const string Precondition = "precondition";

    /// <summary>The new text contains a line break.</summary>
    public const string MultiLine = "multi_line";

    /// <summary>The new text is longer than the limit.</summary>
    public const string TooLong = "too_long";

    /// <summary>The new text is a near-duplicate (Jaccard ≥ 0.8) of an existing or already accepted line.</summary>
    public const string Duplicate = "duplicate";

    /// <summary>The owner rejected the same change in the last 90 days.</summary>
    public const string Rejected = "rejected";

    /// <summary>A second op on a line that another op already touches.</summary>
    public const string SameLine = "same_line";

    /// <summary>Add under a heading that does not exist.</summary>
    public const string HeadingMissing = "heading_missing";

    /// <summary>The file would exceed its size limit.</summary>
    public const string Size = "size";

    /// <summary>More ops than allowed tonight.</summary>
    public const string OpCap = "op_cap";
}

/// <summary>An op the validator dropped.</summary>
/// <param name="Op">The dropped op.</param>
/// <param name="Rule">A <see cref="ProposalDropRules"/> value.</param>
public sealed record DroppedOp(LineOp Op, string Rule);

/// <summary>Validator output.</summary>
/// <param name="Accepted">Accepted ops, in order.</param>
/// <param name="Dropped">Dropped ops with their rule.</param>
public sealed record ProposalValidation(IReadOnlyList<LineOp> Accepted, IReadOnlyList<DroppedOp> Dropped);

/// <summary>Validator limits.</summary>
/// <param name="MaxOps">Ops allowed (the night's remaining op budget).</param>
/// <param name="MaxTextChars">Longest added/replacement line.</param>
/// <param name="MaxFileChars">Longest resulting file.</param>
/// <param name="DuplicateJaccard">Similarity at which a new line counts as a duplicate.</param>
public sealed record ProposalLimits(int MaxOps, int MaxTextChars, int MaxFileChars, double DuplicateJaccard)
{
    /// <summary>300-character lines, the self-notes size limit, Jaccard 0.8.</summary>
    public static ProposalLimits Default(int maxOps) => new(maxOps, 300, SelfNotesStore.MaxCharacters, 0.8);
}

/// <summary>
/// The code merge of curated ops (spec §2.7): op shape; <c>oldText</c> equals the current line (precondition); one line
/// of at most 300 characters; no near-duplicate; not rejected in the last 90 days; one op per line; the result within
/// the file size limit (last ops dropped first). Never a whole-file write.
/// </summary>
public static class ProposalValidator
{
    /// <summary>Accepted ops (in order) and dropped ops with their rule.</summary>
    public static ProposalValidation Validate(string fileText, IReadOnlyList<LineOp> ops, ProposalLimits limits, IReadOnlySet<string> rejectedHashes)
    {
        ArgumentNullException.ThrowIfNull(fileText);
        ArgumentNullException.ThrowIfNull(ops);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(rejectedHashes);

        var lines = RuleText.SplitLines(fileText);
        var accepted = new List<LineOp>();
        var dropped = new List<DroppedOp>();
        var touched = new HashSet<int>();
        var addedTexts = new List<string>();
        foreach (var op in ops)
        {
            var rule = accepted.Count >= limits.MaxOps ? ProposalDropRules.OpCap : Check(op, lines, limits, rejectedHashes, touched, addedTexts);
            if (rule is not null)
            {
                dropped.Add(new DroppedOp(op, rule));
                continue;
            }

            accepted.Add(op);
            if (op.Line is { } line)
            {
                touched.Add(line);
            }

            if (op.NewText is { } text)
            {
                addedTexts.Add(text);
            }
        }

        while (accepted.Count > 0 && LineOpApplier.Apply(fileText, accepted).Length > limits.MaxFileChars)
        {
            var last = accepted[^1];
            accepted.RemoveAt(accepted.Count - 1);
            dropped.Add(new DroppedOp(last, ProposalDropRules.Size));
        }

        return new ProposalValidation(accepted, dropped);
    }

    /// <summary>True when every op still applies to <paramref name="fileText"/> (lines unchanged, headings present).</summary>
    public static bool PreconditionsHold(string fileText, IReadOnlyList<LineOp> ops)
    {
        ArgumentNullException.ThrowIfNull(fileText);
        ArgumentNullException.ThrowIfNull(ops);
        var lines = RuleText.SplitLines(fileText);
        return ops.All(op => op.Op switch
        {
            LineOpKinds.Add => op.AfterHeading is not null && RuleText.FindHeading(lines, op.AfterHeading) is not null,
            LineOpKinds.Replace or LineOpKinds.Remove => LineMatches(lines, op.Line, op.OldText),
            _ => false,
        });
    }

    private static string? Check(LineOp op, IReadOnlyList<string> lines, ProposalLimits limits, IReadOnlySet<string> rejectedHashes, HashSet<int> touched, List<string> addedTexts)
    {
        if (!ShapeIsValid(op))
        {
            return ProposalDropRules.Shape;
        }

        if (op.NewText is { } text)
        {
            if (text.Contains('\n') || text.Contains('\r'))
            {
                return ProposalDropRules.MultiLine;
            }

            if (text.Length > limits.MaxTextChars)
            {
                return ProposalDropRules.TooLong;
            }
        }

        if (string.Equals(op.Op, LineOpKinds.Add, StringComparison.Ordinal))
        {
            if (RuleText.FindHeading(lines, op.AfterHeading!) is null)
            {
                return ProposalDropRules.HeadingMissing;
            }
        }
        else
        {
            if (!LineMatches(lines, op.Line, op.OldText))
            {
                return ProposalDropRules.Precondition;
            }

            if (touched.Contains(op.Line!.Value))
            {
                return ProposalDropRules.SameLine;
            }
        }

        if (op.NewText is { } newText && IsDuplicate(newText, lines, op.Line, addedTexts, limits.DuplicateJaccard))
        {
            return ProposalDropRules.Duplicate;
        }

        return rejectedHashes.Contains(RuleText.OpHash(op)) ? ProposalDropRules.Rejected : null;
    }

    private static bool ShapeIsValid(LineOp op) => op.Op switch
    {
        LineOpKinds.Add => !string.IsNullOrWhiteSpace(op.AfterHeading) && !string.IsNullOrWhiteSpace(op.NewText) && op.Line is null,
        LineOpKinds.Replace => op.Line is not null && op.OldText is not null && !string.IsNullOrWhiteSpace(op.NewText),
        LineOpKinds.Remove => op.Line is not null && op.OldText is not null && op.NewText is null,
        _ => false,
    };

    private static bool LineMatches(IReadOnlyList<string> lines, int? line, string? oldText) =>
        line is { } number
        && number >= 1
        && number <= lines.Count
        && oldText is not null
        && string.Equals(lines[number - 1].TrimEnd(), oldText.TrimEnd(), StringComparison.Ordinal);

    private static bool IsDuplicate(string text, IReadOnlyList<string> lines, int? replacedLine, List<string> addedTexts, double threshold)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (replacedLine == i + 1 || string.IsNullOrWhiteSpace(lines[i]) || RuleText.IsHeading(lines[i]))
            {
                continue;
            }

            if (RuleText.Jaccard(text, lines[i]) >= threshold)
            {
                return true;
            }
        }

        return addedTexts.Exists(added => RuleText.Jaccard(text, added) >= threshold);
    }
}
