using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Cortex.Contained.Agent.Host.Evaluation.Sanitising;
using Cortex.Contained.Contracts.Security;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Names of the memory_verify guards (step counter <c>blocked_&lt;guard&gt;</c>, metric tag <c>guard</c>).</summary>
public static class VerifyGuardNames
{
    /// <summary>Guard 1: no cited ref, or a cited ref that is not an owner message of the chunk.</summary>
    public const string Evidence = "evidence";

    /// <summary>Guard 2: the owner created or edited the memory.</summary>
    public const string OwnerEdit = "owner_edit";

    /// <summary>Guard 3: <c>wrong</c> for a memory not created from the chunk.</summary>
    public const string NotFromChunk = "not_from_chunk";

    /// <summary>Guard 4: newText missing, multi-line or longer than <see cref="VerifyJudge.MaxNewTextChars"/>.</summary>
    public const string BadText = "bad_text";

    /// <summary>Guard 4: newText equals the current content.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>Guard 4: a fact's newText does not start with <see cref="VerifyText.FactPrefix"/>.</summary>
    public const string NotDated = "not_dated";

    /// <summary>Guard 4: newText contains a secret-shaped token.</summary>
    public const string Secret = "secret";

    /// <summary>Guard 5: over <see cref="ConsolidationOptions.MaxVerifyChangesPerNight"/> (step counter <c>capped</c>).</summary>
    public const string NightlyCap = "nightly_cap";

    /// <summary>Guard 6: the memory changed, gained an owner edit or was quarantined since the judge saw it.</summary>
    public const string Stale = "stale";

    /// <summary>Guard 4: too little of newText's wording appears in the cited owner messages (<see cref="VerifyGrounding"/>).</summary>
    public const string UngroundedText = "ungrounded_text";

    /// <summary>Guard 3b: <c>wrong</c> for a memory created from the chunk but merged with other content since (its content no longer comes only from this chunk).</summary>
    public const string Merged = "merged";
}

/// <summary>Rules for a judge's replacement text (guard 4).</summary>
public static partial class VerifyText
{
    /// <summary>Every fact's replacement starts with this (a dated statement, not a copied early fact).</summary>
    public const string FactPrefix = "As of ";

    private static readonly IReadOnlySet<string> NoPublicHosts = FrozenSet<string>.Empty;

    /// <summary>The guard that rejects <paramref name="newText"/> for a memory of <paramref name="kind"/>, or null.</summary>
    public static string? Check(string? newText, string currentContent, string kind)
    {
        ArgumentNullException.ThrowIfNull(currentContent);
        if (string.IsNullOrWhiteSpace(newText)
            || newText.Length > VerifyJudge.MaxNewTextChars
            || newText.Contains('\n', StringComparison.Ordinal)
            || newText.Contains('\r', StringComparison.Ordinal))
        {
            return VerifyGuardNames.BadText;
        }

        if (string.Equals(newText.Trim(), currentContent.Trim(), StringComparison.Ordinal))
        {
            return VerifyGuardNames.Unchanged;
        }

        if (string.Equals(kind, VerifyKinds.Fact, StringComparison.Ordinal) && !newText.StartsWith(FactPrefix, StringComparison.Ordinal))
        {
            return VerifyGuardNames.NotDated;
        }

        return HasSecretShape(newText) ? VerifyGuardNames.Secret : null;
    }

    /// <summary>
    /// True when <paramref name="text"/> holds a secret-shaped token: anything the shared redactor would redact (keys,
    /// provider tokens, "password is …", long digit runs, long base64), anything the evaluation sanitiser's residual
    /// rules flag (personal identifiers, digit runs of 9+, handles, URL hosts), a long letters-and-digits token
    /// (<c>sk_live_…</c>, hex API keys) or a "key/code/pin is …" value with a digit. Over-blocking only leaves a memory
    /// unchanged, so the check errs on the strict side.
    /// </summary>
    public static bool HasSecretShape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return !string.Equals(SensitiveDataRedactor.Redact(text), text, StringComparison.Ordinal)
            || ResidualRules.Find(text, static _ => false, NoPublicHosts, decodeEscapes: false).Count > 0
            || LongMixedToken().IsMatch(text)
            || KeyValue().IsMatch(text);
    }

    // A whitespace-free run of 20+ token characters that contains both a letter and a digit.
    [GeneratedRegex(@"(?=[A-Za-z0-9_\-]*[A-Za-z])(?=[A-Za-z0-9_\-]*\d)[A-Za-z0-9_\-]{20,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex LongMixedToken();

    // "the key is X", "pin: X", "code = X" where X contains a digit.
    [GeneratedRegex(@"\b(?:key|pin|code|passcode)\b\s*(?:is|:|=)\s*\S*\d", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex KeyValue();
}

/// <summary>
/// Grounding of a replacement text in the owner's cited messages: after dropping a leading "As of &lt;date&gt;:", at
/// least <see cref="MinGroundedShare"/> of its meaningful words (lower-cased letters and digits, 3+ characters, not a
/// stopword) must occur in the cited messages. A trailing plural "s" is ignored on both sides; nothing else is
/// stemmed, so a loose paraphrase is blocked (the memory then stays as it is).
/// </summary>
public static partial class VerifyGrounding
{
    /// <summary>Required share of meaningful words found in the cited messages.</summary>
    public const double MinGroundedShare = 0.6;

    private static readonly FrozenSet<string> Stopwords = FrozenSet.ToFrozenSet(
        [
            "the", "and", "for", "with", "that", "this", "from", "was", "are", "has", "have", "had", "his", "her", "their",
            "its", "not", "but", "now", "also", "will", "would", "can", "owner", "user", "about", "than", "then", "into",
        ],
        StringComparer.Ordinal);

    /// <summary>True when <paramref name="newText"/> is grounded in <paramref name="citedMessages"/>.</summary>
    public static bool IsGrounded(string newText, IEnumerable<string> citedMessages)
    {
        ArgumentNullException.ThrowIfNull(newText);
        ArgumentNullException.ThrowIfNull(citedMessages);
        var words = Words(DatePrefix().Replace(newText, string.Empty)).ToList();
        if (words.Count == 0)
        {
            return false;
        }

        var cited = Words(string.Join(' ', citedMessages)).ToHashSet(StringComparer.Ordinal);
        return words.Count(cited.Contains) >= MinGroundedShare * words.Count;
    }

    /// <summary>True when <paramref name="newText"/> is grounded by words, and by meaning: its negations and numbers occur in <paramref name="citedMessages"/>.</summary>
    public static bool IsGroundedWithMeaning(string newText, IReadOnlyCollection<string> citedMessages)
    {
        ArgumentNullException.ThrowIfNull(newText);
        ArgumentNullException.ThrowIfNull(citedMessages);
        if (!IsGrounded(newText, citedMessages))
        {
            return false;
        }

        var body = DatePrefix().Replace(newText, string.Empty);
        var joined = string.Join(' ', citedMessages);
        if (HasNegation(body) && !HasNegation(joined))
        {
            return false;
        }

        var citedNumbers = Numbers(joined).ToHashSet(StringComparer.Ordinal);
        return Numbers(body).All(citedNumbers.Contains);
    }

    private static bool HasNegation(string text) =>
        NegationToken().Matches(text.ToLowerInvariant().Replace('’', '\''))
            .Any(m => NegationWords.Contains(m.Value) || m.Value.EndsWith("n't", StringComparison.Ordinal));

    private static IEnumerable<string> Numbers(string text) => NumberToken().Matches(text).Select(m => m.Value);

    private static readonly FrozenSet<string> NegationWords = FrozenSet.ToFrozenSet(
        ["not", "no", "never", "none", "without", "don't", "doesn't", "didn't", "won't", "can't", "isn't", "aren't", "wasn't"],
        StringComparer.Ordinal);

    [GeneratedRegex(@"[\p{L}']+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex NegationToken();

    [GeneratedRegex(@"\d+(?:\.\d+)?", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex NumberToken();

    private static IEnumerable<string> Words(string text) =>
        NonWord().Split(text.ToLowerInvariant())
            .Where(w => w.Length >= 3 && !Stopwords.Contains(w))
            .Select(w => w.Length > 3 && w.EndsWith('s') ? w[..^1] : w);

    [GeneratedRegex(@"^\s*As of [^:]*:\s*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex DatePrefix();

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex NonWord();
}

/// <summary>Deterministic change signal: a rewrite of an undated memory needs one of these phrases in a cited owner message.</summary>
public static partial class VerifyChangeSignal
{
    private static readonly string[] Phrases =
    [
        "from now on", "no longer", "not anymore", "any more", "anymore", "instead", "actually", "changed", "switched", "moved",
        "stopped", "started", "these days", "nowadays", "now i", "i now", "don't want", "do not want", "prefer",
    ];

    private static readonly Regex Pattern = new(
        @"\b(?:" + string.Join('|', Phrases.Select(p => Regex.Escape(p).Replace(@"\ ", @"\s+", StringComparison.Ordinal))) + @")\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    /// <summary>True when any of <paramref name="citedMessages"/> holds a change phrase.</summary>
    public static bool Present(IEnumerable<string> citedMessages)
    {
        ArgumentNullException.ThrowIfNull(citedMessages);
        return citedMessages.Any(m => Pattern.IsMatch(m.Replace('’', '\'')));
    }
}

/// <summary>Code-enforced memory_verify guards 1–4 (guard 5, the cap, and guard 6, the re-read, are applied at write time).</summary>
public static class VerifyGuards
{
    private static readonly TimeSpan MergeSlack = TimeSpan.FromSeconds(1);

    /// <summary>The guard that blocks <paramref name="verdict"/> on <paramref name="candidate"/>, or null when it may be applied.</summary>
    public static string? Check(VerifyVerdict verdict, VerifyCandidate candidate, IReadOnlyDictionary<string, RefOrigin> origins, IReadOnlyDictionary<string, string> ownerText)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(ownerText);
        if (verdict.Refs.Count == 0 || verdict.Refs.Any(r => !origins.TryGetValue(r, out var origin) || origin != RefOrigin.Owner))
        {
            return VerifyGuardNames.Evidence;
        }

        if (candidate.Memory.OwnerEdited)
        {
            return VerifyGuardNames.OwnerEdit;
        }

        if (string.Equals(verdict.Verdict, VerifyVerdicts.Wrong, StringComparison.Ordinal))
        {
            if (!candidate.FromChunk)
            {
                return VerifyGuardNames.NotFromChunk;
            }

            // Updated after creation (a merge or an earlier verify): the content is no longer only from this chunk.
            return candidate.Memory.UpdatedAt > candidate.Memory.CreatedAt + MergeSlack ? VerifyGuardNames.Merged : null;
        }

        return VerifyText.Check(verdict.NewText, candidate.Memory.Content, verdict.Kind)
            ?? (VerifyGrounding.IsGroundedWithMeaning(verdict.NewText!, [.. verdict.Refs.Where(ownerText.ContainsKey).Select(r => ownerText[r])]) ? null : VerifyGuardNames.UngroundedText);
    }
}
