using System.Collections.Frozen;
using System.Text.Json;
using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary>
/// <c>no_reply</c> (spec B2): ends the turn without sending anything. Always registered on the main runtime (a stable
/// tool list keeps the prompt cache warm). A directed turn records the outcome; a turn without a reply obligation
/// (session timer, scheduled task, follow-up) just ends silently — without it the model repeats the call until the
/// doom-loop guard fires. The optional note is validated by the schema but never stored or logged.
/// </summary>
internal sealed class NoReplyTool : IAgentTool
{
    private static readonly FrozenSet<string> Reasons = FrozenSet.ToFrozenSet(
        ["ack_only", "handled_by_action", "owner_asked_silence", "duplicate", "other"], StringComparer.Ordinal);

    /// <inheritdoc />
    public string Name => ReplyRule.NoReplyToolName;

    /// <inheritdoc />
    public string Description =>
        "End this turn WITHOUT sending anything. In a conversation with the owner use it only when their message truly needs no answer: "
        + "a plain acknowledgement, something you already handled with an action, or the owner asked you to stay quiet. "
        + "In a background run (timer, scheduled task, background-task completion) call it once when there is nothing to tell the owner. "
        + "The turn ends immediately: do not call it again. If you also write text in the same message in a conversation with the owner, the text is sent and this call is ignored.";

    /// <inheritdoc />
    public string ParametersSchema => """
        {"type":"object","properties":{
          "reason":{"type":"string","enum":["ack_only","handled_by_action","owner_asked_silence","duplicate","other"]},
          "note":{"type":"string","maxLength":120}
        },"required":["reason"]}
        """;

    /// <inheritdoc />
    public Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? reason;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            reason = document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("reason", out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException ex)
        {
            return Task.FromResult(AgentToolResult.Fail($"Invalid JSON arguments: {ex.Message}"));
        }

        if (reason is null || !Reasons.Contains(reason))
        {
            return Task.FromResult(AgentToolResult.Fail("reason must be one of: ack_only, handled_by_action, owner_asked_silence, duplicate, other."));
        }

        if (!context.Reply.Required)
        {
            context.Reply.RequestEndTurn();
            return Task.FromResult(AgentToolResult.Ok("Nothing will be sent; the turn ends now."));
        }

        context.Reply.RequestNoReply(reason);
        return Task.FromResult(AgentToolResult.Ok("No reply will be sent; the turn ends now."));
    }
}
