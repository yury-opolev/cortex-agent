using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Who produced a piece of evidence.</summary>
public enum RefOrigin
{
    /// <summary>A message the owner wrote.</summary>
    Owner,

    /// <summary>A message the assistant wrote (not owner-authored: counts as non-owner).</summary>
    Agent,

    /// <summary>A system event (reply outcome, notification, invalidation) or an internal tool result.</summary>
    System,

    /// <summary>Content from outside (MCP, files, commands, other senders).</summary>
    External,

    /// <summary>Unresolvable (deleted or malformed): treated as external.</summary>
    Unknown,
}

/// <summary>Why a proposal is high risk (each true factor forces owner approval).</summary>
/// <param name="Skill">The target is a skill.</param>
/// <param name="Edit">An op replaces or removes a line.</param>
/// <param name="Modal">A new line uses absolute wording.</param>
/// <param name="Fundamental">An op is under a fundamental heading.</param>
/// <param name="External">No owner message is cited, some evidence is not owner or system, or the lessons came from mixed content.</param>
public sealed record ProposalRiskFactors(bool Skill, bool Edit, bool Modal, bool Fundamental, bool External);

/// <summary>Risk levels.</summary>
public static class ProposalRiskLevels
{
    /// <summary>May be auto-applied when the owner enabled it.</summary>
    public const string Low = "low";

    /// <summary>Always waits for the owner.</summary>
    public const string High = "high";
}

/// <summary>The classifier's result.</summary>
/// <param name="Level">A <see cref="ProposalRiskLevels"/> value.</param>
/// <param name="Factors">The factors behind the level.</param>
public sealed record ProposalRisk(string Level, ProposalRiskFactors Factors)
{
    /// <summary>True for <see cref="ProposalRiskLevels.High"/>.</summary>
    public bool IsHigh => string.Equals(this.Level, ProposalRiskLevels.High, StringComparison.Ordinal);
}

/// <summary>
/// Deterministic proposal risk (spec §2.7): high when the target is a skill, any op replaces or removes, any new line
/// uses an absolute modal (<c>MUST|NEVER|ALWAYS|DO NOT|ONLY</c> in capitals, or starts with "Never"/"Always"), any op
/// is under a fundamental heading, or the evidence does not include an owner message, includes anything not owner/system, or the lessons were extracted from a chunk with non-owner content; otherwise low.
/// </summary>
public static partial class ProposalRiskClassifier
{
    /// <summary>Classifies ops on <paramref name="fileText"/> for <paramref name="target"/>.</summary>
    public static ProposalRisk Classify(string target, string fileText, IReadOnlyList<LineOp> ops, IReadOnlyCollection<RefOrigin> origins, IReadOnlyList<string> fundamentalHeadings, bool lessonsExternal = false)
    {
        ArgumentNullException.ThrowIfNull(ops);
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(fundamentalHeadings);
        var lines = RuleText.SplitLines(fileText);
        var factors = new ProposalRiskFactors(
            Skill: RuleTargets.TryGetSkill(target, out _),
            Edit: ops.Any(op => op.Op is LineOpKinds.Replace or LineOpKinds.Remove),
            Modal: ops.Any(op => IsModal(op.NewText)),
            Fundamental: ops.Any(op => HeadingOf(op, lines) is { } heading && fundamentalHeadings.Contains(heading, StringComparer.OrdinalIgnoreCase)),
            External: lessonsExternal || !origins.Contains(RefOrigin.Owner) || origins.Any(origin => origin is not (RefOrigin.Owner or RefOrigin.System)));
        var high = factors.Skill || factors.Edit || factors.Modal || factors.Fundamental || factors.External;
        return new ProposalRisk(high ? ProposalRiskLevels.High : ProposalRiskLevels.Low, factors);
    }

    /// <summary>True for absolute wording (see the class remarks).</summary>
    internal static bool IsModal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (ModalWord().IsMatch(text))
        {
            return true;
        }

        var stripped = BulletPrefix().Replace(text, string.Empty, 1);
        return stripped.StartsWith("Never", StringComparison.Ordinal) || stripped.StartsWith("Always", StringComparison.Ordinal);
    }

    private static string? HeadingOf(LineOp op, IReadOnlyList<string> lines) =>
        string.Equals(op.Op, LineOpKinds.Add, StringComparison.Ordinal)
            ? (op.AfterHeading is null ? null : RuleText.HeadingName(op.AfterHeading))
            : (op.Line is { } line ? RuleText.HeadingAbove(lines, line - 1) : null);

    [GeneratedRegex(@"\b(?:MUST|NEVER|ALWAYS|DO NOT|ONLY)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ModalWord();

    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)])\s*", RegexOptions.CultureInvariant)]
    private static partial Regex BulletPrefix();
}
