using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cortex.Contained.Contracts.Security;

namespace Cortex.Contained.Agent.Host.Evaluation.Sanitising;

/// <summary>A value the leakage check flags: its kind, its span in the checked text and the value as decoded (JSON escapes resolved).</summary>
internal readonly record struct Residual(string Kind, int Index, int Length, string Value);

/// <summary>
/// The non-dictionary rules of the leakage check (personal identifiers, digit runs of 9 or more, <c>@handles</c>, URL hosts),
/// shared by <see cref="LeakageScanner"/> and the self-check of <see cref="TextSanitiser"/>, so a sanitised text passes by
/// construction. JSON string escapes (<c>\uXXXX</c>, <c>\n</c>, <c>\"</c>, …) are decoded first: a stored JSON column is
/// checked as the text the sanitiser saw (the escaped quote <c>\u0022</c> before a date is not the phone number 0022…),
/// and digits spelled as escapes are still digits. Produced pseudonyms are exempt, and so is anything inside a GUID
/// (memory, message and tool-call ids: hex that may hold eight digits in a row, never personal data).
/// </summary>
internal static partial class ResidualRules
{
    /// <summary>Kind of a digit run of 9 or more.</summary>
    public const string Number = "number";

    /// <summary>Kind of an <c>@handle</c>; the span covers the <c>@</c>, the value is the name.</summary>
    public const string Handle = "handle";

    /// <summary>Kind of a URL host that is neither public nor a pseudonym; the span and value are the host.</summary>
    public const string UrlHost = "url-host";

    /// <summary>
    /// The flagged values of <paramref name="text"/> (NFKC-normalised), with spans in <paramref name="text"/>. The leakage check
    /// decodes escapes; <paramref name="decodeEscapes"/> false reads the text literally, which is how the check sees a text that
    /// is stored inside a JSON string (one escape layer is the JSON's own).
    /// </summary>
    public static List<Residual> Find(string text, Func<string, bool> isPseudonym, IReadOnlySet<string> publicHosts, bool decodeEscapes = true)
    {
        var (decoded, starts, ends) = decodeEscapes ? DecodeJsonEscapes(text) : (text, null, null);
        var found = new List<Residual>();
        // A GUID counts in either view: decoding can glue escaped digits to it (…3755\u0031) or form one.
        var guids = GuidSpans(decoded);
        var literalGuids = starts is null ? [] : GuidSpans(text);
        // Every letter and digit of the value is GUID text (one GUID, or two side by side read as one card number).
        static bool Inside(string view, List<(int Index, int Length)> spans, int index, int length) =>
            spans.Count > 0 && Enumerable.Range(index, length).All(i => !char.IsLetterOrDigit(view[i]) || spans.Exists(g => g.Index <= i && i < g.Index + g.Length));
        void Add(string kind, int index, int length, string value)
        {
            var start = starts is null ? index : starts[index];
            var end = ends is null ? index + length : ends[index + length - 1];
            if (!Inside(decoded, guids, index, length) && !Inside(text, literalGuids, start, end - start))
            {
                found.Add(new Residual(kind, start, end - start, value));
            }
        }

        var identifiers = SensitiveDataRedactor.FindPersonalIdentifiers(decoded);
        foreach (var match in identifiers)
        {
            var value = decoded.Substring(match.Index, match.Length);
            if (!isPseudonym(value) && !InsidePseudonym(decoded, match.Index, match.Length, isPseudonym))
            {
                Add(match.Kind, match.Index, match.Length, value);
            }
        }

        foreach (Match number in LongNumberPattern().Matches(decoded))
        {
            if (!isPseudonym(number.Value))
            {
                Add(Number, number.Index, number.Length, number.Value);
            }
        }

        foreach (Match handle in HandlePattern().Matches(decoded))
        {
            var name = handle.Groups["name"];
            // "@" before an e-mail pseudonym (@mail…@example.invalid) reads as a handle that is only the start of the pseudonym.
            var startsPseudonym = identifiers.Any(m => m.Index == name.Index && m.Length > name.Length && isPseudonym(decoded.Substring(m.Index, m.Length)));
            if (!isPseudonym(name.Value) && !startsPseudonym)
            {
                Add(Handle, handle.Index, handle.Length, name.Value);
            }
        }

        foreach (Match url in HostPattern().Matches(decoded))
        {
            var host = url.Groups["host"];
            var name = host.Value.ToLowerInvariant();
            if (!publicHosts.Contains(name) && !isPseudonym(name))
            {
                Add(UrlHost, host.Index, host.Length, host.Value);
            }
        }

        return found;
    }

    /// <summary>
    /// The shape of a flagged value without its content: every letter becomes <c>a</c>, every digit <c>d</c>, whitespace a
    /// space, ASCII punctuation stays, anything else (combining marks, other symbols) becomes <c>?</c>; the value (at most 40
    /// characters, longer ones end in ...) sits in ⟦ ⟧ between 6 characters of context each side.
    /// </summary>
    public static string Shape(string text, int index, int length)
    {
        const int Context = 6;
        const int MaxValue = 40;
        var before = Math.Max(0, index - Context);
        var end = index + length;
        var after = Math.Min(text.Length, end + Context);
        var shape = new StringBuilder(Context + MaxValue + Context + 3);
        Mask(shape, text.AsSpan(before, index - before));
        shape.Append('⟦');
        Mask(shape, text.AsSpan(index, Math.Min(length, MaxValue)));
        if (length > MaxValue)
        {
            shape.Append("...");
        }

        shape.Append('⟧');
        Mask(shape, text.AsSpan(end, after - end));
        return shape.ToString();
    }

    private static void Mask(StringBuilder shape, ReadOnlySpan<char> part)
    {
        foreach (var c in part)
        {
            shape.Append(c switch
            {
                _ when char.IsLetter(c) => 'a',
                _ when char.IsNumber(c) => 'd',
                _ when char.IsWhiteSpace(c) => ' ',
                _ when char.IsAsciiLetterOrDigit(c) || !char.IsAscii(c) || char.IsControl(c) => '?',
                _ => c,
            });
        }
    }

    /// <summary>The GUID-shaped tokens of <paramref name="text"/> (8-4-4-4-12 hex digits, not glued to a letter, digit or <c>_</c>).</summary>
    public static List<(int Index, int Length)> GuidSpans(string text) =>
        text.Contains('-', StringComparison.Ordinal) ? GuidPattern().Matches(text).Select(m => (m.Index, m.Length)).ToList() : [];

    /// <summary>True when [<paramref name="index"/>, +<paramref name="length"/>) touches a GUID's inside (an insertion at its edge does not).</summary>
    public static bool OverlapsGuid(List<(int Index, int Length)> guids, int index, int length) =>
        guids.Exists(g => length == 0 ? g.Index < index && index < g.Index + g.Length : g.Index < index + length && index < g.Index + g.Length);

    /// <summary><paramref name="text"/> with its JSON string escapes decoded, as the leakage check reads it.</summary>
    public static string Decode(string text) => DecodeJsonEscapes(text).Decoded;

    // A pattern can match inside a pseudonym (e.g. the e-mail pattern inside mail…@example.invalid is the pseudonym itself).
    private static bool InsidePseudonym(string text, int index, int length, Func<string, bool> isPseudonym)
    {
        var start = index;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }

        var end = index + length;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        var word = text[start..end].Trim('<', '>', '(', ')', '[', ']', ',', ';', '.', '"', '\'', ':');
        if (isPseudonym(word))
        {
            return true;
        }

        // The run of letters and digits around the match (inside JSON there is no whitespace around a word): a phone
        // pseudonym whose token is all digits (phone33533359) holds an eight-digit run.
        start = index;
        while (start > 0 && char.IsLetterOrDigit(text[start - 1]))
        {
            start--;
        }

        end = index + length;
        while (end < text.Length && char.IsLetterOrDigit(text[end]))
        {
            end++;
        }

        return Enumerable.Range(index, length).All(i => char.IsLetterOrDigit(text[i])) && isPseudonym(text[start..end]);
    }

    /// <summary>
    /// The decoded text plus, per decoded character, its start and end in <paramref name="text"/> (both null when nothing
    /// was escaped): a span [i, i + n) of the decoded text is [Starts[i], Ends[i + n - 1]) of the original.
    /// </summary>
    public static (string Decoded, int[]? Starts, int[]? Ends) DecodeJsonEscapes(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal))
        {
            return (text, null, null);
        }

        var decoded = new StringBuilder(text.Length);
        var starts = new List<int>(text.Length);
        var ends = new List<int>(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var (c, width) = text[i] == '\\' && i + 1 < text.Length ? Escape(text, i) : (text[i], 1);
            decoded.Append(c);
            starts.Add(i);
            ends.Add(i + width);
            i += width;
        }

        return (decoded.ToString(), starts.ToArray(), ends.ToArray());
    }

    private static (char Char, int Width) Escape(string text, int i) => text[i + 1] switch
    {
        '"' or '\\' or '/' => (text[i + 1], 2),
        'b' => ('\b', 2),
        'f' => ('\f', 2),
        'n' => ('\n', 2),
        'r' => ('\r', 2),
        't' => ('\t', 2),
        'u' when i + 6 <= text.Length && int.TryParse(text.AsSpan(i + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code) => ((char)code, 6),
        _ => ('\\', 1),
    };

    [GeneratedRegex(@"(?<![\p{L}\p{N}_])[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(?![\p{L}\p{N}_])", RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])\d{9,}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex LongNumberPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}_@.])@(?<name>(?=[A-Za-z0-9_.]*[A-Za-z_])[A-Za-z0-9_.]{2,32})(?![\p{L}\p{N}_])", RegexOptions.CultureInvariant)]
    private static partial Regex HandlePattern();

    // The scheme starts a word (a letter after an escape such as \n counts as a start), userinfo (user:pw@) is skipped.
    [GeneratedRegex(@"(?<!(?<!\\)\p{L})[A-Za-z]{2,10}://(?:[^\s/@<>""'\\]+@)?(?<host>[\p{L}\p{N}.\-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HostPattern();
}
