using System.Text.RegularExpressions;
using Cortex.Contained.Contracts.Security;
using MemoryMcp.Core.Retrieval;

namespace Cortex.Contained.Agent.Host.Evaluation.Sanitising;

/// <summary>
/// A residual personal value in sanitised output: where and what kind, never the text. <see cref="Shapes"/> holds up to
/// five examples of what was matched with every letter written <c>a</c> and every digit <c>d</c> (see <see cref="LeakageScanner"/>).
/// </summary>
public sealed record LeakageFinding(string Location, string Kind, int Count)
{
    /// <summary>Up to five distinct shapes: the match in ⟦ ⟧ with 6 characters of context each side, letters → a, digits → d.</summary>
    public IReadOnlyList<string> Shapes { get; init; } = [];

    /// <summary>One report line: <c>messages.Content phone ×2 (shapes: «aaaa ⟦dd dd dd dd⟧ aaa»)</c>.</summary>
    public string Describe() =>
        $"{this.Location} {this.Kind} ×{this.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        + (this.Shapes.Count == 0 ? string.Empty : " (shapes: " + string.Join(' ', this.Shapes.Select(s => "«" + s + "»")) + ")");
}

/// <summary>
/// The fail-closed residual-leakage check of a sanitised corpus. Every sanitised text (messages, channel and user
/// ids, tool-call summaries, memories, tags, query datasets, plans) is normalised (NFKC, zero-width removed) and
/// scanned for: owner dictionary terms on the folded text (no case, no diacritics, so spelling variants the
/// sanitiser missed are caught; same word and inflection rules as the sanitiser, <c>_</c> and digits are boundaries); the personal-identifier patterns of <see cref="SensitiveDataRedactor"/>; digit
/// runs of 9 or more; <c>@handles</c>; URL hosts that are neither public nor pseudonyms. Produced pseudonyms are
/// exempt (the non-dictionary rules are <see cref="ResidualRules"/>, which the sanitiser applies to its own output). A single
/// finding fails the freeze: the version is deleted, the report lists locations, kinds and value shapes (no letter, no digit).
/// </summary>
public sealed partial class LeakageScanner
{
    private readonly HashSet<string> pseudonyms;
    private readonly IReadOnlySet<string> publicHosts;
    private readonly Regex? terms;
    private const int MaxShapes = 5;

    private readonly Dictionary<(string Location, string Kind), Entry> findings = [];
    private readonly bool termsOnly;

    /// <param name="lexicon">The owner dictionary.</param>
    /// <param name="pseudonyms">Every pseudonym the sanitiser produced (exempt).</param>
    /// <param name="termsOnly">Only dictionary terms (re-checking a version after the dictionary grew; its pseudonyms are unknown then).</param>
    public LeakageScanner(SanitiserLexicon lexicon, IEnumerable<string> pseudonyms, bool termsOnly = false)
    {
        ArgumentNullException.ThrowIfNull(lexicon);
        ArgumentNullException.ThrowIfNull(pseudonyms);
        this.termsOnly = termsOnly;
        this.pseudonyms = pseudonyms.ToHashSet(StringComparer.Ordinal);
        this.publicHosts = lexicon.PublicHosts;
        var folded = lexicon.Entries.Where(e => e.Kind != "public-host").Select(e => SanitiserLexicon.Canonical(e.Term)).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        this.terms = folded.Count == 0 ? null : SanitiserLexicon.BuildMatcher(folded);
    }

    /// <summary>Texts scanned so far.</summary>
    public int Scanned { get; private set; }

    /// <summary>True while nothing was found.</summary>
    public bool Passed => this.findings.Count == 0;

    /// <summary>Findings by location and kind (counts and value shapes).</summary>
    public IReadOnlyList<LeakageFinding> Findings =>
        this.findings.Select(f => new LeakageFinding(f.Key.Location, f.Key.Kind, f.Value.Count) { Shapes = f.Value.Shapes.ToList() }).OrderBy(f => f.Location, StringComparer.Ordinal).ThenBy(f => f.Kind, StringComparer.Ordinal).ToList();

    /// <summary>Scans one sanitised text found at <paramref name="location"/> (e.g. <c>messages.Content</c>).</summary>
    public void Scan(string location, string? text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        this.Scanned++;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var normalized = TextSanitiser.Normalize(text);
        if (this.terms is not null)
        {
            // Decoded first: JSON files and columns escape non-ASCII names (S\u00F8ren), which would hide them from the folding.
            var foldedText = TextFolder.Fold(ResidualRules.Decode(normalized));
            var guids = ResidualRules.GuidSpans(foldedText);
            foreach (Match term in this.terms.Matches(foldedText))
            {
                if (!InsidePseudonymToken(foldedText, term) && !ResidualRules.OverlapsGuid(guids, term.Index, term.Length))
                {
                    this.Add(location, "dictionary-term", foldedText, term.Index, term.Length);
                }
            }
        }

        if (this.termsOnly)
        {
            return;
        }

        foreach (var residual in ResidualRules.Find(normalized, this.pseudonyms.Contains, this.publicHosts))
        {
            this.Add(location, residual.Kind, normalized, residual.Index, residual.Length);
        }
    }

    // The sanitiser's word rule applies to the folded text; a term can also sit between digits inside a pseudonym token (person….).
    private static bool InsidePseudonymToken(string text, Match match)
    {
        var start = match.Index;
        while (start > 0 && char.IsLetterOrDigit(text[start - 1]))
        {
            start--;
        }

        var end = match.Index + match.Length;
        while (end < text.Length && char.IsLetterOrDigit(text[end]))
        {
            end++;
        }

        return PseudonymMap.IsPseudonymToken(text.AsSpan(start, end - start));
    }

    private void Add(string location, string kind, string text, int index, int length)
    {
        if (!this.findings.TryGetValue((location, kind), out var entry))
        {
            entry = new Entry();
            this.findings[(location, kind)] = entry;
        }

        entry.Count++;
        if (entry.Shapes.Count < MaxShapes)
        {
            var shape = ResidualRules.Shape(text, index, length);
            if (!entry.Shapes.Contains(shape))
            {
                entry.Shapes.Add(shape);
            }
        }
    }

    private sealed class Entry
    {
        public int Count { get; set; }

        public List<string> Shapes { get; } = [];
    }
}
