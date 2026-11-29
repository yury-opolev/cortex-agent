using System.Globalization;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary><c>notify_mutes_list</c>: the owner's mute rules (ids, labels, expiry, hit counts — never message text).</summary>
internal sealed class NotifyMutesListTool : IAgentTool
{
    private readonly NotifyMuteService mutes;
    private readonly TimeZoneInfo zone;

    public NotifyMutesListTool(NotifyMuteService mutes, TimeZoneInfo zone)
    {
        this.mutes = mutes;
        this.zone = zone;
    }

    /// <inheritdoc />
    public string Name => "notify_mutes_list";

    /// <inheritdoc />
    public string Description => "List the owner's notification mute rules (id, scope, label, expiry, hits).";

    /// <inheritdoc />
    public string ParametersSchema => """{"type":"object","properties":{}}""";

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var rules = await this.mutes.ListAsync(cancellationToken).ConfigureAwait(false);
        if (rules.Count == 0)
        {
            return AgentToolResult.Ok("No mute rules.");
        }

        return AgentToolResult.Ok(string.Join('\n', rules.Select(rule =>
        {
            var expiry = rule.ExpiresAt is { } expires
                ? "until " + TimeZoneInfo.ConvertTime(expires, this.zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "forever";
            return string.Create(CultureInfo.InvariantCulture, $"{rule.Id} · {rule.KeyType} \"{rule.Label ?? rule.KeyValue}\" · {expiry} · {rule.HitCount} hit(s)");
        })));
    }
}
