namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>One labelled value: offsets into the delivered text, never the value itself.</summary>
/// <param name="Start">Offset in the delivered text.</param>
/// <param name="Length">Characters.</param>
/// <param name="Kind">What the value states.</param>
/// <param name="Status">Its label.</param>
/// <param name="EvidenceId">The first matching <c>ev_…</c> when grounded.</param>
public readonly record struct GroundingSpan(int Start, int Length, GroundingValueKind Kind, GroundingStatus Status, string? EvidenceId);

/// <summary>The tool-result values of one piece of evidence, in the order they were found.</summary>
/// <param name="EvidenceId">The <c>tool_result</c> event id.</param>
/// <param name="Values">Its values.</param>
public sealed record EvidenceItem(string EvidenceId, IReadOnlyList<EvidenceValue> Values);

/// <summary>The labels of one delivered text (spec §4–5): spans plus counts; content-free.</summary>
public sealed record GroundingResult
{
    /// <summary>Labelled values in text order (at most <c>maxSpans</c>).</summary>
    public required IReadOnlyList<GroundingSpan> Spans { get; init; }

    /// <summary>First 16 hex characters of the SHA-256 of the checked text.</summary>
    public required string TextSha { get; init; }

    /// <summary>Values found in the scope's tool results.</summary>
    public int Grounded { get; init; }

    /// <summary>Values stated by the owner.</summary>
    public int Owner { get; init; }

    /// <summary>Values not found.</summary>
    public int Ungrounded { get; init; }

    /// <summary>Names without a match and values left unlabelled because the evidence was incomplete.</summary>
    public int Unchecked { get; init; }

    /// <summary>Values counted but without a span (over <c>maxSpans</c>, or cut by a digest excerpt).</summary>
    public int Omitted { get; init; }

    /// <summary>Some evidence of the scope was unavailable (evicted, failed or timed out).</summary>
    public bool Partial { get; init; }

    /// <summary>Values that got a positive or negative label.</summary>
    public int Checked => this.Grounded + this.Owner + this.Ungrounded;

    /// <summary>The <see cref="TextSha"/> of <paramref name="text"/>.</summary>
    public static string ShaOf(string text) => EventHashing.Sha256Hex(text)[..16];
}
