using System.Text;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>A text with its whitespace collapsed (and possibly cut), plus where each source character went.</summary>
/// <param name="Text">The flat text (ends with <c>…</c> when cut).</param>
/// <param name="Map">For each source index, its index in <see cref="Text"/>, or -1 for collapsed whitespace.</param>
/// <param name="KeptLength">Characters of <see cref="Text"/> that come from the source (before any <c>…</c>).</param>
public sealed record FlattenedText(string Text, IReadOnlyList<int> Map, int KeptLength);

/// <summary>
/// Moves grounding spans from queued items onto the digest that quotes them (governance digests, spec §2.2): an
/// excerpt collapses whitespace and may be cut, so offsets are re-mapped and a span the cut touches is dropped. Pure.
/// </summary>
public static class GroundingRebase
{
    /// <summary>
    /// Collapses whitespace runs to one space (trimmed) and cuts to <paramref name="maxChars"/> with a trailing
    /// <c>…</c> — the same text as <c>string.Join(' ', text.Split(null, RemoveEmptyEntries))</c> plus the cut.
    /// </summary>
    public static FlattenedText Flatten(string text, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        var map = new int[text.Length];
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                map[i] = -1;
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            map[i] = builder.Length;
            builder.Append(text[i]);
        }

        if (builder.Length <= maxChars)
        {
            return new FlattenedText(builder.ToString(), map, builder.Length);
        }

        var kept = maxChars - 1;
        return new FlattenedText(string.Concat(builder.ToString(0, kept), "…"), map, kept);
    }

    /// <summary>The spans of <paramref name="item"/> that survive <paramref name="flat"/>, shifted by <paramref name="offset"/>.</summary>
    public static IReadOnlyList<GroundingSpan> Rebase(GroundingResult item, FlattenedText flat, int offset)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(flat);
        var kept = new List<GroundingSpan>(item.Spans.Count);
        foreach (var span in item.Spans)
        {
            var last = span.Start + span.Length - 1;
            if (span.Length <= 0 || span.Start < 0 || last >= flat.Map.Count || flat.Map[span.Start] < 0 || flat.Map[last] < 0)
            {
                continue;
            }

            var start = flat.Map[span.Start];
            var end = flat.Map[last] + 1;
            if (end <= flat.KeptLength)
            {
                kept.Add(span with { Start = offset + start, Length = end - start });
            }
        }

        return kept;
    }

    /// <summary>
    /// One result for a digest: the surviving <paramref name="spans"/> are counted by status; every other value of
    /// the <paramref name="items"/> is omitted; partial when any item was.
    /// </summary>
    public static GroundingResult Combine(IReadOnlyList<GroundingResult> items, IReadOnlyList<GroundingSpan> spans, string digestText)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(spans);
        ArgumentNullException.ThrowIfNull(digestText);
        var total = items.Sum(i => i.Grounded + i.Owner + i.Ungrounded + i.Unchecked);
        return new GroundingResult
        {
            Spans = [.. spans.OrderBy(s => s.Start)],
            TextSha = GroundingResult.ShaOf(digestText),
            Grounded = spans.Count(s => s.Status == GroundingStatus.Grounded),
            Owner = spans.Count(s => s.Status == GroundingStatus.Owner),
            Ungrounded = spans.Count(s => s.Status == GroundingStatus.Ungrounded),
            Unchecked = spans.Count(s => s.Status == GroundingStatus.Unchecked),
            Omitted = Math.Max(0, total - spans.Count),
            Partial = items.Any(i => i.Partial),
        };
    }
}
