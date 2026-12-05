using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemorySecretCheckTests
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
    ];

    public static IEnumerable<object[]> Allowed() => AllowedTexts.Select(t => new object[] { t });

    public static IEnumerable<object[]> Secrets() => SecretTexts.Select(t => new object[] { t });

    [Theory]
    [MemberData(nameof(Allowed))]
    public void HasSecret_OrdinaryText_IsAllowed(string text)
    {
        Assert.False(WorkingMemorySecretCheck.HasSecret(text));
    }

    [Theory]
    [MemberData(nameof(Secrets))]
    public void HasSecret_RealSecretShapes_AreBlocked(string text)
    {
        Assert.True(WorkingMemorySecretCheck.HasSecret(text));
    }
}
