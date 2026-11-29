using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Cortex.Contained.Contracts.SystemPrompt;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Pure validator for <see cref="SystemPromptConfig"/>. Blocks unknown placeholders and
/// oversized fields; warns on missing recommended placeholders.
/// </summary>
public static partial class SystemPromptValidator
{
    [GeneratedRegex(@"\{\{([^{}]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    /// <summary>Validate the configuration.</summary>
    public static SystemPromptValidationResult Validate(SystemPromptConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var result = new SystemPromptValidationResult();

        ValidateTemplate(result, "MainTemplate", config.MainTemplate,
            SystemPromptPlaceholders.Main, SystemPromptPlaceholders.MainRecommended, SystemPromptPlaceholders.MainDeprecated);
        ValidateTemplate(result, "SubagentTemplate", config.SubagentTemplate,
            SystemPromptPlaceholders.Subagent, SystemPromptPlaceholders.SubagentRecommended, FrozenSet<string>.Empty);

        CheckSegmentCap(result, "VoiceMode", config.VoiceMode);
        CheckSegmentCap(result, "CodingRelay", config.CodingRelay);
        CheckSegmentCap(result, "CodingRelayAutonomous", config.CodingRelayAutonomous);
        CheckSegmentCap(result, "SubagentInstructions", config.SubagentInstructions);

        result.IsValid = result.Errors.Count == 0;
        return result;
    }

    private static void ValidateTemplate(
        SystemPromptValidationResult result, string field, string template,
        FrozenSet<string> allowed, string[] recommended, FrozenSet<string> deprecated)
    {
        if (template.Length > SystemPromptPlaceholders.TemplateMaxChars)
        {
            result.Errors.Add($"{field} exceeds {SystemPromptPlaceholders.TemplateMaxChars} characters.");
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in PlaceholderRegex().Matches(template))
        {
            var name = m.Groups[1].Value;
            if (allowed.Contains(name))
            {
                used.Add(name);
            }
            else
            {
                result.Errors.Add($"{field} uses unknown placeholder {{{{{name}}}}}.");
            }
        }

        foreach (var name in recommended)
        {
            if (!used.Contains(name))
            {
                result.Warnings.Add($"{field} is missing recommended placeholder {{{{{name}}}}}.");
            }
        }

        foreach (var name in used.Where(deprecated.Contains).Order(StringComparer.Ordinal))
        {
            result.Warnings.Add($"{field} uses deprecated placeholder {{{{{name}}}}}: now shown in the per-turn state snapshot.");
        }
    }

    private static void CheckSegmentCap(SystemPromptValidationResult result, string field, string value)
    {
        if (value.Length > SystemPromptPlaceholders.SegmentMaxChars)
        {
            result.Errors.Add($"{field} exceeds {SystemPromptPlaceholders.SegmentMaxChars} characters.");
        }
    }
}
