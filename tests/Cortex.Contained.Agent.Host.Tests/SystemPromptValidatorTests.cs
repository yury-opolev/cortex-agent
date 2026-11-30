using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Contracts.SystemPrompt;

namespace Cortex.Contained.Agent.Host.Tests;

public class SystemPromptValidatorTests
{
    [Fact]
    public void Validate_Defaults_IsValidNoErrors()
    {
        var result = SystemPromptValidator.Validate(SystemPromptDefaults.Create());

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Validate_UnknownPlaceholder_IsError()
    {
        var config = SystemPromptDefaults.Create();
        config.MainTemplate = "{{personality}} {{bogus_thing}}";

        var result = SystemPromptValidator.Validate(config);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("bogus_thing", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_SubagentTemplateWithCodingRelay_IsValid()
    {
        var config = SystemPromptDefaults.Create();
        config.SubagentTemplate = "{{instructions}}{{coding_relay}}";

        var result = SystemPromptValidator.Validate(config);

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Validate_SubagentTemplateWithUnknownPlaceholder_IsError()
    {
        var config = SystemPromptDefaults.Create();
        config.SubagentTemplate = "{{instructions}}{{not_a_real_placeholder}}";

        var result = SystemPromptValidator.Validate(config);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("not_a_real_placeholder", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{{Self_Notes}}")]   // uppercase
    [InlineData("{{active-tasks}}")] // hyphen
    [InlineData("{{skill 1}}")]      // space
    [InlineData("{{bogus_thing}}")]  // valid syntax, unknown name
    public void Validate_MalformedOrUnknownPlaceholder_IsError(string strayToken)
    {
        var config = SystemPromptDefaults.Create();
        config.MainTemplate = "{{personality}} " + strayToken;

        var result = SystemPromptValidator.Validate(config);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("unknown placeholder", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_OverCap_IsError()
    {
        var config = SystemPromptDefaults.Create();
        config.CodingRelay = new string('x', SystemPromptPlaceholders.SegmentMaxChars + 1);

        var result = SystemPromptValidator.Validate(config);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("CodingRelay", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_CodingRelayAutonomousOverCap_IsError()
    {
        var config = SystemPromptDefaults.Create();
        config.CodingRelayAutonomous = new string('x', SystemPromptPlaceholders.SegmentMaxChars + 1);

        var result = SystemPromptValidator.Validate(config);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("CodingRelayAutonomous", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_MissingRecommended_IsWarningNotError()
    {
        var config = SystemPromptDefaults.Create();
        config.MainTemplate = "{{personality}} {{self_notes}} {{skills}}"; // no coding_relay

        var result = SystemPromptValidator.Validate(config);

        Assert.True(result.IsValid);
        Assert.Contains(result.Warnings, w => w.Contains("coding_relay", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_Defaults_HaveNoDeprecationWarning()
    {
        var result = SystemPromptValidator.Validate(SystemPromptDefaults.Create());

        Assert.DoesNotContain(result.Warnings, w => w.Contains("deprecated", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_MainTemplateWithActiveTasksAndPlans_WarnsButStaysValid()
    {
        var config = SystemPromptDefaults.Create();
        config.MainTemplate = SystemPromptDefaults.MainTemplate + "{{active_tasks}}{{active_plans}}";

        var result = SystemPromptValidator.Validate(config);

        Assert.True(result.IsValid);
        Assert.Contains(result.Warnings, w => w.Contains("{{active_tasks}}", StringComparison.Ordinal) && w.Contains("deprecated", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("{{active_plans}}", StringComparison.Ordinal) && w.Contains("deprecated", StringComparison.Ordinal));
    }
}
