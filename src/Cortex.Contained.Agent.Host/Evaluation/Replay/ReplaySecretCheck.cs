using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// The secret filter for replayed working-memory text, semantically identical to the working-memory feature's
/// <c>WorkingMemorySecretCheck</c> (rules copied verbatim, the redactor's provider-token patterns inlined; parity is
/// pinned by <c>ReplaySecretCheckTests</c>, ported from that class's tests). Deliberately narrower than the long-term
/// memory guard (<c>VerifyText.HasSecretShape</c>): URLs, @handles, e-mails, phone numbers, long numbers, branch and
/// file names, GUIDs, version strings and commit hashes are normal content. Only real secret shapes block: known
/// provider key/token formats, JWTs, <c>password=…</c> / "the password is …" assignments whose value looks like a
/// secret (6+ characters with a digit or a symbol; plain words do not count), URLs that carry credentials, and long
/// base64/hex blobs (git object ids of 40 or 64 hex digits excepted). Replaced by <c>WorkingMemorySecretCheck</c>
/// once that feature is merged (plan Task 18).
/// </summary>
internal static partial class ReplaySecretCheck
{
    // Symbols that make a value look like a password rather than a word (hyphen, underscore and dot do not count).
    private const string Symbols = "!@#$%^&*+=~|\\<>?/";

    /// <summary>True when <paramref name="text"/> holds a real secret shape.</summary>
    public static bool HasSecret(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return HasProviderTokenShape(text)
            || Jwt().IsMatch(text)
            || BotAndPaymentTokens().IsMatch(text)
            || HasSecretAssignment(text)
            || UrlUserInfo().IsMatch(text)
            || UrlSecretParameter().IsMatch(text)
            || HasBlob(text);
    }

    // Inlined from SensitiveDataRedactor.HasProviderTokenShape (the redactor's ApiKeyPrefixPattern and ProviderTokenPattern).
    private static bool HasProviderTokenShape(string text) =>
        !string.IsNullOrEmpty(text) && (ApiKeyPrefix().IsMatch(text) || ProviderToken().IsMatch(text));

    // "password=hunter2x", "token: s3cr3t!", "the password is hunter22": a secret keyword, an explicit separator and a
    // secret-looking value. Plain words ("token: expired", "apiKey: rotated yesterday") are notes, not secrets.
    private static bool HasSecretAssignment(string text)
    {
        foreach (Match match in SecretAssignment().Matches(text))
        {
            if (LooksLikeSecretValue(match.Groups["value"].Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeSecretValue(string raw)
    {
        var value = raw.Trim('"', '\'', '`', '(', ')', '[', ']').TrimEnd('.', ',', ';', ':');
        return value.Length >= 6 && value.Any(c => char.IsAsciiDigit(c) || Symbols.Contains(c, StringComparison.Ordinal));
    }

    // A URL or a path with 3+ slashes is judged per "/" segment (a commit URL or an Azure resource path is not one blob);
    // other tokens are judged whole, so a slash-bearing base64 secret (an AWS secret key) is still caught.
    private static bool HasBlob(string text)
    {
        foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var pathLike = token.Contains("://", StringComparison.Ordinal) || token.Count(c => c == '/') >= 3;
            if (pathLike ? token.Split('/').Any(HasBlobRun) : HasBlobRun(token))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasBlobRun(string text)
    {
        foreach (Match match in Blob().Matches(text))
        {
            var value = match.Value.TrimEnd('=');
            if (!value.Any(char.IsAsciiDigit) || !value.Any(char.IsAsciiLetter))
            {
                continue;
            }

            if (value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    // Common API key prefixes: sk-..., sk-ant-..., key-... (at least 20 chars total)
    [GeneratedRegex(@"\b(?:sk-[a-zA-Z0-9_\-]{20,}|sk-ant-[a-zA-Z0-9_\-]{20,}|key-[a-zA-Z0-9_\-]{20,})\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex ApiKeyPrefix();

    // Provider token shapes: GitHub, Slack, GitLab, Google, AWS, PEM private-key header.
    [GeneratedRegex(
        @"(?:gh[pousr]_[A-Za-z0-9]{16,}|xox[baprs]-[A-Za-z0-9\-]{10,}|glpat-[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{30,}|(?:AKIA|ASIA)[0-9A-Z]{12,}|-----BEGIN[A-Z ]*PRIVATE KEY-----)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex ProviderToken();

    // Discord bot tokens (id.timestamp.hmac), Telegram bot tokens (id:35 chars) and Stripe secret/restricted keys.
    [GeneratedRegex(@"[MN][A-Za-z\d_\-]{23,27}\.[\w\-]{6}\.[\w\-]{27,38}|\b\d{8,10}:[A-Za-z0-9_\-]{35}\b|\b[rs]k_(?:live|test)_[A-Za-z0-9]{20,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex BotAndPaymentTokens();

    // Three base64url segments, the first two starting like a JSON object ("eyJ").
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{4,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Jwt();

    // A keyword (singular or plural), then "=" / ":" or "is" / "was", then one token.
    [GeneratedRegex(@"\b(?:api[_\-]?key|token|secret|password|passwd|pwd|passphrase|passcode|credential)s?\b(?:\s*[=:]|\s+(?:is|was)\b\s*[=:]?)\s*(?<value>\S+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SecretAssignment();

    // https://user:pass@host
    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://[^\s/@:?#]+:[^\s/@?#]+@", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex UrlUserInfo();

    // …?token=abc, …&api_key=abc, …&signature=abc
    [GeneratedRegex(@"[?&](?:access[_\-]?token|auth[_\-]?token|token|api[_\-]?key|apikey|key|secret|client[_\-]?secret|password|passwd|pwd|signature|sig|x-amz-signature)=[^&\s]{3,}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex UrlSecretParameter();

    // Long base64/hex runs (40+).
    [GeneratedRegex(@"[A-Za-z0-9+/]{40,}={0,3}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Blob();
}
