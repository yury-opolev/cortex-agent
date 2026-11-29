using System.Globalization;
using System.Text;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One queued item to digest.</summary>
/// <param name="QueueId"><c>nq_…</c>.</param>
/// <param name="QueuedAt">When it was queued.</param>
/// <param name="ProducerLabel">Who produced it.</param>
/// <param name="Text">Its stored text.</param>
/// <param name="Attachments">Its images, if any.</param>
/// <param name="Grounding">Its grounding labels (computed when it was queued), if any.</param>
public sealed record QueuedNotification(string QueueId, DateTimeOffset QueuedAt, string ProducerLabel, string Text, IReadOnlyList<MediaAttachment>? Attachments, GroundingResult? Grounding = null);

/// <summary>Digest size limits.</summary>
/// <param name="ItemChars">Characters per item excerpt.</param>
/// <param name="MaxChars">Characters per digest.</param>
/// <param name="MaxAttachments">Images per digest.</param>
public sealed record NotifyDigestLimits(int ItemChars, int MaxChars, int MaxAttachments = 4);

/// <summary>A composed digest.</summary>
/// <param name="Text">The message text.</param>
/// <param name="Attachments">Newest-first images.</param>
/// <param name="IncludedIds">Every item the digest covers (also the ones counted in <c>(+N more)</c>).</param>
/// <param name="Omitted">Items without their own line.</param>
/// <param name="Grounding">The items' labels re-based onto <paramref name="Text"/>; null when no item was labelled.</param>
public sealed record NotifyDigestMessage(string Text, IReadOnlyList<MediaAttachment> Attachments, IReadOnlyList<string> IncludedIds, int Omitted, GroundingResult? Grounding = null);

/// <summary>Deterministic digest text (spec §2.6; no LLM).</summary>
public static class NotifyDigestComposer
{
    /// <summary>Last line of every digest.</summary>
    public const string Footer = "(full text: ask me, or history_search)";

    private const int MaxLabelChars = 80;

    // Room for "\n(+999 more — ask me)".
    private const int OverflowReserve = 24;

    /// <summary>Composes one digest of <paramref name="items"/>; times are owner-local (<paramref name="zone"/>).</summary>
    public static NotifyDigestMessage Compose(IReadOnlyList<QueuedNotification> items, NotifyDigestLimits limits, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(zone);
        if (items.Count == 0)
        {
            throw new ArgumentException("A digest needs at least one item.", nameof(items));
        }

        var ordered = items.OrderBy(item => item.QueuedAt).ThenBy(item => item.QueueId, StringComparer.Ordinal).ToList();
        var first = Clock(ordered[0].QueuedAt, zone);
        var last = Clock(ordered[^1].QueuedAt, zone);
        var range = string.Equals(first, last, StringComparison.Ordinal) ? first : first + "–" + last;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"While you were away — {ordered.Count} {(ordered.Count == 1 ? "update" : "updates")} (queued {range}):");

        var lineBudget = limits.MaxChars - Footer.Length - 1 - OverflowReserve;
        var lines = 0;
        var spans = new List<GroundingSpan>();
        foreach (var item in ordered)
        {
            var prefix = $"• {Clock(item.QueuedAt, zone)} · {Flatten(item.ProducerLabel, MaxLabelChars)} — ";
            var excerpt = GroundingRebase.Flatten(item.Text, limits.ItemChars);
            var line = prefix + excerpt.Text;
            var isLast = lines == ordered.Count - 1;
            if (text.Length + 1 + line.Length > lineBudget + (isLast ? OverflowReserve : 0))
            {
                break;
            }

            if (item.Grounding is { } grounding)
            {
                spans.AddRange(GroundingRebase.Rebase(grounding, excerpt, text.Length + 1 + prefix.Length));
            }

            text.Append('\n').Append(line);
            lines++;
        }

        var omitted = ordered.Count - lines;
        if (omitted > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n(+{omitted} more — ask me)");
        }

        text.Append('\n').Append(Footer);
        var attachments = ordered.AsEnumerable()
            .Reverse()
            .SelectMany(item => (IEnumerable<MediaAttachment>?)item.Attachments ?? Enumerable.Empty<MediaAttachment>())
            .Take(limits.MaxAttachments)
            .ToList();
        var digestText = text.ToString();
        var labelled = ordered.Where(item => item.Grounding is not null).Select(item => item.Grounding!).ToList();
        var digestGrounding = labelled.Count == 0 ? null : GroundingRebase.Combine(labelled, spans, digestText);
        return new NotifyDigestMessage(digestText, attachments, ordered.Select(item => item.QueueId).ToList(), omitted, digestGrounding);
    }

    private static string Clock(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Flatten(string text, int maxChars)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= maxChars ? flat : string.Concat(flat.AsSpan(0, maxChars - 1), "…");
    }
}
