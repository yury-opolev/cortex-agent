using System.Text;
using System.Text.RegularExpressions;
using Cortex.Contained.Contracts.Security;

namespace Cortex.Contained.Agent.Host.Evaluation.Sanitising;

/// <summary>
/// Deterministic pseudonymisation of corpus and query text for the off-machine copy (D6). Detectors, in
/// priority order on the same text (overlaps go to the earlier detector):
/// <list type="number">
/// <item>URLs of any scheme (<c>https</c>, <c>wss</c>, <c>ftp</c>, …): the scheme stays, the host is kept only when the dictionary lists it as <c>public-host</c>
/// (otherwise <c>host….example</c>), path, query and fragment become one pseudonym;</item>
/// <item>personal identifiers of <see cref="SensitiveDataRedactor.FindPersonalIdentifiers"/> (IBAN, card, CPR,
/// email, GPS, phone) — one implementation with the persistence redactor;</item>
/// <item><c>@handles</c>;</item>
/// <item>owner dictionary terms (names, places, organisations), inflection suffix kept;</item>
/// <item>long numbers (9 digits or more: chat ids, account and order numbers), replaced by digits of the same length.</item>
/// </list>
/// Dates, times, prices and short numbers are kept (temporal and identifier queries depend on them). The text is
/// NFKC-normalised and stripped of zero-width characters first, so obfuscated spellings cannot slip through.
/// The output is then checked with the leakage check's own rules (<see cref="ResidualRules"/>): what it would still flag
/// (a value created by a replacement, e.g. a pseudonym ending in digits glued to digits, or left by a skipped overlap) is
/// replaced too, never a produced pseudonym itself, until nothing is flagged (at most <see cref="MaxPasses"/> passes);
/// whatever is still flagged then (values glued beyond what the passes untangle) becomes <see cref="Redacted"/>.
/// </summary>
public sealed partial class TextSanitiser
{
    /// <summary>Passes over a text at most: the sanitising pass plus re-checks of its own output.</summary>
    public const int MaxPasses = 3;

    /// <summary>Stands in for anything the leakage check would still flag after <see cref="MaxPasses"/> passes.</summary>
    public const string Redacted = "[redacted]";

    private readonly SanitiserLexicon dictionary;
    private readonly PseudonymMap map;

    public TextSanitiser(SanitiserLexicon dictionary, PseudonymMap map)
    {
        this.dictionary = dictionary;
        this.map = map;
    }

    /// <summary>Every pseudonym produced (the leakage check skips them).</summary>
    public IReadOnlyCollection<string> Pseudonyms => this.map.Pseudonyms;

    /// <summary>NFKC plus removal of zero-width characters (the sanitiser and the leakage check see the same text).</summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = text.Normalize(NormalizationForm.FormKC);
        return normalized.AsSpan().IndexOfAny("\u200B\u200C\u200D\u2060\uFEFF") < 0
            ? normalized
            : string.Concat(normalized.Where(c => c is not ('\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF')));
    }

    /// <summary>The sanitised form of <paramref name="text"/>.</summary>
    public string Sanitise(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var (output, owners) = this.FirstPass(Normalize(text));
        for (var pass = 1; pass < MaxPasses; pass++)
        {
            var edits = this.Recheck(output, owners);
            if (edits.Count == 0)
            {
                break;
            }

            (output, owners) = Apply(output, owners, edits);
        }

        return this.RedactRemaining(output);
    }

    // The last resort, for values glued together beyond what the passes untangle: what the leakage check would still flag is
    // replaced by an inert marker no rule matches (GUID characters stay). Each round removes flagged text, so it ends.
    private string RedactRemaining(string text)
    {
        for (var round = 0; round < 8; round++)
        {
            var guids = ResidualRules.GuidSpans(text);
            var flagged = new bool[text.Length];
            void Mark(int index, int length)
            {
                for (var i = index; i < index + length; i++)
                {
                    flagged[i] = !ResidualRules.OverlapsGuid(guids, i, 1);
                }
            }

            foreach (var residual in ResidualRules.Find(text, this.map.IsPseudonym, this.dictionary.PublicHosts)
                .Concat(ResidualRules.Find(text, this.map.IsPseudonym, this.dictionary.PublicHosts, decodeEscapes: false)))
            {
                Mark(residual.Index, residual.Length);
            }

            var (decoded, starts, ends) = ResidualRules.DecodeJsonEscapes(text);
            foreach (var term in this.dictionary.FindTerms(decoded))
            {
                var start = starts is null ? term.Index : starts[term.Index];
                var end = ends is null ? term.Index + term.Length : ends[term.Index + term.Length - 1];
                Mark(start, end - start);
            }

            if (!flagged.Contains(true))
            {
                return text;
            }

            var output = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                if (!flagged[i])
                {
                    output.Append(text[i]);
                }
                else if (i == 0 || !flagged[i - 1])
                {
                    output.Append(Redacted);
                }
            }

            text = output.ToString();
        }

        return text;
    }

    // The output and, per character, the replacement that produced it (0: kept from the input; null: nothing was replaced).
    private (string Output, int[]? Owners) FirstPass(string input)
    {
        var spans = new List<(int Index, int Length, string Replacement)>();
        var guids = ResidualRules.GuidSpans(input);
        bool Free(int index, int length) =>
            !spans.Exists(s => s.Index < index + length && index < s.Index + s.Length) && !ResidualRules.OverlapsGuid(guids, index, length);

        foreach (Match url in UrlPattern().Matches(input))
        {
            spans.Add((url.Index, url.Length, this.Url(url)));
        }

        foreach (var match in SensitiveDataRedactor.FindPersonalIdentifiers(input))
        {
            if (Free(match.Index, match.Length))
            {
                var value = input.Substring(match.Index, match.Length);
                spans.Add((match.Index, match.Length, this.map.For(match.Kind, Key(value, match.Kind))));
            }
        }

        foreach (Match handle in HandlePattern().Matches(input))
        {
            if (Free(handle.Index, handle.Length))
            {
                spans.Add((handle.Index, handle.Length, "@" + this.map.For("handle", handle.Groups["name"].Value.ToLowerInvariant())));
            }
        }

        foreach (var term in this.dictionary.FindTerms(input))
        {
            if (Free(term.Index, term.Length) && this.dictionary.Lookup(term.Term) is { } entry)
            {
                spans.Add((term.Index, term.Length, this.TermPseudonym(entry) + term.Suffix));
            }
        }

        foreach (Match number in LongNumberPattern().Matches(input))
        {
            if (Free(number.Index, number.Length))
            {
                spans.Add((number.Index, number.Length, this.map.For("number", number.Value)));
            }
        }

        if (spans.Count == 0)
        {
            return (input, null);
        }

        spans.Sort((a, b) => a.Index.CompareTo(b.Index));
        return Apply(input, null, spans);
    }

    // What the leakage check would still flag in the output: a replacement created a value (a token ending in digits glued to
    // digits, two pseudonyms glued into one e-mail address), a skipped overlap left one (a phone inside a coordinate pair that
    // starts in a URL), or it is spelled with escapes. A produced pseudonym is never pseudonymised again: only the input text
    // around it is replaced (separated from it by a space), and pseudonyms glued to each other are separated.
    private List<(int Index, int Length, string Replacement)> Recheck(string text, int[]? owners)
    {
        var edits = new List<(int Index, int Length, string Replacement)>();
        var guids = ResidualRules.GuidSpans(text);
        bool Produced(int i) => owners is not null && owners[i] != 0;
        bool Kept(int i) => Produced(i) || ResidualRules.OverlapsGuid(guids, i, 1);
        void Edit(int index, int length, string replacement)
        {
            if (!ResidualRules.OverlapsGuid(guids, index, length) && !edits.Exists(e => (e.Index < index + length && index < e.Index + e.Length) || (e.Index == index && (e.Length == 0 || length == 0))))
            {
                edits.Add((index, length, replacement));
            }
        }

        // Stored as is, the text is checked with escapes decoded; inside a JSON column (tool-call arguments) it is checked literally.
        var residuals = ResidualRules.Find(text, this.map.IsPseudonym, this.dictionary.PublicHosts)
            .Concat(ResidualRules.Find(text, this.map.IsPseudonym, this.dictionary.PublicHosts, decodeEscapes: false));
        foreach (var residual in residuals)
        {
            var pieces = Unproduced(text, Kept, residual.Kind, residual.Index, residual.Length);
            foreach (var (index, length) in pieces)
            {
                var end = index + length;
                // The decoded value, so an escaped spelling gets the pseudonym of the plain one.
                var value = index == residual.Index && length == residual.Length ? residual.Value : ResidualRules.Decode(text.Substring(index, length));
                Edit(index, length, (index > 0 && Kept(index - 1) ? " " : string.Empty) + this.Pseudonym(residual.Kind, value) + (end < text.Length && Kept(end) ? " " : string.Empty));
            }

            if (pieces.Count > 0)
            {
                continue;
            }

            // A replacement made a URL of a pseudonym (Bjørnebozih://Bjørnebo.test → Org…zih://Org…): a space after :// ends it.
            if (residual.Kind == ResidualRules.UrlHost)
            {
                Edit(text.LastIndexOf("://", residual.Index, StringComparison.Ordinal) + 3, 0, " ");
                continue;
            }

            // Only pseudonyms and punctuation: glued together they read as one value (mail…@example.invalidmail…), a space separates them.
            var boundaries = Enumerable.Range(residual.Index + 1, Math.Max(0, residual.Length - 1))
                .Where(i => owners is not null && owners[i] != owners[i - 1] && (owners[i] != 0 || owners[i - 1] != 0))
                .ToList();
            if (boundaries.Count > 0)
            {
                boundaries.ForEach(i => Edit(i, 0, " "));
            }
            else
            {
                Edit(residual.Index, residual.Length, this.Pseudonym(residual.Kind, residual.Value));
            }
        }

        // Dictionary terms as the leakage check reads them: escapes decoded (pasted JSON: S\u00F8ren), then folded.
        var (decoded, starts, ends) = ResidualRules.DecodeJsonEscapes(text);
        foreach (var term in this.dictionary.FindTerms(decoded))
        {
            int Raw(int i) => starts is null ? i : starts[i];
            int RawEnd(int i) => ends is null ? i + 1 : ends[i];
            var start = Raw(term.Index);
            var baseEnd = RawEnd(term.Index + term.Length - term.Suffix.Length - 1);
            var end = RawEnd(term.Index + term.Length - 1);
            if (Enumerable.Range(start, baseEnd - start).Any(Produced) || this.dictionary.Lookup(term.Term) is not { } entry)
            {
                continue;
            }

            // The inflection may run into a pseudonym (Bjørnebo + gps…): only the letters before it go with the term.
            var cut = Enumerable.Range(baseEnd, end - baseEnd).FirstOrDefault(Produced, end);
            var suffix = text[baseEnd..cut];
            Edit(start, cut - start, (start > 0 && Kept(start - 1) ? " " : string.Empty) + this.TermPseudonym(entry) + suffix + (cut < text.Length && Kept(cut) ? " " : string.Empty));
        }

        edits.Sort((a, b) => a.Index != b.Index ? a.Index.CompareTo(b.Index) : a.Length.CompareTo(b.Length));
        return edits;
    }

    private string TermPseudonym(LexiconEntry entry) => this.map.For(entry.Kind, SanitiserLexicon.Canonical(entry.Entity ?? entry.Term));

    private string Pseudonym(string kind, string value) => kind switch
    {
        ResidualRules.Number => this.map.For("number", value),
        ResidualRules.Handle => this.map.For("handle", value.TrimStart('@').ToLowerInvariant()),
        ResidualRules.UrlHost => this.map.For("host", value.ToLowerInvariant()),
        _ => this.map.For(kind, Key(value, kind)),
    };

    // The runs of [index, index + length) that are neither a produced pseudonym nor inside a GUID, trimmed to the characters
    // of the value (and a leading escape).
    private static List<(int Index, int Length)> Unproduced(string text, Func<int, bool> kept, string kind, int index, int length)
    {
        var pieces = new List<(int Index, int Length)>();
        var end = index + length;
        var i = index;
        while (i < end)
        {
            if (kept(i))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < end && !kept(i))
            {
                i++;
            }

            var first = start;
            while (first < i && !IsValueChar(kind, text[first]) && text[first] != '\\')
            {
                first++;
            }

            var last = i;
            while (last > first && !IsValueChar(kind, text[last - 1]))
            {
                last--;
            }

            if (last > first)
            {
                pieces.Add((first, last - first));
            }
        }

        return pieces;
    }

    // A handle name keeps _ and . and an e-mail address ._%+- (the pattern reads them as part of the value).
    private static bool IsValueChar(string kind, char c) => char.IsLetterOrDigit(c) || kind switch
    {
        ResidualRules.Handle => c is '_' or '.',
        SensitiveDataRedactor.IdentifierKinds.Email => c is '.' or '_' or '%' or '+' or '-',
        _ => false,
    };

    // Applies sorted, non-overlapping replacements; every character of a replacement gets the replacement's owner id.
    private static (string Output, int[] Owners) Apply(string text, int[]? owners, List<(int Index, int Length, string Replacement)> edits)
    {
        var output = new StringBuilder(text.Length);
        var mask = new List<int>(text.Length);
        var nextOwner = owners is null || owners.Length == 0 ? 1 : owners.Max() + 1;
        void Keep(int from, int count)
        {
            output.Append(text, from, count);
            for (var i = from; i < from + count; i++)
            {
                mask.Add(owners is null ? 0 : owners[i]);
            }
        }

        var position = 0;
        foreach (var (index, length, replacement) in edits)
        {
            Keep(position, index - position);
            output.Append(replacement);
            mask.AddRange(Enumerable.Repeat(replacement.Length == 1 && replacement[0] == ' ' && length == 0 ? 0 : nextOwner++, replacement.Length));
            position = index + length;
        }

        Keep(position, text.Length - position);
        return (output.ToString(), mask.ToArray());
    }

    /// <summary>A channel or user id: the letter prefix stays (<c>discord-dm-</c>, <c>webchat</c>), numbers and dictionary terms are pseudonymised.</summary>
    public string SanitiseIdentifier(string? id) => this.Sanitise(id);

    private static string Key(string value, string kind) => kind switch
    {
        SensitiveDataRedactor.IdentifierKinds.Email => value.ToLowerInvariant(),
        SensitiveDataRedactor.IdentifierKinds.Gps => value,
        SensitiveDataRedactor.IdentifierKinds.Phone => PhoneKey(value),
        _ => new string(value.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant(),
    };

    // One number, one pseudonym: +45 12 34 56 78, 0045 1234 5678 and 12345678 share a key (a Danish country code is dropped).
    private static string PhoneKey(string value)
    {
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal))
        {
            digits = digits[2..];
        }

        return digits.Length == 10 && digits.StartsWith("45", StringComparison.Ordinal) ? digits[2..] : digits;
    }

    private string Url(Match url)
    {
        var host = url.Groups["host"].Value.ToLowerInvariant();
        var rest = url.Groups["rest"].Value;
        // A public host stays as written unless it holds a dictionary term (mette2024.dk): then it is a host like any other.
        var keptHost = this.dictionary.PublicHosts.Contains(host) && !this.HasTerm(host) ? host : this.map.For("host", host);
        return this.ReplaceTerms(url.Groups["scheme"].Value) + "://" + keptHost + (rest.Length > 1 ? "/" + this.map.For("path", rest) : string.Empty);
    }

    private bool HasTerm(string text) => this.dictionary.FindTerms(text).Any(t => this.dictionary.Lookup(t.Term) is not null);

    private string ReplaceTerms(string text)
    {
        var output = new StringBuilder(text.Length);
        var position = 0;
        foreach (var term in this.dictionary.FindTerms(text))
        {
            if (term.Index >= position && this.dictionary.Lookup(term.Term) is { } entry)
            {
                output.Append(text, position, term.Index - position).Append(this.TermPseudonym(entry)).Append(term.Suffix);
                position = term.Index + term.Length;
            }
        }

        return output.Append(text, position, text.Length - position).ToString();
    }

    // Any scheme (http, https, wss, ftp, sftp, ssh, …) starting a word (a letter after an escape such as \n counts as a
    // start), optional userinfo (dropped), internationalised host names.
    [GeneratedRegex(@"(?<!(?<!\\)\p{L})(?<scheme>[A-Za-z]{2,10})://(?:[^\s/@<>""'\\]+@)?(?<host>[\p{L}\p{N}.\-]+)(?::\d+)?(?<rest>[/?#][^\s<>""'\)\]]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    // A handle has at least one letter; an all-digit mention (<@123…>) is a chat id and goes to the number rule.
    [GeneratedRegex(@"(?<![\p{L}\p{N}_@.])@(?<name>(?=[A-Za-z0-9_.]*[A-Za-z_])[A-Za-z0-9_.]{2,32})(?![\p{L}\p{N}_])", RegexOptions.CultureInvariant)]
    private static partial Regex HandlePattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])\d{9,}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex LongNumberPattern();
}
