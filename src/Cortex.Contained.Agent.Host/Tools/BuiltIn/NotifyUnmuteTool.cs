using System.Text.Json;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary><c>notify_unmute</c>: removes a mute rule. Same authority as <see cref="NotifyMuteTool"/>.</summary>
internal sealed class NotifyUnmuteTool : IAgentTool
{
    private readonly NotifyMuteService mutes;

    public NotifyUnmuteTool(NotifyMuteService mutes)
    {
        this.mutes = mutes;
    }

    /// <inheritdoc />
    public string Name => "notify_unmute";

    /// <inheritdoc />
    public string Description => "Remove a notification mute rule (mr_… id from notify_mutes_list) when the owner wants those notifications again.";

    /// <inheritdoc />
    public string ParametersSchema => """{"type":"object","properties":{"ruleId":{"type":"string"}},"required":["ruleId"]}""";

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!NotifyMuteTool.IsOwnerTurn(context))
        {
            return AgentToolResult.Fail("notify_unmute only works while answering the owner's own message.");
        }

        string? ruleId;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            ruleId = document.RootElement.TryGetProperty("ruleId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException ex)
        {
            return AgentToolResult.Fail($"Invalid JSON arguments: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return AgentToolResult.Fail("ruleId is required.");
        }

        return await this.mutes.RemoveAsync(ruleId.Trim(), MuteCreators.Chat, cancellationToken).ConfigureAwait(false)
            ? AgentToolResult.Ok($"Removed mute rule {ruleId.Trim()}.")
            : AgentToolResult.Fail($"No mute rule {ruleId.Trim()}.");
    }
}
