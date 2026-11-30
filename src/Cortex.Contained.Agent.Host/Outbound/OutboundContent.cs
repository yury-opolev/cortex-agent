using System.Security.Cryptography;
using System.Text;
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Content hash and dedup scope of policy-gated sends (spec A4).</summary>
public static class OutboundContent
{
    /// <summary>Scope of conversational and follow-up sends.</summary>
    public const string ConversationScope = "conversation";

    /// <summary>SHA-256 (lowercase hex) of the channel and the whitespace/case-normalized text.</summary>
    public static string Hash(string channelId, string text)
    {
        ArgumentNullException.ThrowIfNull(channelId);
        ArgumentNullException.ThrowIfNull(text);
        var normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(channelId + "\u001F" + normalized)));
    }

    /// <summary>
    /// <c>firing:{runId}</c> for scheduled-task and timer runs (a repeated cue in the next firing is legitimate),
    /// otherwise <see cref="ConversationScope"/>.
    /// </summary>
    public static string ScopeFor(RunProvenance? run) =>
        run is { AuthorKind: AuthorKinds.ScheduledTask or AuthorKinds.Timer } ? "firing:" + run.RunId : ConversationScope;
}
