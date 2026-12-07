using Cortex.Contained.Agent.Host.MemoryIndex;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class MemoryIndexValidatorTests
{
    private const string SpecExample = "- Health & training: gym programme, rest timers, weight log, sleep tracking\n- Food: meal plans, coffee habits\n- Work: cortex-agent, deploy routine";

    private static MemoryIndexValidation Validate(string output, int memoryCount = 5, string? finishReason = "stop") =>
        MemoryIndexValidator.Validate(output, memoryCount, 30_000, finishReason);

    [Fact]
    public void Validate_SpecExample_IsValidAndWhole()
    {
        var result = Validate(SpecExample);

        Assert.True(result.IsValid);
        Assert.Null(result.Rule);
        Assert.Equal(SpecExample, result.Content);
    }

    [Fact]
    public void Validate_LongIndexUnderTheGuard_IsKeptWhole()
    {
        var output = string.Join('\n', Enumerable.Range(0, 600).Select(i => "- Topic " + new string((char)('a' + (i % 26)), 1 + (i / 26)) + ": alpha, beta, gamma"));

        var result = Validate(output);

        Assert.InRange(output.Length, 20_000, 30_000);
        Assert.True(result.IsValid);
        Assert.Equal(output, result.Content);
    }

    [Fact]
    public void Normalize_DropsAWrappingFenceAndBlankLines_AndTrims()
    {
        var output = "```markdown\r\n  - Health: gym programme  \r\n\r\n- Food: coffee habits\r\n```\r\n";

        Assert.Equal("- Health: gym programme\n- Food: coffee habits", MemoryIndexValidator.Normalize(output));
        Assert.Equal("- Health: gym programme\n- Food: coffee habits", Validate(output).Content);
    }

    [Theory]
    [InlineData("Health: gym programme")]
    [InlineData("- Health gym programme")]
    [InlineData("- : gym programme")]
    [InlineData("- Health:   ")]
    [InlineData("* Health: gym programme")]
    [InlineData("## Index\n- Health: gym programme")]
    [InlineData("- Health: gym programme\nThe owner mostly trains in the morning.")]
    public void Validate_BadLineShape_IsRejected(string output)
    {
        var result = Validate(output);

        Assert.False(result.IsValid);
        Assert.Equal(MemoryIndexRules.LineShape, result.Rule);
    }

    [Theory]
    [InlineData("- Health: 5k runs, rest timers")]
    [InlineData("- Gaming: PS5, Windows 11")]
    [InlineData("- Work: release v\u0663")]
    public void Validate_Digits_AreRejected(string output)
    {
        Assert.Equal(MemoryIndexRules.Digits, Validate(output).Rule);
    }

    [Theory]
    [InlineData("- Security: password manager")]
    [InlineData("- Budget: token budget, cost tracking")]
    [InlineData("- Events: secret santa, gift lists")]
    [InlineData("- Social: @annasmith")]
    [InlineData("- Links: https://grafana.internal")]
    public void Validate_HarmlessKeywordsThatLookLikeSecretProse_AreAccepted(string output)
    {
        var result = Validate(output);

        Assert.True(result.IsValid, result.Rule);
        Assert.Equal(output, result.Content);
    }

    [Theory]
    [InlineData("- Keys: sk_" + "live_" + "aBcDeFgHiJkLmNoPqRsT12")]
    [InlineData("- Links: https://user:" + "hunter22@grafana.internal")]
    [InlineData("- Accounts: password=" + "hunter2x!")]
    public void Validate_RealSecretShape_IsRejected_BeforeTheDigitRule(string output)
    {
        Assert.Equal(MemoryIndexRules.Secret, Validate(output).Rule);
    }

    [Fact]
    public void Validate_OverTheRunawayGuard_IsRejectedNotTruncated()
    {
        var result = Validate("- Health: " + new string('a', 30_000));

        Assert.Equal(MemoryIndexRules.Runaway, result.Rule);
        Assert.Equal(string.Empty, result.Content);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("max_tokens")]
    [InlineData("LENGTH")]
    public void Validate_CutAtTheTokenLimit_IsRejected(string finishReason)
    {
        Assert.Equal(MemoryIndexRules.Truncated, Validate("- Health: gym programme, rest", finishReason: finishReason).Rule);
    }

    [Fact]
    public void Validate_EmptyWithMemories_IsRejected()
    {
        Assert.Equal(MemoryIndexRules.Empty, Validate(" \n ```\n```\n", memoryCount: 3).Rule);
    }

    [Fact]
    public void Validate_EmptyWithoutMemories_IsValid()
    {
        var result = Validate("  ", memoryCount: 0, finishReason: null);

        Assert.True(result.IsValid);
        Assert.Equal(string.Empty, result.Content);
    }
}
