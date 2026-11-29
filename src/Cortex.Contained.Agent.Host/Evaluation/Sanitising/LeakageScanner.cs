using Cortex.Contained.Contracts.Security;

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
/// scanned for: owner dictionary terms on the folded text (<see cref="SanitiserLexicon.FindTerms"/>, the matching the
/// sanitiser uses: no case, no diacritics, <c>_</c> and digits are boundaries); the personal-identifier patterns of <see cref="SensitiveDataRedactor"/>; digit
/// runs of 9 or more; <c>@handles</c>; URL hosts that are neither public nor pseudonyms. Produced pseudonyms are
/// exempt (the non-dictionary rules are <see cref="ResidualRules"/>, which the sanitiser applies to its own output). A single
/// finding fails the freeze: the version is deleted, the report lists locations, kinds and value shapes (no letter, no digit).
/// </summary>
public sealed class LeakageScanner
{
    private readonly HashSet<string> pseudonyms;
    private readonly IReadOnlySet<string> publicHosts;
    private readonly SanitiserLexicon lexicon;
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
        this.lexicon = lexicon;
    }

    /// <summary>Texts scanned so far.</summary>
    public int Scanned { get; private set; }

    /// <summary>True while nothing was found.</summary>
    public bool Passed => this.findings.Count == 0;

    /// <summary>Findings by location and kind (counts and value shapes).</summary>
    public IReadOnlyList<LeakageFinding> Findings =>
        this.findings.Select(f => new LeakageFinding(f.Key.Location, f.Key.Kind, f.Value.Count) { Shapes = f.Value.Shapes.ToList() }).OrderBy(f => f.Location, StringComparer.Ordinal).ThenBy(f => f.Kind, StringComparer.Ordinal).ToList();

    /// <summary>Scans one sanitised text found at <paramref name="location"/> (e.g. <c>messages.Content</c>).</summary>
    /// <param name="location">Where the text is (reported, never the text).</param>
    /// <param name="text">The text.</param>
    /// <param name="termsOnly">
    /// Only dictionary terms: a program-written file copied as is (analysis plan, ablation grid) holds seeds and counts,
    /// not personal identifiers, but owner-edited text in it may name someone.
    /// </param>
    public void Scan(string location, string? text, bool termsOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        this.Scanned++;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var normalized = TextSanitiser.Normalize(text);
        {
            // Decoded first: JSON files and columns escape non-ASCII names (S\u00F8ren), which would hide them from the folding.
            var decoded = ResidualRules.Decode(normalized);
            foreach (var term in this.lexicon.FindTerms(decoded))
            {
                this.Add(location, "dictionary-term", decoded, term.Index, term.Length);
            }
        }

        if (this.termsOnly || termsOnly)
        {
            return;
        }

        foreach (var residual in ResidualRules.Find(normalized, this.pseudonyms.Contains, this.publicHosts))
        {
            this.Add(location, residual.Kind, normalized, residual.Index, residual.Length);
        }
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
