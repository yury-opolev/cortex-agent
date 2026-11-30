namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Reply rule settings, bound from <c>Agent:ReplyRule</c> (spec C2).</summary>
public sealed class ReplyRuleOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:ReplyRule";

    /// <summary>Directed turns carry a reply obligation (nudge, fallback, <c>reply_outcome</c>).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>One ephemeral nudge before falling back.</summary>
    public bool Nudge { get; set; } = true;

    /// <summary>Sent when a directed turn ends with nothing for the owner.</summary>
    public string FallbackNotice { get; set; } = "I finished working on that but didn't write a reply — ask me if you want the details.";

    /// <summary>Voice variant of <see cref="FallbackNotice"/>.</summary>
    public string VoiceFallbackNotice { get; set; } = "Done.";
}
