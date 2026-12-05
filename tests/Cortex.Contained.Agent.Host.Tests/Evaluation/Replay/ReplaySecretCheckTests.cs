using Cortex.Contained.Agent.Host.Evaluation.Replay;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplaySecretCheckTests
{
    // Synthetic tokens are built by concatenation so no real-format example key sits in the source.
    private static readonly string Hex64 = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));
    private static readonly string Base64Blob = "Qk9HVVNiYXNlNjRCbG9i" + "MTIzNDU2Nzg5MEFCQ0RFRkdISUpLTE1O" + "T1BRUlNUVVZXWFla";

    public static TheoryData<string> Secrets() => new()
    {
        "sk-" + new string('A', 12) + new string('b', 12),
        "sk-ant-" + "api03-" + new string('x', 24),
        "ghp_" + new string('a', 10) + new string('B', 10),
        "github_pat_" + new string('1', 12) + "_" + new string('z', 20),
        "xoxb-" + "1234567890-" + "abcdefghij",
        "AKIA" + "ABCDEFGHIJKLMNOP",
        "eyJ" + "hbGciOiJIUzI1NiJ9" + "." + "eyJzdWIiOiIxMjM0NTY3ODkwIn0" + "." + "abcdefghijk123456",
        "-----BEGIN RSA PRIVATE" + " KEY-----",
        Hex64,
        Base64Blob,
        "api_key=" + "abcd1234",
        "password: " + "hunter22",
        "the config has \"token\": \"" + "abc12345\"",
        "https://" + "user:pw0rd" + "@example.com/repo",
        "https://example.com/x?token=" + "abcd1234",
        "https://example.com/x?a=1&sig=" + "abcd1234",
    };

    public static TheoryData<string> Harmless() => new()
    {
        "see https://example.com/docs/page?id=7#top",
        "mail anna@example.com about it",
        "ping @yurio on discord",
        "call +49 170 1234567 or 4915112345678",
        "order 12345678901234567890",
        "request id 3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        "deployed v0.2.367 build 4821",
        "commit 9c976910bf71b6b4c0eededecff086e45a23677d is live",
        "branch feat/replay-eval-working-memory-notes",
        "file src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayWindow.cs changed",
        "the pin is 4821 on the locker",
        "the token expired yesterday",
    };

    [Theory]
    [MemberData(nameof(Secrets))]
    public void HasSecret_RealSecretShapes_AreBlocked(string text)
    {
        Assert.True(ReplaySecretCheck.HasSecret("note: " + text + " end"));
    }

    [Theory]
    [MemberData(nameof(Harmless))]
    public void HasSecret_UrlsEmailsHandlesNumbersAndIdentifiers_AreKept(string text)
    {
        Assert.False(ReplaySecretCheck.HasSecret(text));
    }
}
