using System.Globalization;
using System.Text;
using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>One value as shown to the model.</summary>
/// <param name="Text">The value as written in the delivered text (sanitised, at most 24 characters).</param>
/// <param name="EvidenceId">The matching evidence, when grounded.</param>
public sealed record LabelledValue(string Text, string? EvidenceId);

/// <summary>A <see cref="GroundingResult"/> resolved against the delivered text.</summary>
/// <param name="Result">The stored labels.</param>
/// <param name="TextAvailable">The delivered text is still stored.</param>
/// <param name="TextChanged">The stored text no longer hashes to <see cref="GroundingResult.TextSha"/>.</param>
/// <param name="Grounded">Grounded values with their evidence.</param>
/// <param name="Owner">Owner-stated values.</param>
/// <param name="NotFound">Ungrounded values.</param>
public sealed record ResolvedGrounding(
    GroundingResult Result,
    bool TextAvailable,
    bool TextChanged,
    IReadOnlyList<LabelledValue> Grounded,
    IReadOnlyList<LabelledValue> Owner,
    IReadOnlyList<LabelledValue> NotFound);

/// <summary>
/// Renders grounding labels (spec §6) for delivery reports, the sender's tool result, the state tail and
/// <c>event_get</c>. Value text comes from the delivered message (never from the payload), goes through
/// <see cref="PromptText.Sanitize"/> and is capped. "Not found" always reads as unverified, never as false.
/// </summary>
public static class GroundingRenderer
{
    /// <summary>Static system-prompt note (cache-stable).</summary>
    public const string SystemPromptNote =
        "\n\n## Grounding labels\n"
        + "Delivery reports label each concrete value: grounded (found in that run's data), from the owner, or not found "
        + "(unverified — maybe computed or recalled, not necessarily wrong). Before repeating a not-found value as fact, "
        + "check it with event_get; never retract a grounded value without contradicting evidence.";

    /// <summary>Characters of one shown value.</summary>
    internal const int MaxValueChars = 24;

    /// <summary>Values listed in one line before <c>(+N more)</c>.</summary>
    internal const int MaxListed = 12;

    /// <summary>Resolves <paramref name="result"/> against <paramref name="text"/> (null when the message is gone).</summary>
    public static ResolvedGrounding Resolve(GroundingResult result, string? text)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (text is null)
        {
            return new ResolvedGrounding(result, TextAvailable: false, TextChanged: false, [], [], []);
        }

        if (!string.Equals(GroundingResult.ShaOf(text), result.TextSha, StringComparison.Ordinal))
        {
            return new ResolvedGrounding(result, TextAvailable: true, TextChanged: true, [], [], []);
        }

        var grounded = new List<LabelledValue>();
        var owner = new List<LabelledValue>();
        var notFound = new List<LabelledValue>();
        foreach (var span in result.Spans)
        {
            if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > text.Length)
            {
                continue;
            }

            var value = new LabelledValue(Shorten(text.Substring(span.Start, span.Length)), span.EvidenceId);
            switch (span.Status)
            {
                case GroundingStatus.Grounded:
                    grounded.Add(value);
                    break;
                case GroundingStatus.Owner:
                    owner.Add(value);
                    break;
                case GroundingStatus.Ungrounded:
                    notFound.Add(value);
                    break;
            }
        }

        return new ResolvedGrounding(result, TextAvailable: true, TextChanged: false, grounded, owner, notFound);
    }

    /// <summary>The delivery-report line, or null when there is nothing to say (no values, or no text).</summary>
    public static string? ReportLine(ResolvedGrounding grounding)
    {
        ArgumentNullException.ThrowIfNull(grounding);
        var result = grounding.Result;
        if (!grounding.TextAvailable)
        {
            return null;
        }

        if (grounding.TextChanged)
        {
            return "Grounding: unavailable (text changed).";
        }

        if (result.Checked == 0)
        {
            return result.Partial ? "Grounding: incomplete (that run's data is no longer cached)." : null;
        }

        if (result.Ungrounded == 0 && !result.Partial)
        {
            var source = result.Owner > 0 ? "in that run's data or the owner's request" : "in that run's data";
            return result.Checked == 1
                ? $"Grounding: the one concrete value was found {source}."
                : string.Create(CultureInfo.InvariantCulture, $"Grounding: all {result.Checked} concrete values were found {source}.");
        }

        var parts = new List<string>();
        var budget = MaxListed;
        if (grounding.Grounded.Count > 0)
        {
            parts.Add("grounded: " + List(grounding.Grounded, withEvidence: true, ref budget));
        }

        if (grounding.Owner.Count > 0)
        {
            parts.Add("from the owner's request: " + List(grounding.Owner, withEvidence: false, ref budget));
        }

        if (grounding.NotFound.Count > 0)
        {
            parts.Add("not found in that run's data: " + List(grounding.NotFound, withEvidence: false, ref budget) + " (unverified, not necessarily wrong)");
        }

        var line = new StringBuilder("Grounding (checked by the system against that run's tool results): ");
        line.AppendJoin(" · ", parts);
        var hidden = result.Omitted + Math.Max(0, grounding.Grounded.Count + grounding.Owner.Count + grounding.NotFound.Count - MaxListed);
        if (hidden > 0)
        {
            line.Append(CultureInfo.InvariantCulture, $" (+{hidden} more)");
        }

        if (result.Partial)
        {
            line.Append(" · incomplete: some of that run's data is no longer cached");
        }

        return line.Append('.').ToString();
    }

    /// <summary>The <c>event_get</c> line for a delivery event.</summary>
    public static string EventLine(ResolvedGrounding grounding)
    {
        ArgumentNullException.ThrowIfNull(grounding);
        if (!grounding.TextAvailable)
        {
            var result = grounding.Result;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"grounding: {result.Grounded} grounded, {result.Owner} from the owner, {result.Ungrounded} not found — the delivered message is no longer stored, so the values cannot be shown");
        }

        return ReportLine(grounding) is { } line ? "grounding: " + line["Grounding".Length..].TrimStart(':', ' ') : "grounding: no concrete values";
    }

    /// <summary>The suffix of the sender's tool result, or null when no value was checked.</summary>
    public static string? ToolResultNote(GroundingResult? result, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (result is null || result.Checked == 0)
        {
            return null;
        }

        var resolved = Resolve(result, text);
        var found = new List<string>();
        if (result.Grounded > 0)
        {
            found.Add(string.Create(CultureInfo.InvariantCulture, $"{result.Grounded} found in this run's data"));
        }

        if (result.Owner > 0)
        {
            found.Add(string.Create(CultureInfo.InvariantCulture, $"{result.Owner} from the owner's request"));
        }

        var note = new StringBuilder("Grounding: ");
        note.AppendJoin("; ", found);
        if (resolved.NotFound.Count > 0)
        {
            var budget = MaxListed;
            note.Append(found.Count > 0 ? "; " : string.Empty)
                .Append("not found: ")
                .Append(List(resolved.NotFound, withEvidence: false, ref budget))
                .Append(" (unverified — check before repeating)");
        }

        if (result.Partial)
        {
            note.Append(" (incomplete)");
        }

        return note.Append('.').ToString();
    }

    /// <summary>The state-tail fragment of a delivery: <c>grounded 3/4</c>, <c>grounding incomplete</c>, or null.</summary>
    public static string? TailFragment(int grounded, int owner, int ungrounded, bool partial)
    {
        if (partial)
        {
            return "grounding incomplete";
        }

        var total = grounded + owner + ungrounded;
        return total == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"grounded {grounded + owner}/{total}");
    }

    /// <summary>The state-tail line about the last reply, or null when every value was found.</summary>
    public static string? ReplyTailLine(ResolvedGrounding grounding)
    {
        ArgumentNullException.ThrowIfNull(grounding);
        if (grounding.NotFound.Count == 0)
        {
            return null;
        }

        var budget = 3;
        var noun = grounding.NotFound.Count == 1 ? "value" : "values";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"your last reply: {grounding.NotFound.Count} {noun} not checked against data ({List(grounding.NotFound, withEvidence: false, ref budget)}) — unverified, not necessarily wrong; don't correct unless evidence contradicts");
    }

    private static string List(IReadOnlyList<LabelledValue> values, bool withEvidence, ref int budget)
    {
        var shown = values.Take(Math.Max(0, budget)).Select(v => withEvidence && v.EvidenceId is not null ? $"\"{v.Text}\" ({v.EvidenceId})" : $"\"{v.Text}\"").ToList();
        budget -= shown.Count;
        return shown.Count == 0 ? "…" : string.Join(", ", shown);
    }

    private static string Shorten(string value)
    {
        var clean = PromptText.Sanitize(value);
        return clean.Length <= MaxValueChars ? clean : string.Concat(clean.AsSpan(0, MaxValueChars - 1), "…");
    }
}
