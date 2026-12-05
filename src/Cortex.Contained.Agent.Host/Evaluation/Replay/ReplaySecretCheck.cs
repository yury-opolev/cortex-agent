using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// The "narrow" secret rule for working-memory text (owner decision): block only real secret shapes — provider
/// key/token formats (sk-…, ghp_…, github_pat_…, xox…, AKIA…, glpat-…, JWTs, PEM private keys), long hex (more than a
/// 40-character commit hash) and base64 blobs, <c>password/token/api_key/secret = value</c> pairs, and credentialed
/// URLs (<c>user:pass@host</c> or token/key/secret/sig query parameters). Plain URLs, @handles, emails, phone and long
/// numbers, branch and file names, GUIDs, versions and commit hashes stay. Same semantics as the working-memory
/// feature's <c>WorkingMemorySecretCheck</c>, which replaces this class once that feature is merged (Task 18). Unlike
/// <c>VerifyText.HasSecretShape</c> (long-term memory, strict), it does not touch the long-term memory rules.
/// </summary>
internal static partial class ReplaySecretCheck
{
    public static bool HasSecret(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ProviderToken().IsMatch(text)
            || Jwt().IsMatch(text)
            || LongHex().IsMatch(text)
            || LongBase64().IsMatch(text)
            || KeyValueSecret().IsMatch(text)
            || CredentialedUrl().IsMatch(text)
            || SecretQueryParameter().IsMatch(text);
    }

    [GeneratedRegex(
        @"(?:\bsk-(?:ant-|proj-)?[A-Za-z0-9_\-]{20,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,}|glpat-[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{30,}|(?:AKIA|ASIA)[0-9A-Z]{12,}|-----BEGIN[A-Z ]*PRIVATE KEY-----)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex ProviderToken();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Jwt();

    // More than a full commit hash (40 hex characters): sha256 digests and long hex keys.
    [GeneratedRegex(@"(?<![A-Za-z0-9])[0-9a-fA-F]{41,}(?![A-Za-z0-9])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex LongHex();

    // 40+ base64 characters with upper, lower and a digit: a path or a branch name has separators or no such mix.
    [GeneratedRegex(
        @"(?<![A-Za-z0-9+/_.\-])(?=[A-Za-z0-9+/]*[A-Z])(?=[A-Za-z0-9+/]*[a-z])(?=[A-Za-z0-9+/]*\d)[A-Za-z0-9+/]{40,}={0,3}(?![A-Za-z0-9+/])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex LongBase64();

    [GeneratedRegex(
        @"\b(?:password|passwd|passphrase|token|api[_\-]?key|apikey|secret|client[_\-]?secret|access[_\-]?key|credential)s?[""']?\s*[=:]\s*[""']?[^\s""',;]{4,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex KeyValueSecret();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://[^\s/@:]+:[^\s/@]+@", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex CredentialedUrl();

    [GeneratedRegex(
        @"://\S*[?&;](?:token|access_token|auth|key|api_key|apikey|secret|sig|signature|password|pwd)=[^&\s#]{3,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex SecretQueryParameter();
}
