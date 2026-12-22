using System.Text.Json;
using Cortex.Contained.Contracts.SystemPrompt;

namespace Cortex.Contained.Contracts.Tests;

public class SystemPromptConfigTests
{
    [Fact]
    public void Defaults_Create_PopulatesAllFieldsFromDefaults()
    {
        var config = SystemPromptDefaults.Create();

        Assert.Equal(SystemPromptDefaults.MainTemplate, config.MainTemplate);
        Assert.Equal(SystemPromptDefaults.SubagentTemplate, config.SubagentTemplate);
        Assert.Equal(SystemPromptDefaults.VoiceMode, config.VoiceMode);
        Assert.Equal(SystemPromptDefaults.CodingRelay, config.CodingRelay);
        Assert.Equal(SystemPromptDefaults.CodingRelayAutonomous, config.CodingRelayAutonomous);
        Assert.Equal(SystemPromptDefaults.SubagentInstructions, config.SubagentInstructions);
    }

    [Fact]
    public void VoiceMode_AddsSpeakBeforeToolsRuleToThePreviousDefault()
    {
        Assert.StartsWith(SystemPromptDefaults.PreviousVoiceMode, SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.Contains("7. SPEAK BEFORE TOOLS", SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.Contains("Logging that", SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.Contains("\"Sure!\"", SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.DoesNotContain("SPEAK BEFORE TOOLS", SystemPromptDefaults.PreviousVoiceMode, StringComparison.Ordinal);
    }

    [Fact]
    public void MainTemplate_ContainsAllMainPlaceholders()
    {
        foreach (var name in SystemPromptPlaceholders.Main.Except(SystemPromptPlaceholders.MainDeprecated))
        {
            Assert.Contains("{{" + name + "}}", SystemPromptDefaults.MainTemplate, StringComparison.Ordinal);
        }

        // The context compiler replaced these on purpose; the default template must not carry them.
        foreach (var name in SystemPromptPlaceholders.MainDeprecated)
        {
            Assert.DoesNotContain("{{" + name + "}}", SystemPromptDefaults.MainTemplate, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SubagentTemplate_ContainsInstructionsPlaceholder()
    {
        Assert.Contains("{{instructions}}", SystemPromptDefaults.SubagentTemplate, StringComparison.Ordinal);
    }

    [Fact]
    public void SubagentTemplate_ContainsCodingRelayPlaceholder()
    {
        Assert.Contains("{{coding_relay}}", SystemPromptDefaults.SubagentTemplate, StringComparison.Ordinal);
    }

    [Fact]
    public void SubagentInstructions_UsesLfNotCrlf()
    {
        Assert.DoesNotContain("\r", SystemPromptDefaults.SubagentInstructions, StringComparison.Ordinal);
        Assert.EndsWith("\n", SystemPromptDefaults.SubagentInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public void CodingRelayAutonomous_UsesLfNotCrlf()
    {
        Assert.DoesNotContain("\r", SystemPromptDefaults.CodingRelayAutonomous, StringComparison.Ordinal);
        Assert.EndsWith("\n", SystemPromptDefaults.CodingRelayAutonomous, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialization_UsesCamelCaseNamedProperties_NoItem1()
    {
        var config = SystemPromptDefaults.Create();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var json = JsonSerializer.Serialize(config, options);

        Assert.Contains("\"mainTemplate\"", json, StringComparison.Ordinal);
        Assert.Contains("\"subagentTemplate\"", json, StringComparison.Ordinal);
        Assert.Contains("\"voiceMode\"", json, StringComparison.Ordinal);
        Assert.Contains("\"codingRelayAutonomous\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Item1", json, StringComparison.Ordinal);

        var roundTrip = JsonSerializer.Deserialize<SystemPromptConfig>(json, options)!;
        Assert.Equal(config.CodingRelay, roundTrip.CodingRelay);
        Assert.Equal(config.CodingRelayAutonomous, roundTrip.CodingRelayAutonomous);
    }
}
