namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Which fields of the system-prompt configuration an update changed (for the audit log).</summary>
internal static class SystemPromptConfigDiff
{
    /// <summary>
    /// Compares the old and new system-prompt configs field-by-field for the audit log.
    /// Returns a comma-separated list of changed field names, or "none" if identical.
    /// </summary>
    public static string ChangedFields(
        Contracts.SystemPrompt.SystemPromptConfig oldConfig, Contracts.SystemPrompt.SystemPromptConfig newConfig)
    {
        var changed = new List<string>();
        if (!string.Equals(oldConfig.MainTemplate, newConfig.MainTemplate, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.MainTemplate));
        }

        if (!string.Equals(oldConfig.SubagentTemplate, newConfig.SubagentTemplate, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentTemplate));
        }

        if (!string.Equals(oldConfig.VoiceMode, newConfig.VoiceMode, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.VoiceMode));
        }

        if (!string.Equals(oldConfig.CodingRelay, newConfig.CodingRelay, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelay));
        }

        if (!string.Equals(oldConfig.CodingRelayAutonomous, newConfig.CodingRelayAutonomous, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelayAutonomous));
        }

        if (!string.Equals(oldConfig.SubagentInstructions, newConfig.SubagentInstructions, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentInstructions));
        }

        return changed.Count > 0 ? string.Join(",", changed) : "none";
    }
}
