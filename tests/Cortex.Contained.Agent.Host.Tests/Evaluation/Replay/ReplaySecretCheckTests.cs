using Cortex.Contained.Agent.Host.Evaluation.Replay;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

/// <summary>
/// Parity table of <c>ReplaySecretCheck</c> with the working-memory feature's <c>WorkingMemorySecretCheck</c> (ported
/// verbatim from its test class). Synthetic tokens are built by concatenation: no contiguous real-format key literal.
/// </summary>
public sealed class ReplaySecretCheckTests
{
    private static readonly string[] AllowedTexts =
    [
        "Reviewing PR https://github.com/yury-opolev/cortex-agent/pull/12",
        "Waiting for @alice to reply",
        "Working on feat/working-memory branch, plan 2026-12-05-working-memory.md",
        "Parcel tracking 123456789 arriving Tuesday",
        "Parcel tracking 1234567890123 arriving Tuesday",
        "email from bob@example.org",
        "dentist at +33 6 12 34 56 78",
        "call +33612345678 back",
        "run id 3f2504e0-4f89-11d3-9a0c-0305e82c3301 failed",
        "Azure deploy v0.2.367 healthy, commit 9fceb02d0ae598e95dc970b74767f19372d61af7",
        "image digest sha256:" + new string('a', 64),
        "Debugging the very-long-feature-branch-name-for-the-working-memory-reflector-tests",
        "The token expires tomorrow; password reset email is pending",
        "https://example.org/docs?page=2&sort=asc",
        "https://github.com/yury-opolev/cortex-agent/commit/9fceb02d0ae598e95dc970b74767f19372d61af7",
        "https://github.com/yury-opolev/cortex-agent/blob/9fceb02d0ae598e95dc970b74767f19372d61af7/src/Program.cs",
        "https://github.com/yury-opolev/cortex-agent/compare/" + new string('a', 40) + "..." + new string('b', 40),
        "resourceGroups/rg2cortexprod/providers/Microsoft",
        "/subscriptions/3f2504e0-4f89-11d3-9a0c-0305e82c3301/resourceGroups/rg2cortexprod/providers/Microsoft.Web/sites/cortex2prod",
        "src/Cortex2/WorkingMemory2/Agent2/Context2/Digest2/StateSnapshotBuilder2/Renderer2",
        "token: expired",
        "refresh-token: bug in auth flow",
        "apiKey: rotated yesterday",
        "password: reset pending",
        "secret = sharing is caring",
        "meeting at 12:30 with room 4",
        "ratio 1234567890:3 done",
        "user 12345678 asked: how are you",
    ];

    private static readonly string[] SecretTexts =
    [
        "key is sk-" + "test" + "A1b2C3d4E5f6G7h8I9j0K1l2",
        "token gh" + "p_" + "A1b2C3d4E5f6G7h8I9j0K1l2M3n4",
        "slack xo" + "xb-" + "123456789012-abcdefghij",
        "aws AK" + "IA" + "ABCDEFGHIJKLMNOP",
        "jwt " + "eyJ" + "hbGciOiJIUzI1NiJ9" + "." + "eyJ" + "zdWIiOiIxMjM0In0" + "." + "abcDEF123_-xyz",
        "-----BEGIN " + "RSA PRIVATE KEY-----",
        "blob " + string.Concat(Enumerable.Repeat("A1", 30)),
        "hex " + new string('c', 47) + "9",
        "password=hunter2x",
        "api_key: abc123",
        "the password is hunter22",
        "https://u:p@host/x",
        "https://h/x?token=abc123def",
        "https://h/x?a=1&api_key=abc123def",
        "https://h/x?signature=abc123def",
        "aws secret Zk9mQ2xT7vLpB4nC8dRf" + "/" + "H3jW6sYe1uGa5oIt0Kb2",
        "aws secret " + "Zk9mQ2xT7v" + "/" + "LpB4nC8dRf" + "/" + "H3jW6sYe1u" + "/" + "Ga5oIt0KbQ",
        "azure key " + string.Concat(Enumerable.Repeat("Qx7/Lm2pZk9", 8)) + "==",
        "DefaultEndpointsProtocol=https;AccountName=cortexprod;AccountKey=" + string.Concat(Enumerable.Repeat("Qx7/Lm2pZk9", 8)) + "==;EndpointSuffix=core.windows.net",
        "AccountKey=" + string.Concat(Enumerable.Repeat("Qx7/Lm2pZk9", 8)) + ";BlobEndpoint=https://cortexprod.blob.core.windows.net/",
        "token: s3cr3t!",
        "secret=Tr0ub4dor3",
        "refresh-token: xk39dj2q",
        "password=\"hunter2x\"",
        "bot " + "M" + new string('A', 12) + new string('7', 11) + "." + "Xy12Zq" + "." + new string('b', 14) + new string('9', 13),
        "telegram " + new string('1', 9) + ":" + "AAH" + new string('x', 16) + new string('7', 16),
        "stripe " + "sk_" + "live_" + "A1b2C3d4E5f6G7h8I9j0K1",
        "stripe " + "rk_" + "test_" + "A1b2C3d4E5f6G7h8I9j0K1",
    ];

    public static IEnumerable<object[]> Allowed() => AllowedTexts.Select(t => new object[] { t });

    public static IEnumerable<object[]> Secrets() => SecretTexts.Select(t => new object[] { t });

    [Fact]
    public void HasSecret_LongWhitespaceAfterAKeyword_CompletesFastAndNeverThrows()
    {
        var spaces = new string(' ', 20_000);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var results = new[]
        {
            ReplaySecretCheck.HasSecret("the password is" + spaces + "ok"),
            ReplaySecretCheck.HasSecret("token" + spaces + "x"),
            ReplaySecretCheck.HasSecret("the password is" + spaces),
            ReplaySecretCheck.HasSecret("secret was" + spaces + "\n" + spaces),
        };

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"took {started.Elapsed}");
        Assert.All(results, Assert.False);
    }

    [Theory]
    [InlineData("the password is = hunter22")]
    [InlineData("the password was: hunter22")]
    [InlineData("password is   =   hunter22")]
    public void HasSecret_KeywordIsThenSeparator_IsStillBlocked(string text)
    {
        Assert.True(ReplaySecretCheck.HasSecret(text));
    }

    [Theory]
    [MemberData(nameof(Allowed))]
    public void HasSecret_OrdinaryText_IsAllowed(string text)
    {
        Assert.False(ReplaySecretCheck.HasSecret(text));
    }

    [Theory]
    [MemberData(nameof(Secrets))]
    public void HasSecret_RealSecretShapes_AreBlocked(string text)
    {
        Assert.True(ReplaySecretCheck.HasSecret(text));
    }
}
